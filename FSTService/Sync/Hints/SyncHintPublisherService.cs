using System.Text.Json;
using System.Threading.Channels;
using FSTService.Api;
using FSTService.Sync.Artwork;
using FSTService.Sync.Songs;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Hints;

/// <summary>Coalesces full-state versioned sync invalidation frames.</summary>
public sealed class SyncHintPublisherService
    : BackgroundService, ISyncHintPublisher
{
    private static readonly TimeSpan TrailingWait =
        TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaximumWait =
        TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AlignmentWait =
        TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ObserverInterval =
        TimeSpan.FromSeconds(5);

    private readonly object _pendingLock = new();
    private readonly HashSet<string> _pending =
        new(StringComparer.Ordinal);
    private readonly Channel<bool> _signals =
        Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
                SingleWriter = false,
            });
    private readonly SyncHintHub _hub;
    private readonly SongsSyncStore _songs;
    private readonly ArtworkSyncStore _artwork;
    private readonly ArtworkSyncOptions _artworkOptions;
    private readonly SongsSyncOptions _songsOptions;
    private readonly SyncHintOptions _options;
    private readonly PublicationReadContextService _readContext;
    private readonly StartupInitializer? _startup;
    private readonly TimeProvider _timeProvider;
    private long _sequence;

    public SyncHintPublisherService(
        SyncHintHub hub,
        SongsSyncStore songs,
        ArtworkSyncStore artwork,
        IOptions<ArtworkSyncOptions> artworkOptions,
        IOptions<SongsSyncOptions> songsOptions,
        IOptions<SyncHintOptions> options,
        PublicationReadContextService readContext,
        TimeProvider? timeProvider = null,
        StartupInitializer? startup = null)
    {
        _hub = hub;
        _songs = songs;
        _artwork = artwork;
        _artworkOptions = artworkOptions.Value;
        _songsOptions = songsOptions.Value;
        _options = options.Value;
        _readContext = readContext;
        _startup = startup;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public void Notify(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (_pendingLock)
            _pending.Add(reason);
        _signals.Writer.TryWrite(true);
    }

    /// <summary>Builds the full-state frame sent immediately on connection.</summary>
    public ReadOnlyMemory<byte> CreateHelloFrame() =>
        SerializeFrame(
            "sync_hello",
            Array.Empty<string>(),
            spreadMs: 0);

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        var subscribed = false;
        try
        {
            if (_startup is not null)
            {
                await _startup.WaitForReadyAsync(stoppingToken);
            }

            _artwork.SnapshotChanged += OnArtworkSnapshotChanged;
            subscribed = true;
            var observerState = GetObserverState();
            while (!stoppingToken.IsCancellationRequested)
            {
                using var waitCancellation =
                    CancellationTokenSource
                        .CreateLinkedTokenSource(stoppingToken);
                var observer = Task.Delay(
                    ObserverInterval,
                    _timeProvider,
                    waitCancellation.Token);
                var waitSignal = _signals.Reader
                    .WaitToReadAsync(waitCancellation.Token)
                    .AsTask();
                var completed =
                    await Task.WhenAny(observer, waitSignal);
                waitCancellation.Cancel();
                if (completed == observer)
                {
                    try
                    {
                        await waitSignal;
                    }
                    catch (OperationCanceledException)
                        when (!stoppingToken.IsCancellationRequested)
                    {
                    }

                    var nextState = GetObserverState();
                    foreach (var reason in
                             CompareObserverState(
                                 observerState,
                                 nextState))
                    {
                        AddPending(reason);
                    }

                    observerState = nextState;
                    if (!HasPending())
                        continue;
                }
                else
                {
                    try
                    {
                        await observer;
                    }
                    catch (OperationCanceledException)
                        when (!stoppingToken.IsCancellationRequested)
                    {
                    }

                    if (!await waitSignal)
                        break;
                    while (_signals.Reader.TryRead(out _))
                    {
                    }
                }

                var changed = await CoalesceAsync(
                    stoppingToken);
                if (changed.Contains(
                        "publication",
                        StringComparer.Ordinal))
                {
                    await WaitForPublicationAlignmentAsync(
                        stoppingToken);
                }

                _hub.Broadcast(
                    SerializeFrame(
                        "sync_changed",
                        changed,
                        GetSpreadMs()));
            }
        }
        catch (OperationCanceledException)
            when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (subscribed)
                _artwork.SnapshotChanged -= OnArtworkSnapshotChanged;
        }
    }

    internal async Task<bool> WaitForSignalForTestAsync(
        CancellationToken cancellationToken)
    {
        if (!await _signals.Reader.WaitToReadAsync(cancellationToken))
            return false;
        while (_signals.Reader.TryRead(out _))
        {
        }
        return true;
    }

    internal async Task<string[]> CoalesceAsync(
        CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        var trailing = _timeProvider.GetTimestamp()
                       + ToTimestampTicks(TrailingWait);
        var maximum = started + ToTimestampTicks(MaximumWait);
        while (true)
        {
            var now = _timeProvider.GetTimestamp();
            var remaining = Math.Min(trailing, maximum) - now;
            if (remaining <= 0)
                return TakePending();

            using var waitCancellation =
                CancellationTokenSource
                    .CreateLinkedTokenSource(cancellationToken);
            var delay = Task.Delay(
                TimeSpan.FromSeconds(
                    remaining
                    / (double)_timeProvider.TimestampFrequency),
                _timeProvider,
                waitCancellation.Token);
            var waitSignal = _signals.Reader
                .WaitToReadAsync(waitCancellation.Token)
                .AsTask();
            var completed = await Task.WhenAny(delay, waitSignal);
            waitCancellation.Cancel();
            if (completed != waitSignal)
            {
                try
                {
                    await waitSignal;
                }
                catch (OperationCanceledException)
                    when (!cancellationToken.IsCancellationRequested)
                {
                }

                return TakePending();
            }

            try
            {
                await delay;
            }
            catch (OperationCanceledException)
                when (!cancellationToken.IsCancellationRequested)
            {
            }

            if (!await waitSignal)
                return TakePending();
            while (_signals.Reader.TryRead(out _))
            {
            }

            trailing = _timeProvider.GetTimestamp()
                       + ToTimestampTicks(TrailingWait);
        }
    }

    private async Task WaitForPublicationAlignmentAsync(
        CancellationToken cancellationToken)
    {
        var publicationId =
            _readContext.GetPointers().CurrentPublicationId;
        if (!publicationId.HasValue)
            return;
        var deadline =
            _timeProvider.GetUtcNow() + AlignmentWait;
        while (_timeProvider.GetUtcNow() < deadline)
        {
            var songs = _songs.GetView();
            if (songs?.PublicationId >= publicationId)
                return;
            await Task.Delay(
                TimeSpan.FromMilliseconds(100),
                _timeProvider,
                cancellationToken);
        }
    }

    private void OnArtworkSnapshotChanged(
        ArtworkSyncSnapshot snapshot) =>
        Notify("artwork");

    private string[] TakePending()
    {
        lock (_pendingLock)
        {
            var reasons = _pending
                .OrderBy(
                    reason => reason,
                    StringComparer.Ordinal)
                .ToArray();
            _pending.Clear();
            return reasons;
        }
    }

    private bool HasPending()
    {
        lock (_pendingLock)
            return _pending.Count > 0;
    }

    private void AddPending(string reason)
    {
        lock (_pendingLock)
            _pending.Add(reason);
    }

    private byte[] SerializeFrame(
        string type,
        IReadOnlyCollection<string> changed,
        int spreadMs)
    {
        var state = GetDomainPositions();
        var payload = type == "sync_hello"
            ? (object)new
            {
                type,
                v = 1,
                seq = Interlocked.Increment(ref _sequence),
                publicationId =
                    _readContext.GetPointers()
                        .CurrentPublicationId,
                domains = state,
                spreadMs,
            }
            : new
            {
                type,
                v = 1,
                seq = Interlocked.Increment(ref _sequence),
                publicationId =
                    _readContext.GetPointers()
                        .CurrentPublicationId,
                domains = state,
                changed,
                spreadMs,
            };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        return bytes.LongLength <= 1024
            ? bytes
            : throw new InvalidOperationException(
                "Sync hint frame exceeds the 1 KiB protocol limit.");
    }

    private Dictionary<string, string> GetDomainPositions()
    {
        var result = new Dictionary<string, string>(
            StringComparer.Ordinal);
        if (_artworkOptions.Enabled)
        {
            var artwork = _artwork.GetSnapshot();
            result["artwork"] =
                $"{artwork.Epoch}.{artwork.Revision}";
        }

        if (_songsOptions.Enabled)
        {
            var songs = _songs.GetView();
            if (songs is not null && songs.Items.Count > 0)
            {
                result["songs"] =
                    $"{songs.Epoch}.{songs.Revision}";
            }
        }

        return result;
    }

    private int GetSpreadMs()
    {
        var target = Math.Max(1, _options.TargetSyncRps);
        var spread = (int)Math.Ceiling(
            _hub.ConnectionCount
            * 1000d
            / target);
        return Math.Clamp(spread, 0, 30_000);
    }

    private ObserverState GetObserverState() =>
        new(
            _readContext.GetPointers().CurrentPublicationId,
            _artwork.GetSnapshot() is var artwork
                ? $"{artwork.Epoch}.{artwork.Revision}"
                : null,
            _songs.GetView() is { } songs
                ? $"{songs.Epoch}.{songs.Revision}"
                : null);

    private static IEnumerable<string> CompareObserverState(
        ObserverState previous,
        ObserverState next)
    {
        if (previous.PublicationId != next.PublicationId)
            yield return "publication";
        if (!string.Equals(
                previous.Artwork,
                next.Artwork,
                StringComparison.Ordinal))
        {
            yield return "artwork";
        }

        if (!string.Equals(
                previous.Songs,
                next.Songs,
                StringComparison.Ordinal))
        {
            yield return "songs";
        }
    }

    private long ToTimestampTicks(TimeSpan duration) =>
        checked((long)(
            _timeProvider.TimestampFrequency
            * duration.TotalSeconds));

    private sealed record ObserverState(
        long? PublicationId,
        string? Artwork,
        string? Songs);
}
