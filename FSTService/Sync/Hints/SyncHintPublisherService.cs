using System.Text.Json;
using System.Threading.Channels;
using FSTService.Api;
using FSTService.Sync.Artwork;
using FSTService.Sync.Shop;
using FSTService.Sync.Songs;
using FSTService.Sync.Offline;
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
    private readonly ShopSyncStore? _shop;
    private readonly ShopSyncOptions _shopOptions;
    private readonly SyncHintOptions _options;
    private readonly PublicationReadContextService _readContext;
    private readonly StartupInitializer? _startup;
    private readonly TimeProvider _timeProvider;
    private readonly OfflineSyncManifestCache? _offline;
    private readonly OfflineSyncOptions _offlineOptions;
    private readonly ILogger<SyncHintPublisherService>? _log;
    private readonly IOfflineSubjectWatermarkReader? _subjectWatermarks;
    private string? _cachedSubjectPosition;
    private long _v1Sequence, _v2Sequence;
    private long? _lastSubjectsBroadcastTimestamp;
    private bool _subjectsDirty;

    public SyncHintPublisherService(
        SyncHintHub hub,
        SongsSyncStore songs,
        ArtworkSyncStore artwork,
        IOptions<ArtworkSyncOptions> artworkOptions,
        IOptions<SongsSyncOptions> songsOptions,
        IOptions<SyncHintOptions> options,
        PublicationReadContextService readContext,
        TimeProvider? timeProvider = null,
        StartupInitializer? startup = null,
        OfflineSyncManifestCache? offline = null,
        IOptions<OfflineSyncOptions>? offlineOptions = null,
        ILogger<SyncHintPublisherService>? log = null,
        IOfflineSubjectWatermarkReader? subjectWatermarks = null,
        ShopSyncStore? shop = null,
        IOptions<ShopSyncOptions>? shopOptions = null)
    {
        _hub = hub;
        _songs = songs;
        _artwork = artwork;
        _artworkOptions = artworkOptions.Value;
        _songsOptions = songsOptions.Value;
        _shop = shop;
        _shopOptions = shopOptions?.Value ?? new();
        _options = options.Value;
        _readContext = readContext;
        _startup = startup;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _offline = offline;
        _offlineOptions = offlineOptions?.Value ?? new();
        _log = log;
        _subjectWatermarks = subjectWatermarks;
    }

    public void Notify(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (_pendingLock)
            _pending.Add(reason);
        _signals.Writer.TryWrite(true);
    }

    /// <summary>Builds the full-state frame sent immediately on connection.</summary>
    public ReadOnlyMemory<byte> CreateHelloFrame() => CreateHelloFrame(1);

    public ReadOnlyMemory<byte> CreateHelloFrame(int version) =>
        SerializeFrame(
            "sync_hello",
            Array.Empty<string>(),
            spreadMs: 0, version);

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
            await RefreshSubjectWatermarkAsync(stoppingToken);
            var observerState = GetObserverState();
            var nextObserverTimestamp = _timeProvider.GetTimestamp() + ToTimestampTicks(ObserverInterval);

            async Task ObserveIfDueAsync(CancellationToken ct)
            {
                if (_timeProvider.GetTimestamp() < nextObserverTimestamp) return;
                await RefreshSubjectWatermarkAsync(ct);
                var nextState = GetObserverState();
                foreach (var reason in CompareObserverState(observerState, nextState))
                    AddPending(reason);
                observerState = nextState;
                nextObserverTimestamp = _timeProvider.GetTimestamp() + ToTimestampTicks(ObserverInterval);
                if (!HasPending() && _subjectsDirty && IsSubjectsBroadcastReady())
                    PublishChanged(["offline-subjects"]);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                await ObserveIfDueAsync(stoppingToken);
                if (!HasPending())
                {
                    using var waitCancellation =
                        CancellationTokenSource
                            .CreateLinkedTokenSource(stoppingToken);
                    var remainingTicks = nextObserverTimestamp - _timeProvider.GetTimestamp();
                    var remaining = remainingTicks > 0 ? FromTimestampTicks(remainingTicks) : TimeSpan.Zero;
                    var observer = Task.Delay(
                        remaining,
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
                    await ObserveIfDueAsync(stoppingToken);
                }

                var changed = await CoalesceAsync(
                    stoppingToken, () => nextObserverTimestamp, ObserveIfDueAsync);
                if (changed.Contains(
                        "publication",
                        StringComparer.Ordinal))
                {
                    await WaitForPublicationAlignmentAsync(
                        stoppingToken);
                }

                PublishChanged(changed);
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
        CancellationToken cancellationToken,
        Func<long>? observerDeadlineTimestamp = null,
        Func<CancellationToken, Task>? observe = null)
    {
        var started = _timeProvider.GetTimestamp();
        var trailing = _timeProvider.GetTimestamp()
                       + ToTimestampTicks(TrailingWait);
        var maximum = started + ToTimestampTicks(MaximumWait);
        while (true)
        {
            if (observe is not null) await observe(cancellationToken);
            var now = _timeProvider.GetTimestamp();
            var remaining = Math.Min(trailing, maximum) - now;
            if (remaining <= 0)
                return TakePending();

            var delayTime = FromTimestampTicks(remaining);
            if (observerDeadlineTimestamp is not null)
            {
                var observerRemainingTicks = observerDeadlineTimestamp() - now;
                var observerRemaining = observerRemainingTicks > 0
                    ? FromTimestampTicks(observerRemainingTicks)
                    : TimeSpan.Zero;
                if (observerRemaining < delayTime)
                    delayTime = observerRemaining;
            }
            using var waitCancellation =
                CancellationTokenSource
                    .CreateLinkedTokenSource(cancellationToken);
            var delay = Task.Delay(
                delayTime,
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

                continue;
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
        var started = _timeProvider.GetTimestamp();
        while (_timeProvider.GetElapsedTime(started) < AlignmentWait)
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

    internal void PublishChanged(string[] changed)
    {
        var v1 = changed.Where(x => x is "publication" or "songs" or "artwork" or "shop").ToArray();
        if (v1.Length > 0) _hub.Broadcast(1, SerializeFrame("sync_changed", v1, GetSpreadMs(), 1));
        var subjects = changed.Contains("offline-subjects", StringComparer.Ordinal) || _subjectsDirty;
        if (subjects) _subjectsDirty = true;
        var other = changed.Any(x => x != "offline-subjects");
        var canSubjects = other || IsSubjectsBroadcastReady();
        if (subjects && !canSubjects) return;
        if (subjects && canSubjects) { _lastSubjectsBroadcastTimestamp = _timeProvider.GetTimestamp(); _subjectsDirty = false; }
        if (subjects && !changed.Contains("offline-subjects",StringComparer.Ordinal)) changed=changed.Append("offline-subjects").ToArray();
        if (!_offlineOptions.Enabled) changed=changed.Where(x=>x=="offline-subjects" || !x.StartsWith("offline-",StringComparison.Ordinal)).ToArray();
        if (changed.Length > 0)
        {
            var frame = SerializeFrame("sync_changed", changed, GetSpreadMs(), 2);
            if (frame.Length > 0) _hub.Broadcast(2, frame);
        }
    }

    internal byte[] SerializeV1Frame(string type,IReadOnlyCollection<string> changed,int spreadMs)=>SerializeFrame(type,changed,spreadMs,1);
    internal byte[] SerializeV2Frame(string type,IReadOnlyCollection<string> changed,int spreadMs)=>SerializeFrame(type,changed,spreadMs,2);

    private byte[] SerializeFrame(
        string type,
        IReadOnlyCollection<string> changed,
        int spreadMs, int version)
    {
        var state = GetDomainPositions(version);
        byte[] bytes;
        ref var counter = ref (version == 1 ? ref _v1Sequence : ref _v2Sequence);
        var payload = type == "sync_hello"
            ? (object)new
            {
                type,
                v = version,
                seq = Interlocked.Increment(ref counter),
                publicationId =
                    _readContext.GetPointers()
                        .CurrentPublicationId,
                domains = state,
                spreadMs,
            }
            : new
            {
                type,
                v = version,
                seq = Interlocked.Increment(ref counter),
                publicationId =
                    _readContext.GetPointers()
                        .CurrentPublicationId,
                domains = state,
                changed,
                spreadMs,
            };
        bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (version == 1)
            return bytes.LongLength <= 1024 ? bytes : throw new InvalidOperationException("Sync hint frame exceeds the 1 KiB protocol limit.");
        if (bytes.LongLength <= 4096) return bytes;
        state = state.Where(x => x.Key is "artwork" or "songs" or "shop" or "offline-meta" or "offline-subjects")
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        var trimmed = new Dictionary<string, object?> { ["type"] = type, ["v"] = version, ["seq"] = Interlocked.Read(ref counter),
            ["publicationId"] = _readContext.GetPointers().CurrentPublicationId, ["domains"] = state };
        if (type != "sync_hello") trimmed["changed"] = changed;
        trimmed["spreadMs"] = spreadMs;
        bytes = JsonSerializer.SerializeToUtf8Bytes(trimmed);
        if (bytes.LongLength > 4096) { _log?.LogError("Sync v2 hint still exceeds 4 KiB."); return []; }
        _log?.LogWarning("Sync v2 hint exceeded 4 KiB; trimmed offline domains.");
        return bytes;
    }

    private Dictionary<string, string> GetDomainPositions(int version)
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

        if (_shopOptions.Enabled && _shop is not null)
        {
            var shop = _shop.GetView();
            if (shop is not null)
            {
                result["shop"] =
                    $"{shop.Epoch}.{shop.Revision}";
            }
        }

        if (version == 2)
        {
            var snapshot = _offline?.Current;
            if (_offlineOptions.Enabled && snapshot is { State: not null, RefreshFailed: false })
                foreach (var pair in snapshot.Manifests.Where(x => x.Value.Epoch == snapshot.State.LedgerEpoch))
                    result[pair.Key] = $"e{pair.Value.Epoch}.{pair.Value.Revision}";
            var subject = _subjectWatermarks is null ? snapshot?.SubjectsPosition : _cachedSubjectPosition ?? snapshot?.SubjectsPosition;
            if (subject is not null) result["offline-subjects"] = subject;
        }
        return result;
    }

    private async Task RefreshSubjectWatermarkAsync(CancellationToken ct)
    {
        if (_subjectWatermarks is null) return;
        try { _cachedSubjectPosition = await _subjectWatermarks.GetSubjectPositionAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception) { _log?.LogWarning(exception, "Subject sync watermark refresh failed."); }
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
                : null,
            _shop?.GetView() is { } shop
                ? $"{shop.Epoch}.{shop.Revision}"
                : null,
            _offline?.Current.Manifests.ToDictionary(x => x.Key, x => $"{x.Value.Epoch}.{x.Value.Revision}", StringComparer.Ordinal) ?? new(StringComparer.Ordinal),
            _subjectWatermarks is null ? _offline?.Current.SubjectsPosition : _cachedSubjectPosition);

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

        if (!string.Equals(
                previous.Shop,
                next.Shop,
                StringComparison.Ordinal))
        {
            yield return "shop";
        }
        foreach (var domain in next.Offline.Keys.Union(previous.Offline.Keys))
            if (!previous.Offline.TryGetValue(domain, out var a) || !next.Offline.TryGetValue(domain, out var b) || a != b)
                yield return domain;
        if (previous.Subjects != next.Subjects && next.Subjects is not null) yield return "offline-subjects";
    }

    private bool IsSubjectsBroadcastReady() =>
        _lastSubjectsBroadcastTimestamp is not { } last
        || _timeProvider.GetElapsedTime(last) >= TimeSpan.FromSeconds(15);

    private long ToTimestampTicks(TimeSpan duration) =>
        checked((long)(
            _timeProvider.TimestampFrequency
            * duration.TotalSeconds));

    private TimeSpan FromTimestampTicks(long ticks) =>
        TimeSpan.FromSeconds(ticks / (double)_timeProvider.TimestampFrequency);

    private sealed record ObserverState(
        long? PublicationId,
        string? Artwork,
        string? Songs,
        string? Shop,
        Dictionary<string, string> Offline,
        string? Subjects);
}
