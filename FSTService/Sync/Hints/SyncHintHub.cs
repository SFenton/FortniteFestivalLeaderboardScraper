using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Hints;

/// <summary>Owns bounded receive-only synchronization hint connections.</summary>
public sealed class SyncHintHub
{
    private const int SendTimeoutSeconds = 10;
    private readonly object _limitLock = new();
    private readonly ConcurrentDictionary<Guid, SyncHintConnection>
        _connections = new();
    private readonly Dictionary<IPAddress, int> _perIp = new();
    private readonly SyncHintOptions _options;
    private readonly ILogger<SyncHintHub> _log;

    public SyncHintHub(
        IOptions<SyncHintOptions> options,
        ILogger<SyncHintHub> log)
    {
        _options = options.Value;
        _log = log;
    }

    /// <summary>Current admitted connection count.</summary>
    public int ConnectionCount => _connections.Count;

    /// <summary>Accepts one receive-only WebSocket and runs it to closure.</summary>
    public Task AcceptAsync(
        HttpContext context,
        ReadOnlyMemory<byte> hello,
        CancellationToken cancellationToken) =>
        AcceptAsync(context, () => hello, cancellationToken);

    /// <summary>Accepts one receive-only WebSocket, building its hello frame after registration.</summary>
    public Task AcceptAsync(
        HttpContext context,
        Func<ReadOnlyMemory<byte>> createHello,
        CancellationToken cancellationToken) => AcceptAsync(context, 1, createHello, cancellationToken);

    public async Task AcceptAsync(HttpContext context, int version, Func<ReadOnlyMemory<byte>> createHello,
        CancellationToken cancellationToken)
    {
        var remoteIp = context.Connection.RemoteIpAddress
                       ?? IPAddress.None;
        if (!TryReserve(remoteIp, out var overGlobal, out var overIp))
        {
            context.Response.StatusCode =
                StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.RetryAfter = "60";
            _log.LogWarning(
                "Sync hint connection rejected: global={Global}; ip={Ip}.",
                overGlobal,
                overIp);
            return;
        }

        var connectionId = Guid.NewGuid();
        try
        {
            using var socket =
                await context.WebSockets.AcceptWebSocketAsync();
            var connection = new SyncHintConnection(socket, version);
            if (!_connections.TryAdd(connectionId, connection))
                throw new InvalidOperationException(
                    "Sync hint connection registration collided.");

            try
            {
                var hello = createHello();
                await connection.RunAsync(hello, cancellationToken);
            }
            finally
            {
                _connections.TryRemove(connectionId, out _);
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (WebSocketException exception)
        {
            _log.LogDebug(
                exception,
                "Sync hint WebSocket closed unexpectedly.");
        }
        finally
        {
            Release(remoteIp);
        }
    }

    /// <summary>Enqueues one already-serialized frame without blocking.</summary>
    public void Broadcast(ReadOnlyMemory<byte> frame)
    {
        Broadcast(1, frame);
    }

    public void Broadcast(int version, ReadOnlyMemory<byte> frame)
    {
        foreach (var connection in _connections.Values.Where(x => x.Version == version))
            connection.Enqueue(frame);
    }

    public int ConnectionCountFor(int version) => _connections.Values.Count(x => x.Version == version);

    internal bool TryReserve(
        IPAddress remoteIp,
        out bool overGlobal,
        out bool overIp)
    {
        lock (_limitLock)
        {
            overGlobal = _options.MaxConnections > 0
                         && _perIp.Values.Sum()
                             >= _options.MaxConnections;
            _perIp.TryGetValue(remoteIp, out var count);
            overIp = _options.MaxPerIp > 0
                     && count >= _options.MaxPerIp;
            if (overGlobal || overIp)
                return false;

            _perIp[remoteIp] = count + 1;
            return true;
        }
    }

    private void Release(IPAddress remoteIp)
    {
        lock (_limitLock)
        {
            if (!_perIp.TryGetValue(remoteIp, out var count)
                || count <= 1)
            {
                _perIp.Remove(remoteIp);
                return;
            }

            _perIp[remoteIp] = count - 1;
        }
    }

    internal sealed class SyncHintConnection
    {
        private readonly WebSocket _socket;
        internal int Version { get; }
        private readonly Channel<ReadOnlyMemory<byte>> _frames =
            Channel.CreateBounded<ReadOnlyMemory<byte>>(
                new BoundedChannelOptions(1)
                {
                    FullMode =
                        BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false,
                });

        internal SyncHintConnection(WebSocket socket, int version = 1)
        {
            _socket = socket;
            Version = version;
        }

        internal bool Enqueue(ReadOnlyMemory<byte> frame) =>
            _frames.Writer.TryWrite(frame);

        internal Task RunAsync(
            CancellationToken cancellationToken) =>
            RunAsync(hello: null, cancellationToken);

        internal async Task RunAsync(
            ReadOnlyMemory<byte>? hello,
            CancellationToken cancellationToken)
        {
            using var runCancellation =
                CancellationTokenSource
                    .CreateLinkedTokenSource(cancellationToken);
            var sender = SendLoopAsync(hello, runCancellation.Token);
            var receiver = ReceiveLoopAsync(runCancellation.Token);
            await Task.WhenAny(sender, receiver);
            runCancellation.Cancel();
            try
            {
                await Task.WhenAll(sender, receiver);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task SendLoopAsync(
            ReadOnlyMemory<byte>? hello,
            CancellationToken cancellationToken)
        {
            if (hello is { IsEmpty: false } initialFrame)
            {
                await SendFrameAsync(initialFrame, cancellationToken);
            }

            await foreach (var frame in
                           _frames.Reader.ReadAllAsync(
                               cancellationToken))
            {
                await SendFrameAsync(frame, cancellationToken);
            }
        }

        private async Task SendFrameAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken)
        {
            using var timeout =
                CancellationTokenSource
                    .CreateLinkedTokenSource(
                        cancellationToken);
            timeout.CancelAfter(
                TimeSpan.FromSeconds(
                    SendTimeoutSeconds));
            await _socket.SendAsync(
                frame,
                WebSocketMessageType.Text,
                endOfMessage: true,
                timeout.Token);
        }

        private async Task ReceiveLoopAsync(
            CancellationToken cancellationToken)
        {
            var buffer = new byte[4096];
            while (_socket.State == WebSocketState.Open
                   && !cancellationToken.IsCancellationRequested)
            {
                var result = await _socket.ReceiveAsync(
                    buffer,
                    cancellationToken);
                if (result.MessageType
                    == WebSocketMessageType.Close)
                {
                    if (_socket.State
                        == WebSocketState.CloseReceived)
                    {
                        await CloseOutputAsync(
                            WebSocketCloseStatus.NormalClosure,
                            "Goodbye",
                            cancellationToken);
                    }

                    return;
                }

                if (result.MessageType
                    is WebSocketMessageType.Text
                    or WebSocketMessageType.Binary)
                {
                    await CloseOutputAsync(
                        WebSocketCloseStatus.PolicyViolation,
                        "Receive-only endpoint",
                        cancellationToken);
                    return;
                }
            }
        }

        private async Task CloseOutputAsync(
            WebSocketCloseStatus status,
            string description,
            CancellationToken cancellationToken)
        {
            using var timeout =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(SendTimeoutSeconds));
            await _socket.CloseOutputAsync(status, description, timeout.Token);
        }
    }
}
