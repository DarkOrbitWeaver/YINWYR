using System.Net.WebSockets;
using System.Threading.Channels;
using Xunit;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Tests;

public sealed class WakeHintTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task HintsDuringARefreshCollapseIntoOneFollowUp()
    {
        using var socket = new ScriptedSocket();
        int refreshes = 0;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var reader = YinwyrWireClient.ReadWakeSignalsAsync(socket, async _ =>
        {
            if (Interlocked.Increment(ref refreshes) == 1) firstStarted.TrySetResult();
            await release.Task;
        }, CancellationToken.None);

        socket.Text("wake");
        await firstStarted.Task.WaitAsync(Limit);
        for (int i = 0; i < 8; i++) socket.Text("wake");
        socket.Close();
        // Hold the first refresh until every queued hint is read, or later hints start their own.
        using (var timeout = new CancellationTokenSource(Limit))
            while (socket.State != WebSocketState.CloseReceived) await Task.Delay(5, timeout.Token);
        release.SetResult();
        await reader.WaitAsync(Limit);

        Assert.Equal(2, refreshes);
    }

    [Fact]
    public async Task QuietSocketStartsNoRefresh()
    {
        using var socket = new ScriptedSocket();
        int refreshes = 0;
        var reader = YinwyrWireClient.ReadWakeSignalsAsync(socket, _ => { refreshes++; return Task.CompletedTask; },
            CancellationToken.None);
        socket.Close();
        await reader.WaitAsync(Limit);
        Assert.Equal(0, refreshes);
    }

    [Fact]
    public async Task PendingHintRunsBeforeCloseReturns()
    {
        using var socket = new ScriptedSocket();
        int refreshes = 0;
        var reader = YinwyrWireClient.ReadWakeSignalsAsync(socket, _ => { refreshes++; return Task.CompletedTask; },
            CancellationToken.None);
        socket.Text("wake");
        socket.Close();
        await reader.WaitAsync(Limit);
        Assert.Equal(1, refreshes);
    }

    [Fact]
    public async Task UnexpectedFrameStopsTheChannelAndCancelsTheRunningRefresh()
    {
        using var socket = new ScriptedSocket();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cancelled = false;
        var reader = YinwyrWireClient.ReadWakeSignalsAsync(socket, async token =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { cancelled = true; throw; }
        }, CancellationToken.None);

        socket.Text("wake");
        await started.Task.WaitAsync(Limit);
        socket.Text("nope");
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.WaitAsync(Limit));
        Assert.True(cancelled);
    }

    [Fact]
    public async Task FailedRefreshSurfacesItsOwnError()
    {
        using var socket = new ScriptedSocket();
        var reader = YinwyrWireClient.ReadWakeSignalsAsync(socket,
            _ => throw new InvalidOperationException("refresh failed"), CancellationToken.None);
        socket.Text("wake");
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.WaitAsync(Limit));
    }

    [Fact]
    public async Task CancellationStopsAnIdleChannel()
    {
        using var socket = new ScriptedSocket();
        using var cancel = new CancellationTokenSource();
        var reader = YinwyrWireClient.ReadWakeSignalsAsync(socket, _ => Task.CompletedTask, cancel.Token);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.WaitAsync(Limit));
    }

    // Delivers scripted frames; blocks like a real socket when none are queued.
    private sealed class ScriptedSocket : WebSocket
    {
        private readonly Channel<(WebSocketMessageType Type, byte[] Data)> frames = Channel.CreateUnbounded<(WebSocketMessageType, byte[])>(
            // A cancelled read continues at once, before the refresh that cancelled it counts as failed.
            new UnboundedChannelOptions { AllowSynchronousContinuations = true });
        private WebSocketState state = WebSocketState.Open;

        public void Text(string value) => frames.Writer.TryWrite((WebSocketMessageType.Text, System.Text.Encoding.ASCII.GetBytes(value)));
        public void Close() => frames.Writer.TryWrite((WebSocketMessageType.Close, []));

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => state;
        public override string? SubProtocol => null;
        public override void Abort() => state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() => state = WebSocketState.Closed;
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var (type, data) = await frames.Reader.ReadAsync(cancellationToken);
            data.CopyTo(buffer.AsSpan());
            if (type == WebSocketMessageType.Close) state = WebSocketState.CloseReceived;
            return new WebSocketReceiveResult(data.Length, type, true);
        }
    }
}