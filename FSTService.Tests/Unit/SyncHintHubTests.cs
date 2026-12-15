using System.Net;
using System.Net.WebSockets;
using FSTService.Api;
using FSTService.Sync;
using FSTService.Sync.Artwork;
using FSTService.Sync.Hints;
using FSTService.Sync.Songs;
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
    public async Task Concurrent_broadcast_cannot_evict_queued_sync_hello()
    {
        var socket = new RecordingWebSocket(expectedFrames: 2);
        var connection =
            new SyncHintHub.SyncHintConnection(socket);
        connection.Enqueue("changed-1"u8.ToArray());
        connection.Enqueue("changed-2"u8.ToArray());
        using var cancellation =
            new CancellationTokenSource(
                TimeSpan.FromSeconds(2));

        var run = connection.RunAsync(
            "hello"u8.ToArray(),
            cancellation.Token);
        await socket.AllFrames.Task.WaitAsync(
            TimeSpan.FromSeconds(1));
        cancellation.Cancel();
        await run;

        Assert.Equal(2, socket.SentFrames.Count);
        Assert.Equal("hello"u8.ToArray(), socket.SentFrames[0]);
        Assert.Equal("changed-2"u8.ToArray(), socket.SentFrames[1]);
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

    [Fact]
    public async Task Coalesce_timer_expiry_does_not_steal_subsequent_notification()
    {
        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            $"fst-hint-coalesce-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var time = new ManualTimeProvider();
            var hub = new SyncHintHub(
                Options.Create(new SyncHintOptions()),
                NullLogger<SyncHintHub>.Instance);
            var artworkOptions = new ArtworkSyncOptions();
            var songsOptions = new SongsSyncOptions();
            var artworkStore = new ArtworkSyncStore(
                tempRoot,
                artworkOptions,
                NullLogger<ArtworkSyncStore>.Instance,
                time);
            var songsStore = new SongsSyncStore(
                tempRoot,
                songsOptions,
                NullLogger<SongsSyncStore>.Instance,
                time);
            var publisher = new SyncHintPublisherService(
                hub,
                songsStore,
                artworkStore,
                Options.Create(artworkOptions),
                Options.Create(songsOptions),
                Options.Create(new SyncHintOptions()),
                readContext: null!,
                time);

            // First batch: drain the initial wake-up signal as ExecuteAsync does, then coalesce.
            publisher.Notify("songs");
            Assert.True(await publisher.WaitForSignalForTestAsync(CancellationToken.None));
            var firstBatch = publisher.CoalesceAsync(CancellationToken.None);
            time.Advance(TimeSpan.FromSeconds(3));
            var firstReasons = await firstBatch.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(["songs"], firstReasons);

            // A follow-up notification after timer expiry must stay queued in _signals
            // instead of being consumed by a dangling ReadAsync from the prior batch.
            publisher.Notify("artwork");
            Assert.True(
                await publisher.WaitForSignalForTestAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(1)));
            var secondBatch = publisher.CoalesceAsync(CancellationToken.None);
            time.Advance(TimeSpan.FromSeconds(3));
            var secondReasons = await secondBatch.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(["artwork"], secondReasons);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _utcNow =
            new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _utcNow;
        }

        public override long GetTimestamp()
        {
            lock (_gate)
                return _utcNow.UtcTicks;
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            lock (_gate)
                _timers.Add(timer);
            return timer;
        }

        internal void Advance(TimeSpan delta)
        {
            List<ManualTimer> due;
            lock (_gate)
            {
                _utcNow += delta;
                var now = _utcNow;
                due = _timers
                    .Where(t => t.IsDue(now))
                    .ToList();
                foreach (var timer in due)
                    timer.MarkFired();
            }

            foreach (var timer in due)
                timer.Fire();
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly ManualTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private DateTimeOffset? _dueAt;
            private bool _disposed;

            internal ManualTimer(
                ManualTimeProvider owner,
                TimerCallback callback,
                object? state)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
            }

            internal bool IsDue(DateTimeOffset now) =>
                !_disposed && _dueAt.HasValue && _dueAt.Value <= now;

            internal void MarkFired() => _dueAt = null;

            internal void Fire() => _callback(_state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed)
                    return false;
                _dueAt = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : _owner.GetUtcNow() + dueTime;
                return true;
            }

            public void Dispose()
            {
                _disposed = true;
                _dueAt = null;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class RecordingWebSocket : WebSocket
    {
        private readonly int _expectedFrames;
        private WebSocketState _state =
            WebSocketState.Open;

        internal RecordingWebSocket(int expectedFrames = 1)
        {
            _expectedFrames = expectedFrames;
        }

        internal List<byte[]> SentFrames { get; } = [];

        internal TaskCompletionSource<byte[]> FirstFrame
        { get; } = new(
            TaskCreationOptions
                .RunContinuationsAsynchronously);

        internal TaskCompletionSource<bool> AllFrames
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
            var copy = buffer.ToArray();
            SentFrames.Add(copy);
            FirstFrame.TrySetResult(copy);
            if (SentFrames.Count >= _expectedFrames)
                AllFrames.TrySetResult(true);
            return Task.CompletedTask;
        }
    }
}
