using System.Net;
using System.Net.WebSockets;
using FSTService.Sync.Hints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FSTService.Tests.Unit;

public sealed class SyncHintHubTests
{
    [Fact]
    public async Task Per_connection_queue_keeps_only_latest_pending_frame()
    {
        var socket = new RecordingWebSocket();
        var connection =
            new SyncHintHub.SyncHintConnection(socket);
        connection.Enqueue("old"u8.ToArray());
        connection.Enqueue("new"u8.ToArray());
        using var cancellation =
            new CancellationTokenSource(
                TimeSpan.FromSeconds(2));

        var run = connection.RunAsync(cancellation.Token);
        var sent = await socket.FirstFrame
            .Task.WaitAsync(TimeSpan.FromSeconds(1));
        cancellation.Cancel();
        await run;

        Assert.Equal("new"u8.ToArray(), sent);
    }

    [Fact]
    public void Hub_enforces_global_and_per_ip_limits()
    {
        var hub = new SyncHintHub(
            Options.Create(
                new SyncHintOptions
                {
                    MaxConnections = 2,
                    MaxPerIp = 1,
                }),
            NullLogger<SyncHintHub>.Instance);
        var first = IPAddress.Parse("192.0.2.10");
        var second = IPAddress.Parse("192.0.2.11");

        Assert.True(hub.TryReserve(first, out _, out _));
        Assert.False(hub.TryReserve(
            first,
            out var sameGlobal,
            out var sameIp));
        Assert.False(sameGlobal);
        Assert.True(sameIp);
        Assert.True(hub.TryReserve(second, out _, out _));
        Assert.False(hub.TryReserve(
            IPAddress.Parse("192.0.2.12"),
            out var overGlobal,
            out _));
        Assert.True(overGlobal);
    }

    [Fact]
    public void Zero_limits_disable_admission_caps()
    {
        var hub = new SyncHintHub(
            Options.Create(
                new SyncHintOptions
                {
                    MaxConnections = 0,
                    MaxPerIp = 0,
                }),
            NullLogger<SyncHintHub>.Instance);

        for (var index = 0; index < 100; index++)
        {
            Assert.True(hub.TryReserve(
                IPAddress.Loopback,
                out _,
                out _));
        }
    }

    private sealed class RecordingWebSocket : WebSocket
    {
        private WebSocketState _state =
            WebSocketState.Open;

        internal TaskCompletionSource<byte[]> FirstFrame
        { get; } = new(
            TaskCreationOptions
                .RunContinuationsAsynchronously);

        public override WebSocketCloseStatus? CloseStatus
            => null;
        public override string? CloseStatusDescription
            => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() =>
            _state = WebSocketState.Aborted;

        public override Task CloseAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose() =>
            _state = WebSocketState.Closed;

        public override async Task<WebSocketReceiveResult>
            ReceiveAsync(
                ArraySegment<byte> buffer,
                CancellationToken cancellationToken)
        {
            await Task.Delay(
                Timeout.InfiniteTimeSpan,
                cancellationToken);
            return new WebSocketReceiveResult(
                0,
                WebSocketMessageType.Close,
                true);
        }

        public override Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken)
        {
            FirstFrame.TrySetResult(buffer.ToArray());
            return Task.CompletedTask;
        }
    }
}
