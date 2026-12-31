using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Sync;

// The background work one account has. Flags, so requests made while a pass runs collapse into one follow-up.
[Flags]
public enum SyncWork
{
    None = 0,
    // Receive for every conversation. The wake channel asks for this once it subscribes and on each hint.
    Inbox = 1,
    // Retry only the conversations, owner events and profile update that still hold outbound work.
    PendingSends = 2,
    // Deliver queued group messages and membership news that are due.
    GroupSends = 4,
}

// Earliest time each durable queue wants another try, or null when that queue is empty.
public readonly record struct SyncDueTimes(long? PendingSends, long? GroupSends);

// The account operations the coordinator schedules. Session, roster, freshness and membership checks
// stay inside these operations. The coordinator decides only when to call them.
public interface IAccountSyncSource
{
    long SessionExpiresAtUnixSeconds { get; }

    Task<bool> RenewSessionAsync(CancellationToken ct);

    // Completes when the wake channel closes. Calls onWake once subscribed and again for each hint.
    Task ListenForWakeAsync(Func<CancellationToken, Task> onWake, CancellationToken ct);

    Task<InboxSyncResult> SyncInboxAsync(bool pendingOnly, CancellationToken ct);

    Task<GroupSendFlushResult> FlushGroupSendsAsync(CancellationToken ct);

    SyncDueTimes ReadDueTimes(long nowUnixSeconds);
}

// What the coordinator tells its owner. Calls arrive on a background thread, one at a time,
// and never after StopAsync has completed.
public interface IAccountSyncHost
{
    // Work the owner wants held back for now. Held work is neither run nor timed.
    SyncWork PausedWork { get; }

    void OnConnection(bool online, bool atCapacity);

    // Reported after each sign-in renewal attempt that the service or the local identity answered.
    void OnSession(bool signInNeeded);

    Task OnInboxSyncedAsync(InboxSyncResult result, bool fullPass, CancellationToken ct);

    // Queued work finished and changed stored messages without an inbox result to show.
    void OnLocalDataChanged();

    // Service reported that this device was removed; host must verify via witnessed proof.
    void OnDeviceRemoved(string message) { }
}

// Time and waiting, replaceable so tests run in virtual time.
public class SyncClock
{
    public static SyncClock System { get; } = new();

    public virtual long UnixSeconds() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // Backoff uses this clock, so changing the device's date cannot shorten or stretch a wait.
    public virtual long MonotonicMilliseconds() => Environment.TickCount64;

    public virtual Task Delay(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);

    // A value in [0,1) that spreads the retries of devices that failed together.
    public virtual double Jitter() => Random.Shared.NextDouble();
}

// Doubling delay with jitter over its upper half.
internal sealed class SyncBackoff(int firstSeconds, int maxSeconds)
{
    private int failures;

    public void Reset() => failures = 0;

    public long NextDelayMilliseconds(double jitter)
    {
        long ceiling = Math.Min(maxSeconds, (long)firstSeconds << Math.Min(failures, 20)) * 1000;
        if (failures < 20) failures++;
        long floor = Math.Max(firstSeconds * 1000L, ceiling / 2);
        return floor + (long)(Math.Clamp(jitter, 0, 0.999999) * (ceiling - floor + 1));
    }
}

// Owns every schedule, retry, backoff and cancellation for one account's background sync.
//
// One loop runs one pass at a time. A pass renews the session if needed, keeps the wake channel
// connected, then runs the requested and the due work. Everything that used to race in separate
// loops shares these gates:
//   service gate   a 429 or 503 from any operation holds all network work for the time the service asked
//   failure gate   a transport failure holds all network work for a short, doubling delay
//   stalled gate   due work that a successful pass could not move is retried on a slower, doubling delay
//   wake gate      the wake channel reconnects on its own doubling delay
// A request never opens the service gate. NotifyNetworkAvailable clears the other three.
public sealed class AccountSyncCoordinator : IAsyncDisposable
{
    public const int MinServiceWaitSeconds = 2;
    public const int MaxServiceWaitSeconds = 300;

    // A wait for a future due time is rechecked this often, so a clock change is noticed within a minute.
    public const int RecheckSeconds = 60;

    // A wake channel that stayed up this long was healthy, so its reconnect starts from the shortest delay.
    private const long HealthyWakeMilliseconds = 30_000;

    // One flush call handles one bounded batch. This bounds how many batches a single pass drains.
    private const int MaxGroupFlushRounds = 8;

    private readonly IAccountSyncSource source;
    private readonly IAccountSyncHost host;
    private readonly SyncClock clock;
    private readonly CancellationTokenSource stopping = new();
    private readonly Lock gate = new();

    // Guarded by gate.
    private TaskCompletionSource signal = NewSignal();
    private SyncWork requested;
    private bool forgetBackoff;
    private bool stopped;
    private Task? loop;

    // Touched only by the loop.
    private readonly SyncBackoff failure = new(2, 30);
    private readonly SyncBackoff wake = new(2, 30);
    private readonly SyncBackoff stalled = new(5, MaxServiceWaitSeconds);
    private long serviceGateUntil;
    private long failureRetryAt;
    private long wakeRetryAt;
    private long stalledRetryAt;
    private Task? wakeListener;
    private long wakeStartedAt;

    private readonly record struct Plan(SyncWork Work, SyncWork Asked, bool Connect, long? WaitMilliseconds);

    public AccountSyncCoordinator(IAccountSyncSource source, IAccountSyncHost host, SyncClock? clock = null)
    {
        this.source = source;
        this.host = host;
        this.clock = clock ?? SyncClock.System;
    }

    // How long the service asked every client to stay away. Without a Retry-After header the
    // caller's own backoff applies, inside the same bounds.
    public static long ServiceWaitSeconds(long? retryAfterSeconds, long fallbackSeconds) =>
        Math.Clamp(retryAfterSeconds ?? fallbackSeconds, MinServiceWaitSeconds, MaxServiceWaitSeconds);

    public void Start()
    {
        lock (gate)
        {
            if (stopped || loop is not null) return;
            CancellationToken ct = stopping.Token;
            loop = Task.Run(() => RunAsync(ct), CancellationToken.None);
        }
    }

    // Asks for work as soon as the gates allow. Safe from any thread, and a no-op after StopAsync.
    public void Request(SyncWork work)
    {
        lock (gate)
        {
            if (stopped) return;
            requested |= work;
        }
        Signal();
    }

    // The network or the session came back. Local backoff is forgotten; a wait the service asked for is kept.
    public void NotifyNetworkAvailable()
    {
        lock (gate)
        {
            if (stopped) return;
            forgetBackoff = true;
        }
        Signal();
    }

    // Cancels the running pass and the wake channel, then waits for both to end.
    public async Task StopAsync()
    {
        bool first;
        Task? running;
        lock (gate)
        {
            first = !stopped;
            stopped = true;
            running = loop;
        }
        if (first) stopping.Cancel();
        if (running is not null) await running.ConfigureAwait(false);
        if (wakeListener is { } listener)
        {
            try { await listener.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        stopping.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                BeginStep();
                ReapWakeListener(ct);
                Plan plan = MakePlan();
                if (plan.Work == SyncWork.None && !plan.Connect)
                {
                    await WaitAsync(plan.WaitMilliseconds, ct).ConfigureAwait(false);
                    continue;
                }
                await RunPassAsync(plan, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A failing vault read or host callback must not end the loop: nothing would restart it.
                if (ct.IsCancellationRequested) break;
                failureRetryAt = clock.MonotonicMilliseconds() + failure.NextDelayMilliseconds(clock.Jitter());
                Trace.TraceWarning($"Sync step failed ({ex.GetType().Name}).");
            }
        }
    }

    private void BeginStep()
    {
        bool forget;
        lock (gate)
        {
            // Re-arm before reading state, so a request that lands after this point ends the next wait.
            if (signal.Task.IsCompleted) signal = NewSignal();
            forget = forgetBackoff;
            forgetBackoff = false;
        }
        if (!forget) return;
        failure.Reset();
        wake.Reset();
        stalled.Reset();
        failureRetryAt = wakeRetryAt = stalledRetryAt = 0;
    }

    private Plan MakePlan()
    {
        long nowUnix = clock.UnixSeconds();
        long nowMs = clock.MonotonicMilliseconds();
        long networkWait = Math.Max(0, Math.Max(serviceGateUntil, failureRetryAt) - nowMs);
        long dueWait = Math.Max(networkWait, Math.Max(0, stalledRetryAt - nowMs));
        SyncWork paused = host.PausedWork;
        SyncWork asked;
        lock (gate) asked = requested & ~paused;

        SyncWork work = SyncWork.None;
        long? wait = null;
        if (asked != SyncWork.None)
        {
            if (networkWait == 0) work |= asked;
            else wait = networkWait;
        }

        SyncDueTimes due = source.ReadDueTimes(nowUnix);
        ConsiderDue(due.PendingSends, SyncWork.PendingSends);
        ConsiderDue(due.GroupSends, SyncWork.GroupSends);

        bool connect = false;
        if (wakeListener is null)
        {
            long connectWait = Math.Max(networkWait, Math.Max(0, wakeRetryAt - nowMs));
            if (connectWait == 0) connect = true;
            else wait = Math.Min(wait ?? long.MaxValue, connectWait);
        }

        long? chunk = wait is long ms ? Math.Clamp(ms, 1, RecheckSeconds * 1000L) : null;
        return new Plan(work, asked & work, connect, chunk);

        void ConsiderDue(long? dueUnixSeconds, SyncWork kind)
        {
            if (dueUnixSeconds is not long at || paused.HasFlag(kind)) return;
            long untilDue = Math.Max(dueWait, Math.Max(0, at - nowUnix) * 1000);
            if (untilDue == 0) work |= kind;
            else wait = Math.Min(wait ?? long.MaxValue, untilDue);
        }
    }

    private async Task RunPassAsync(Plan plan, CancellationToken ct)
    {
        lock (gate) requested &= ~plan.Asked;
        try
        {
            if (source.SessionExpiresAtUnixSeconds <= clock.UnixSeconds() && !await RenewAsync(ct).ConfigureAwait(false))
            {
                KeepRequest(plan.Asked);
                return;
            }
            if (plan.Connect) StartWakeListener(ct);

            SyncWork work = plan.Work;
            bool atCapacity = false;
            if ((work & (SyncWork.Inbox | SyncWork.PendingSends)) != 0)
            {
                bool fullPass = work.HasFlag(SyncWork.Inbox);
                InboxSyncResult result = await source.SyncInboxAsync(pendingOnly: !fullPass, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (result.RetryAfterSeconds is long retryAfter)
                {
                    // Part of the pass was turned away. What succeeded is kept; the rest waits with everything else.
                    CloseServiceGate(retryAfter);
                    if (fullPass) KeepRequest(SyncWork.Inbox);
                    atCapacity = true;
                }
                failure.Reset();
                failureRetryAt = 0;
                host.OnConnection(online: !atCapacity, atCapacity);
                await host.OnInboxSyncedAsync(result, fullPass, ct).ConfigureAwait(false);
            }
            if (work.HasFlag(SyncWork.GroupSends) && !atCapacity)
                await FlushGroupSendsAsync(ct).ConfigureAwait(false);
            if (work != SyncWork.None && !atCapacity) NoteStalledWork(work, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            KeepRequest(plan.Asked);
            HandlePassFailure(ex);
        }
    }

    // A wake hint or a user request must survive the pass that failed to serve it.
    private void KeepRequest(SyncWork asked)
    {
        lock (gate) requested |= asked;
    }

    private async Task<bool> RenewAsync(CancellationToken ct)
    {
        bool renewed;
        try
        {
            renewed = await source.RenewSessionAsync(ct).ConfigureAwait(false);
        }
        catch (DeviceRemovedException ex)
        {
            if (!ct.IsCancellationRequested) host.OnDeviceRemoved(ex.Message);
            renewed = false;
        }
        // The service answered and turned this device down, so it is not offline.
        catch (HttpRequestException ex) when (ex is not ServiceBusyException &&
            ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            renewed = false;
        }
        catch (HttpRequestException)
        {
            if (!ct.IsCancellationRequested) host.OnSession(signInNeeded: false);
            throw;
        }
        // A retired or frozen account, or a broken local identity, cannot renew by reconnecting.
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException or InvalidOperationException)
        {
            renewed = false;
        }
        ct.ThrowIfCancellationRequested();
        host.OnSession(signInNeeded: !renewed);
        if (renewed)
        {
            stalled.Reset();
            return true;
        }
        // A refused device is connected. The chat asks for a sign-in instead of showing offline.
        host.OnConnection(online: true, atCapacity: false);
        failureRetryAt = clock.MonotonicMilliseconds() + stalled.NextDelayMilliseconds(clock.Jitter());
        return false;
    }

    private async Task FlushGroupSendsAsync(CancellationToken ct)
    {
        bool changed = false;
        for (int round = 0; round < MaxGroupFlushRounds; round++)
        {
            GroupSendFlushResult result = await source.FlushGroupSendsAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            changed |= result.WorkspaceChanged;
            if (result.Processed == 0) break;
        }
        if (changed) host.OnLocalDataChanged();
    }

    // Due work that a successful pass could not move waits longer each time, for example a send to
    // a contact that fails verification. Asking again every few seconds only spends the service's budget.
    private void NoteStalledWork(SyncWork ran, CancellationToken ct)
    {
        long nowUnix = clock.UnixSeconds();
        SyncDueTimes due = source.ReadDueTimes(nowUnix);
        ct.ThrowIfCancellationRequested();
        bool ranSends = (ran & (SyncWork.Inbox | SyncWork.PendingSends)) != 0;
        bool stillDue = (ranSends && due.PendingSends <= nowUnix) ||
            (ran.HasFlag(SyncWork.GroupSends) && due.GroupSends <= nowUnix);
        if (stillDue)
        {
            stalledRetryAt = clock.MonotonicMilliseconds() + stalled.NextDelayMilliseconds(clock.Jitter());
            return;
        }
        stalled.Reset();
        stalledRetryAt = 0;
        // The last queued send left, so its row needs to lose its waiting mark.
        if (ranSends && !ran.HasFlag(SyncWork.Inbox) && due.PendingSends is null) host.OnLocalDataChanged();
    }

    private void HandlePassFailure(Exception ex)
    {
        switch (ex)
        {
            case ServiceBusyException busy:
                CloseServiceGate(busy.RetryAfterSeconds);
                host.OnConnection(online: false, atCapacity: true);
                break;
            case DeviceRemovedException removed:
                host.OnDeviceRemoved(removed.Message);
                failureRetryAt = clock.MonotonicMilliseconds() + failure.NextDelayMilliseconds(clock.Jitter());
                break;
            case SessionExpiredException:
                // The session was dropped mid-pass. The next pass renews it; this is not an outage.
                failureRetryAt = clock.MonotonicMilliseconds() + failure.NextDelayMilliseconds(clock.Jitter());
                break;
            default:
                failureRetryAt = clock.MonotonicMilliseconds() + failure.NextDelayMilliseconds(clock.Jitter());
                host.OnConnection(online: false, atCapacity: false);
                break;
        }
        Trace.TraceWarning($"Sync pass failed ({ex.GetType().Name}).");
    }

    private void CloseServiceGate(long? retryAfterSeconds)
    {
        // A busy answer without a Retry-After header still asks for a pause: use the local failure delay.
        long fallbackSeconds = retryAfterSeconds is null ? failure.NextDelayMilliseconds(clock.Jitter()) / 1000 : 0;
        long until = clock.MonotonicMilliseconds() + ServiceWaitSeconds(retryAfterSeconds, fallbackSeconds) * 1000;
        serviceGateUntil = Math.Max(serviceGateUntil, until);
    }

    private void StartWakeListener(CancellationToken ct)
    {
        wakeStartedAt = clock.MonotonicMilliseconds();
        // A hint only asks for an inbox pass. Hints that arrive during a pass collapse into one follow-up.
        Task listener = Task.Run(() => source.ListenForWakeAsync(_ =>
        {
            Request(SyncWork.Inbox);
            return Task.CompletedTask;
        }, ct), CancellationToken.None);
        wakeListener = listener;
        _ = listener.ContinueWith(static (_, state) => ((AccountSyncCoordinator)state!).Signal(), this,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void ReapWakeListener(CancellationToken ct)
    {
        if (wakeListener is not { IsCompleted: true } ended) return;
        wakeListener = null;
        ct.ThrowIfCancellationRequested();

        long nowMs = clock.MonotonicMilliseconds();
        bool healthy = nowMs - wakeStartedAt >= HealthyWakeMilliseconds;
        if (healthy) wake.Reset();
        Exception? fault = ended.IsFaulted ? ended.Exception!.GetBaseException() : null;
        Trace.TraceWarning($"Wake channel closed ({fault?.GetType().Name ?? (ended.IsCanceled ? "cancelled" : "by service")}).");

        if (fault is ServiceBusyException busy)
        {
            CloseServiceGate(busy.RetryAfterSeconds);
            host.OnConnection(online: false, atCapacity: true);
            return;
        }
        // The channel closes with its session. Renew at once, without showing offline.
        if (fault is null && healthy && source.SessionExpiresAtUnixSeconds <= clock.UnixSeconds())
        {
            wakeRetryAt = 0;
            return;
        }
        wakeRetryAt = nowMs + wake.NextDelayMilliseconds(clock.Jitter());
        // The service closing the channel is routine. A fault or a timed-out connect is an outage.
        if (ended.IsFaulted || ended.IsCanceled) host.OnConnection(online: false, atCapacity: false);
    }

    private async Task WaitAsync(long? milliseconds, CancellationToken ct)
    {
        Task signalled;
        lock (gate) signalled = signal.Task;
        if (milliseconds is not long ms)
        {
            await signalled.WaitAsync(ct).ConfigureAwait(false);
            return;
        }
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await Task.WhenAny(signalled, clock.Delay(TimeSpan.FromMilliseconds(ms), timer.Token)).ConfigureAwait(false);
        }
        finally
        {
            timer.Cancel();
        }
        ct.ThrowIfCancellationRequested();
    }

    private void Signal()
    {
        TaskCompletionSource current;
        lock (gate) current = signal;
        current.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
