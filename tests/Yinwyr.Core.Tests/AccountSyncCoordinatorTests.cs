using System.Net;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Sync;
using Yinwyr.Core.Transport;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class AccountSyncCoordinatorTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    private static readonly InboxSyncResult Quiet = new(false, []);

    // A wait returns at once and moves the clock, so minutes of backoff run in microseconds.
    private sealed class VirtualClock : SyncClock
    {
        private long milliseconds = 1_700_000_000_000;

        // When set, a wait stays pending and time stands still, so a test can prove what ends a wait early.
        public volatile bool HoldWaits;

        public long Seconds => Interlocked.Read(ref milliseconds) / 1000;
        public override long UnixSeconds() => Seconds;
        public override long MonotonicMilliseconds() => Interlocked.Read(ref milliseconds);
        public override double Jitter() => 0;

        public override Task Delay(TimeSpan delay, CancellationToken ct)
        {
            if (HoldWaits) return Task.Delay(Timeout.Infinite, ct);
            Interlocked.Add(ref milliseconds, (long)delay.TotalMilliseconds);
            return Task.CompletedTask;
        }

        public void Advance(long seconds) => Interlocked.Add(ref milliseconds, seconds * 1000);
    }

    private sealed class FakeSource(VirtualClock clock) : IAccountSyncSource
    {
        private readonly List<(string Name, long At)> calls = [];
        private long sessionExpiry = long.MaxValue;

        public Func<bool> Renew = () => true;
        public Func<bool, CancellationToken, Task<InboxSyncResult>> Sync = (_, _) => Task.FromResult(Quiet);
        public Func<GroupSendFlushResult> Flush = () => default;
        public Func<long, SyncDueTimes> Due = _ => default;

        // Subscribes, then stays connected until cancelled.
        public Func<Func<CancellationToken, Task>, CancellationToken, Task> Listen = async (onWake, ct) =>
        {
            await onWake(ct);
            await Task.Delay(Timeout.Infinite, ct);
        };

        public long SessionExpiresAtUnixSeconds => Interlocked.Read(ref sessionExpiry);
        public void SetSessionExpiry(long value) => Interlocked.Exchange(ref sessionExpiry, value);

        public Task<bool> RenewSessionAsync(CancellationToken ct)
        {
            Record("renew");
            return Task.FromResult(Renew());
        }

        public Task ListenForWakeAsync(Func<CancellationToken, Task> onWake, CancellationToken ct)
        {
            Record("listen");
            return Listen(onWake, ct);
        }

        public Task<InboxSyncResult> SyncInboxAsync(bool pendingOnly, CancellationToken ct)
        {
            Record(pendingOnly ? "sync pending" : "sync full");
            return Sync(pendingOnly, ct);
        }

        public Task<GroupSendFlushResult> FlushGroupSendsAsync(CancellationToken ct)
        {
            Record("flush");
            return Task.FromResult(Flush());
        }

        public SyncDueTimes ReadDueTimes(long nowUnixSeconds) => Due(nowUnixSeconds);

        public (string Name, long At)[] Calls
        {
            get { lock (calls) return [.. calls]; }
        }

        public string[] Names => [.. Calls.Select(c => c.Name)];
        public long[] Times(string name) => [.. Calls.Where(c => c.Name == name).Select(c => c.At)];
        public int Count(string name) => Calls.Count(c => c.Name == name);

        private void Record(string name)
        {
            lock (calls) calls.Add((name, clock.Seconds));
        }
    }

    private sealed class FakeHost : IAccountSyncHost
    {
        private readonly List<string> events = [];
        public volatile int Paused;
        public Func<Task>? AfterSync;

        public SyncWork PausedWork => (SyncWork)Paused;
        public void OnConnection(bool online, bool atCapacity) => Add($"connection online={online} busy={atCapacity}");
        public void OnSession(bool signInNeeded) => Add($"session signIn={signInNeeded}");
        public void OnLocalDataChanged() => Add("changed");

        public Task OnInboxSyncedAsync(InboxSyncResult result, bool fullPass, CancellationToken ct)
        {
            Add(fullPass ? "synced full" : "synced pending");
            return AfterSync?.Invoke() ?? Task.CompletedTask;
        }

        public string[] Events
        {
            get { lock (events) return [.. events]; }
        }

        private void Add(string item)
        {
            lock (events) events.Add(item);
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > Limit) throw new TimeoutException("Timed out waiting for " + what + ".");
            await Task.Delay(2);
        }
    }

    // Long enough for a wrongly scheduled pass to show up.
    private static Task SettleAsync() => Task.Delay(80);

    private static long[] Gaps(long[] times) => [.. times.Zip(times.Skip(1), (a, b) => b - a)];

    [Fact]
    public async Task StartSubscribesToWakeThenRunsOneFullInboxPass()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);

        sync.Start();
        await UntilAsync(() => host.Events.Contains("synced full"), "the first inbox pass");
        await SettleAsync();

        // Nothing was queued, so no pending-only pass and no group flush touched the network.
        Assert.Equal(new[] { "listen", "sync full" }, source.Names);
        Assert.Equal(new[] { "connection online=True busy=False", "synced full" }, host.Events);
    }

    [Fact]
    public async Task RetryAfterHoldsEveryKindOfWorkAndIsNotOpenedByRequests()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        // No wake hints here, so the only passes are the ones the queues and the requests ask for.
        source.Listen = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        bool refuse = true;
        source.Due = now => new SyncDueTimes(now, now);
        source.Sync = (_, _) =>
        {
            if (!refuse)
            {
                source.Due = _ => default;
                return Task.FromResult(Quiet);
            }
            refuse = false;
            // Neither a user action nor a network change may shorten a wait the service asked for.
            sync.Request(SyncWork.GroupSends | SyncWork.PendingSends);
            sync.NotifyNetworkAvailable();
            throw new ServiceBusyException("busy", HttpStatusCode.TooManyRequests, 120);
        };

        sync.Start();
        await UntilAsync(() => source.Count("flush") >= 1, "the pass after the service wait");

        // The next pass of any kind starts when the service allowed it, not a moment earlier.
        long[] passes = source.Times("sync pending");
        long refusedAt = passes[0];
        Assert.Equal(refusedAt + 120, passes[1]);
        Assert.All(source.Times("flush"),
            at => Assert.True(at >= refusedAt + 120, $"A group flush ran {at - refusedAt} s after a 120 s Retry-After."));
        Assert.Contains("connection online=False busy=True", host.Events);
    }

    [Fact]
    public async Task PartlyRefusedPassKeepsItsResultAndHoldsGroupSends()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        source.Listen = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        bool first = true;
        source.Due = now => new SyncDueTimes(first ? now : null, now);
        source.Sync = (_, _) =>
        {
            first = false;
            return Task.FromResult(new InboxSyncResult(true, [], RetryAfterSeconds: 90));
        };
        source.Flush = () =>
        {
            source.Due = _ => default;
            return default;
        };

        sync.Start();
        await UntilAsync(() => source.Count("flush") >= 1, "the group flush after the service wait");

        Assert.Equal(new[] { "connection online=False busy=True", "synced pending" }, host.Events.Take(2));
        Assert.True(source.Times("flush")[0] >= source.Times("sync pending")[0] + 90);
    }

    [Fact]
    public async Task PartialInboxPassRetriesAfterTheWaitWithoutAnotherHint()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        bool first = true;
        source.Sync = (_, _) =>
        {
            if (!first) return Task.FromResult(Quiet);
            first = false;
            return Task.FromResult(new InboxSyncResult(true, [], RetryAfterSeconds: 90));
        };

        sync.Start();
        await UntilAsync(() => source.Count("sync full") >= 2, "retry of a partial inbox");
        var attempts = source.Times("sync full");
        Assert.True(attempts[1] >= attempts[0] + 90);
    }

    [Fact]
    public async Task TransportFailureBacksOffAndKeepsTheWakeHint()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        int failures = 3;
        source.Sync = (_, _) => failures-- > 0 ? throw new HttpRequestException("offline") : Task.FromResult(Quiet);

        sync.Start();
        await UntilAsync(() => host.Events.Contains("synced full"), "recovery");

        // The hint that asked for the pass is still served, as a full pass, once the network returns.
        long[] at = source.Times("sync full");
        Assert.Equal(new long[] { 2, 2, 4 }, Gaps(at));
        Assert.Equal(0, source.Count("sync pending"));
        Assert.Equal("connection online=False busy=False", host.Events[0]);
        Assert.Equal("connection online=True busy=False", host.Events[^2]);
    }

    [Fact]
    public async Task NetworkAvailableRetriesAtOnceAfterATransportFailure()
    {
        var clock = new VirtualClock { HoldWaits = true };
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        int failures = 1;
        source.Sync = (_, _) => failures-- > 0 ? throw new IOException("offline") : Task.FromResult(Quiet);

        sync.Start();
        await UntilAsync(() => source.Count("sync full") == 1, "the failed pass");
        await SettleAsync();
        Assert.Equal(1, source.Count("sync full"));

        sync.NotifyNetworkAvailable();
        await UntilAsync(() => host.Events.Contains("synced full"), "the retry");

        long[] at = source.Times("sync full");
        Assert.Equal(at[0], at[1]);
    }

    [Fact]
    public async Task DueGroupSendsAreRetriedByTheTimerWithoutAnyRequest()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        long due = clock.Seconds + 45;
        bool sent = false;
        source.Due = _ => new SyncDueTimes(null, sent ? null : due);
        source.Flush = () =>
        {
            if (sent) return default;
            sent = true;
            return new GroupSendFlushResult(1, 1, true);
        };

        sync.Start();
        await UntilAsync(() => host.Events.Contains("changed"), "the group retry");

        Assert.Equal(due, source.Times("flush")[0]);
    }

    [Fact]
    public async Task DueWorkThatCannotMoveSlowsToFiveMinutes()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        source.Listen = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        source.Due = now => new SyncDueTimes(now, null);

        sync.Start();
        await UntilAsync(() => source.Count("sync pending") >= 10, "repeated passes");
        await sync.StopAsync();

        long[] gaps = Gaps(source.Times("sync pending"));
        Assert.Equal(new long[] { 5, 5, 10, 20, 40, 80, 150, 150, 150 }, gaps.Take(9));
        Assert.All(gaps, gap => Assert.InRange(gap, 5, AccountSyncCoordinator.MaxServiceWaitSeconds));
    }

    [Fact]
    public async Task UserRequestRunsStalledWorkWithoutWaitingForItsSlowRetry()
    {
        var clock = new VirtualClock { HoldWaits = true };
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        source.Listen = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        source.Due = now => new SyncDueTimes(now, null);

        sync.Start();
        await UntilAsync(() => source.Count("sync pending") == 1, "the stalled pass");
        await SettleAsync();
        Assert.Equal(1, source.Count("sync pending"));

        sync.Request(SyncWork.PendingSends);
        await UntilAsync(() => source.Count("sync pending") == 2, "the requested pass");
    }

    [Fact]
    public async Task RefusedSignInIsReportedAndRetriedSlowlyUntilTheUserActs()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        int accepted = 0;
        source.SetSessionExpiry(0);
        source.Renew = () =>
        {
            if (Volatile.Read(ref accepted) == 0) return false;
            source.SetSessionExpiry(long.MaxValue);
            return true;
        };

        sync.Start();
        await UntilAsync(() => source.Count("renew") >= 6, "repeated refusals");

        Assert.Equal(new long[] { 5, 5, 10, 20, 40 }, Gaps(source.Times("renew")).Take(5));
        Assert.DoesNotContain(source.Names, name => name != "renew");
        Assert.Contains("session signIn=True", host.Events);
        // A refused device is connected, so the chat asks for a sign-in instead of showing offline.
        Assert.DoesNotContain(host.Events, e => e.StartsWith("connection online=False", StringComparison.Ordinal));

        Volatile.Write(ref accepted, 1);
        sync.NotifyNetworkAvailable();
        await UntilAsync(() => host.Events.Contains("synced full"), "sync after sign-in");
        Assert.Contains("session signIn=False", host.Events);
    }

    [Fact]
    public async Task RenewalRefusedByTheServiceCountsAsSignInNeededNotOffline()
    {
        var clock = new VirtualClock { HoldWaits = true };
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        source.SetSessionExpiry(0);
        source.Renew = () => throw new DeviceRemovedException();

        sync.Start();
        await UntilAsync(() => host.Events.Length >= 2, "the refusal");

        Assert.Equal(new[] { "session signIn=True", "connection online=True busy=False" }, host.Events);
    }

    [Fact]
    public async Task ExpiredSessionClosesTheWakeChannelAndRenewsWithoutShowingOffline()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        var expire = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int listens = 0;
        source.Listen = async (onWake, ct) =>
        {
            await onWake(ct);
            if (Interlocked.Increment(ref listens) > 1)
            {
                await Task.Delay(Timeout.Infinite, ct);
                return;
            }
            await expire.Task.WaitAsync(ct);
            // The channel is cancelled when its session runs out.
            clock.Advance(3600);
            source.SetSessionExpiry(clock.Seconds - 1);
            throw new OperationCanceledException();
        };
        source.Renew = () =>
        {
            source.SetSessionExpiry(long.MaxValue);
            return true;
        };

        sync.Start();
        await UntilAsync(() => source.Count("sync full") == 1, "the first pass");
        expire.TrySetResult();
        await UntilAsync(() => source.Count("sync full") == 2, "the pass after renewal");

        Assert.Equal(new[] { "listen", "sync full", "renew", "listen", "sync full" }, source.Names);
        Assert.DoesNotContain(host.Events, e => e.StartsWith("connection online=False", StringComparison.Ordinal));
        Assert.Contains("session signIn=False", host.Events);
    }

    [Fact]
    public async Task WakeChannelFaultShowsOfflineAndReconnectsOnItsOwnDelay()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        int failures = 3;
        source.Listen = async (onWake, ct) =>
        {
            if (failures-- > 0) throw new System.Net.WebSockets.WebSocketException("refused");
            await onWake(ct);
            await Task.Delay(Timeout.Infinite, ct);
        };

        sync.Start();
        await UntilAsync(() => host.Events.Contains("synced full"), "the pass after reconnecting");

        Assert.Equal(new long[] { 2, 2, 4 }, Gaps(source.Times("listen")));
        Assert.Equal("connection online=False busy=False", host.Events[0]);
        Assert.Equal(1, source.Count("sync full"));
    }

    [Fact]
    public async Task WakeHintsDuringAPassCollapseIntoOneFollowUp()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        var firstPassRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Listen = async (onWake, ct) =>
        {
            await onWake(ct);
            await firstPassRunning.Task.WaitAsync(ct);
            for (int i = 0; i < 5; i++) await onWake(ct);
            release.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        int passes = 0;
        source.Sync = async (_, ct) =>
        {
            if (Interlocked.Increment(ref passes) == 1)
            {
                firstPassRunning.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return Quiet;
        };

        sync.Start();
        await UntilAsync(() => source.Count("sync full") == 2, "the follow-up pass");
        await SettleAsync();

        Assert.Equal(2, source.Count("sync full"));
    }

    [Fact]
    public async Task PausedGroupSendsAreHeldWithoutPollingAndRunWhenResumed()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost { Paused = (int)SyncWork.GroupSends };
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        bool sent = false;
        source.Due = now => new SyncDueTimes(null, sent ? null : now);
        source.Flush = () =>
        {
            sent = true;
            return default;
        };

        sync.Start();
        await UntilAsync(() => host.Events.Contains("synced full"), "the inbox pass");
        sync.Request(SyncWork.GroupSends);
        await SettleAsync();
        long parkedAt = clock.Seconds;
        await SettleAsync();

        Assert.Equal(0, source.Count("flush"));
        Assert.Equal(parkedAt, clock.Seconds);

        // The request made while paused is remembered.
        host.Paused = 0;
        sync.NotifyNetworkAvailable();
        await UntilAsync(() => source.Count("flush") >= 1, "the resumed flush");
    }

    [Fact]
    public async Task FailingHostCallbackOrVaultReadDoesNotEndTheLoop()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost();
        await using var sync = new AccountSyncCoordinator(source, host, clock);
        int hostFailures = 1, readFailures = 1;
        host.AfterSync = () => hostFailures-- > 0 ? throw new InvalidOperationException("view closed") : Task.CompletedTask;
        source.Due = _ => readFailures-- > 0 ? throw new IOException("vault busy") : default;

        sync.Start();
        await UntilAsync(() => host.Events.Count(e => e == "synced full") == 2, "the pass after both failures");

        // The pass whose result the host could not take is run again rather than dropped.
        Assert.Equal(2, source.Count("sync full"));
    }

    [Fact]
    public async Task StopCancelsTheRunningPassAndTheWakeChannelAndSilencesTheHost()
    {
        var clock = new VirtualClock();
        var source = new FakeSource(clock);
        var host = new FakeHost();
        var sync = new AccountSyncCoordinator(source, host, clock);
        bool passCancelled = false, listenCancelled = false;
        source.Listen = async (onWake, ct) =>
        {
            await onWake(ct);
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { listenCancelled = ct.IsCancellationRequested; }
        };
        source.Sync = async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { passCancelled = ct.IsCancellationRequested; }
            return Quiet;
        };

        sync.Start();
        await UntilAsync(() => source.Count("sync full") == 1, "a running pass");
        await sync.StopAsync().WaitAsync(Limit);

        Assert.True(passCancelled);
        Assert.True(listenCancelled);
        Assert.Empty(host.Events);

        int calls = source.Calls.Length;
        sync.Request(SyncWork.Inbox | SyncWork.PendingSends | SyncWork.GroupSends);
        sync.NotifyNetworkAvailable();
        sync.Start();
        await SettleAsync();

        Assert.Equal(calls, source.Calls.Length);
        Assert.Empty(host.Events);
        await sync.StopAsync();
        await sync.DisposeAsync();
    }
}
