using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading.Channels;
using FortniteFestival.Core;
using FortniteFestival.Core.Services;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Artwork;

/// <summary>Reconciles provider album art into the versioned immutable mirror.</summary>
public sealed class ArtworkSyncMirrorService
    : BackgroundService, IArtworkSyncMirrorTrigger
{
    public const string HttpClientName = "ArtworkSyncMirror";

    private readonly Channel<bool> _triggers = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
        });
    private readonly Func<IReadOnlyList<Song>> _catalogProvider;
    private readonly StartupInitializer? _startup;
    private readonly ArtworkSyncStore _store;
    private readonly HttpClient _httpClient;
    private readonly ArtworkSyncOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ArtworkSyncMirrorService> _log;

    public ArtworkSyncMirrorService(
        FestivalService festivalService,
        StartupInitializer startup,
        ArtworkSyncStore store,
        IHttpClientFactory httpClientFactory,
        IOptions<ArtworkSyncOptions> options,
        ILogger<ArtworkSyncMirrorService> log,
        TimeProvider? timeProvider = null)
        : this(
            () => festivalService.Songs,
            startup,
            store,
            httpClientFactory.CreateClient(HttpClientName),
            options.Value,
            log,
            timeProvider ?? TimeProvider.System)
    {
    }

    internal ArtworkSyncMirrorService(
        Func<IReadOnlyList<Song>> catalogProvider,
        StartupInitializer? startup,
        ArtworkSyncStore store,
        HttpClient httpClient,
        ArtworkSyncOptions options,
        ILogger<ArtworkSyncMirrorService> log,
        TimeProvider timeProvider)
    {
        _catalogProvider = catalogProvider;
        _startup = startup;
        _store = store;
        _httpClient = httpClient;
        _options = options;
        _log = log;
        _timeProvider = timeProvider;
    }

    public void TriggerReconcile() =>
        _triggers.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        try
        {
            if (_startup is not null)
            {
                await _startup.WaitForReadyAsync(stoppingToken);
            }

            if (_options.InitialDelay > TimeSpan.Zero)
            {
                await Task.Delay(
                    _options.InitialDelay,
                    _timeProvider,
                    stoppingToken);
            }

            var consecutiveFailures = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                if (await RunPassSafelyAsync(stoppingToken))
                {
                    consecutiveFailures = 0;
                    await WaitForNextPassAsync(stoppingToken);
                    continue;
                }

                consecutiveFailures++;
                await Task.Delay(
                    GetFailureBackoff(consecutiveFailures),
                    _timeProvider,
                    stoppingToken);
            }
        }
        catch (OperationCanceledException)
            when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _log.LogError(
                exception,
                "Artwork sync mirror stopped unexpectedly.");
        }
    }

    internal async Task<bool> RunPassSafelyAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            await ReconcileOnceAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _log.LogError(
                exception,
                "Artwork sync mirror pass failed; it will be retried.");
            return false;
        }
    }

    /// <summary>Runs one lock-protected mirror reconciliation pass.</summary>
    internal async Task<ArtworkSyncMirrorPassResult>
        ReconcileOnceAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return ArtworkSyncMirrorPassResult.Disabled;
        if (!_store.TryAcquireWriterLock(out var writerLock))
        {
            _log.LogDebug(
                "Skipped artwork mirror pass because another process holds the writer lock.");
            return ArtworkSyncMirrorPassResult.LockContended;
        }

        using (writerLock)
        {
            _store.SweepTemporaryDirectory(writerLock);
            ArtworkSyncManifest manifest;
            try
            {
                manifest =
                    _store.LoadManifestForWriter(writerLock);
            }
            catch (ArtworkManifestUnavailableException)
            {
                return ArtworkSyncMirrorPassResult
                    .ManifestUnavailable;
            }

            var catalog = SnapshotCatalog();
            var catalogCollapsed =
                catalog.Count == 0
                || manifest.Items.Count > 0
                && catalog.Count * 2L < manifest.Items.Count;
            if (catalogCollapsed)
            {
                _log.LogWarning(
                    "Artwork mirror catalog collapse guard is active. Count={Count}; Existing={Existing}; removals will be skipped.",
                    catalog.Count,
                    manifest.Items.Count);
            }

            manifest.CatalogCount = catalog.Count;
            var availableFreeBytes =
                _store.AvailableFreeBytes();
            var lowDisk =
                availableFreeBytes < _options.MinFreeBytes;
            if (lowDisk)
            {
                _log.LogWarning(
                    "Artwork mirror downloads are paused because available storage is below the configured reserve. Available={Available}; Minimum={Minimum}.",
                    availableFreeBytes,
                    _options.MinFreeBytes);
            }

            var plans = lowDisk
                ? []
                : BuildFetchPlans(catalog, manifest).ToArray();
            var completedDownloads = 0;
            var aborted = false;

            for (var offset = 0;
                 offset < plans.Length && !aborted;
                 offset += Math.Max(1, _options.BatchCommitSize))
            {
                var batch = plans
                    .Skip(offset)
                    .Take(Math.Max(1, _options.BatchCommitSize))
                    .ToArray();
                var results =
                    await FetchBatchAsync(
                        batch,
                        cancellationToken);
                foreach (var result in results)
                {
                    completedDownloads++;
                    if (result.Kind
                        == ArtworkFetchKind.RateLimited)
                    {
                        aborted = true;
                        manifest.NextPassAt =
                            MinDate(
                                manifest.NextPassAt,
                                result.NextRetryAt);
                        RecordFailure(
                            manifest,
                            result.Source,
                            result.NextRetryAt);
                        continue;
                    }

                    await ApplyFetchResultAsync(
                        writerLock,
                        manifest,
                        result,
                        cancellationToken);
                }

                CompactChanges(manifest);
                _store.CommitManifest(writerLock, manifest);
            }

            if (!aborted)
            {
                ApplyRemovals(
                    manifest,
                    catalog,
                    catalogCollapsed);
                manifest.InitialPassComplete = true;
                var retryTimes = manifest.Failures.Values
                    .Select(failure => failure.NextRetryAt)
                    .ToArray();
                manifest.NextPassAt = retryTimes.Length == 0
                    ? null
                    : retryTimes.Min();
            }
            else if (!catalogCollapsed)
            {
                PruneNonCatalogFailures(manifest, catalog);
            }

            await _store.CollectGarbageAsync(
                writerLock,
                manifest,
                cancellationToken);
            CompactChanges(manifest);
            _store.CommitManifest(writerLock, manifest);

            return new ArtworkSyncMirrorPassResult(
                completedDownloads,
                aborted,
                catalogCollapsed);
        }
    }

    private IReadOnlyDictionary<string, ArtworkCatalogSource>
        SnapshotCatalog()
    {
        var catalog =
            new Dictionary<string, ArtworkCatalogSource>(
                StringComparer.Ordinal);
        foreach (var song in _catalogProvider())
        {
            var songId = song.track?.su;
            var sourceUrl = song.track?.au;
            if (string.IsNullOrWhiteSpace(songId)
                || string.IsNullOrWhiteSpace(sourceUrl))
            {
                continue;
            }

            var raw = FSTService.Api.AlbumArtUrl.Trim(sourceUrl);
            if (string.IsNullOrEmpty(raw))
                continue;
            catalog[songId] = new ArtworkCatalogSource(
                songId,
                sourceUrl,
                raw,
                new DateTimeOffset(
                    DateTime.SpecifyKind(
                        song.lastModified,
                        song.lastModified.Kind
                            == DateTimeKind.Unspecified
                            ? DateTimeKind.Utc
                            : song.lastModified.Kind)));
        }

        return catalog;
    }

    private IEnumerable<ArtworkFetchPlan> BuildFetchPlans(
        IReadOnlyDictionary<string, ArtworkCatalogSource> catalog,
        ArtworkSyncManifest manifest)
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var source in catalog.Values
                     .OrderBy(source => source.SongId,
                         StringComparer.Ordinal))
        {
            manifest.Items.TryGetValue(
                source.SongId,
                out var existing);
            manifest.Failures.TryGetValue(
                source.SongId,
                out var failure);
            var failureApplies = failure is not null
                && string.Equals(
                    failure.SourceUrl,
                    source.SourceUrl,
                    StringComparison.Ordinal);
            if (failureApplies
                && failure!.NextRetryAt > now)
            {
                continue;
            }

            var missingObject = existing is not null
                && !ObjectFileExistsWithExpectedSize(existing);
            var fullGet = existing is null
                          || !string.Equals(
                              existing.SourceUrl,
                              source.SourceUrl,
                              StringComparison.Ordinal)
                          || missingObject
                          || failure is not null;
            var sourceChanged = existing is not null
                                && existing.SourceLastModified
                                    != source.LastModified;
            var conditional = !fullGet
                              && existing is not null
                              && (sourceChanged
                                  || existing.VerifiedAt
                                      + _options.RevalidateInterval
                                      <= now);
            if (fullGet || conditional)
            {
                yield return new ArtworkFetchPlan(
                    source,
                    existing,
                    conditional);
            }
        }
    }

    private async Task<IReadOnlyList<ArtworkFetchResult>>
        FetchBatchAsync(
            IReadOnlyList<ArtworkFetchPlan> plans,
            CancellationToken cancellationToken)
    {
        var results = new ConcurrentBag<ArtworkFetchResult>();
        using var abort = CancellationTokenSource
            .CreateLinkedTokenSource(cancellationToken);
        try
        {
            await Parallel.ForEachAsync(
                plans,
                new ParallelOptions
                {
                    CancellationToken = abort.Token,
                    MaxDegreeOfParallelism = Math.Max(
                        1,
                        _options.MaxConcurrency),
                },
                async (plan, token) =>
                {
                    var result = await FetchAsync(plan, token);
                    results.Add(result);
                    if (result.Kind == ArtworkFetchKind.RateLimited)
                        abort.Cancel();
                });
        }
        catch (OperationCanceledException)
            when (!cancellationToken.IsCancellationRequested
                  && abort.IsCancellationRequested)
        {
        }
        return results.ToArray();
    }

    private async Task<ArtworkFetchResult> FetchAsync(
        ArtworkFetchPlan plan,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(
                plan.Source.SourceUrl,
                UriKind.Absolute,
                out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !_options.AllowedSourceHosts.Contains(
                uri.Host,
                StringComparer.OrdinalIgnoreCase))
        {
            return Failure(
                plan,
                ArtworkFetchKind.InvalidSource,
                "Source URL is not an allowed HTTPS artwork origin.");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            uri);
        if (plan.Conditional)
        {
            if (!string.IsNullOrWhiteSpace(plan.Existing?.ETag)
                && EntityTagHeaderValue.TryParse(
                    plan.Existing.ETag,
                    out var etag))
            {
                request.Headers.IfNoneMatch.Add(etag);
            }

            if (plan.Existing?.LastModifiedHeader is
                { } lastModified)
            {
                request.Headers.IfModifiedSince = lastModified;
            }
        }

        try
        {
            using var timeout = CancellationTokenSource
                .CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.DownloadTimeout);
            using var response =
                await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token);
            if (response.StatusCode
                is HttpStatusCode.TooManyRequests
                or HttpStatusCode.ServiceUnavailable)
            {
                return new ArtworkFetchResult(
                    ArtworkFetchKind.RateLimited,
                    plan.Source,
                    plan.Existing,
                    null,
                    string.Empty,
                    0,
                    string.Empty,
                    null,
                    null,
                    GetRateLimitRetryAt(response),
                    $"Artwork source returned {(int)response.StatusCode}.");
            }

            if (response.StatusCode
                == HttpStatusCode.NotModified
                && plan.Existing is not null)
            {
                return new ArtworkFetchResult(
                    ArtworkFetchKind.Unchanged,
                    plan.Source,
                    plan.Existing,
                    null,
                    string.Empty,
                    0,
                    string.Empty,
                    response.Headers.ETag?.ToString(),
                    response.Content.Headers.LastModified,
                    null,
                    null);
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                return Failure(
                    plan,
                    ArtworkFetchKind.Failed,
                    $"Artwork source returned {(int)response.StatusCode}.");
            }

            if (response.Content.Headers.ContentLength
                > _options.MaxBytes)
            {
                return Failure(
                    plan,
                    ArtworkFetchKind.Failed,
                    "Artwork exceeds the configured byte cap.");
            }

            var bytes = await ReadBoundedAsync(
                response.Content,
                cancellationToken);
            if (bytes.Length == 0
                || !TryGetContentType(
                    bytes,
                    out var contentType))
            {
                return Failure(
                    plan,
                    ArtworkFetchKind.Failed,
                    "Artwork payload did not contain supported magic bytes.");
            }

            var sha256 = Convert
                .ToHexStringLower(SHA256.HashData(bytes));
            return new ArtworkFetchResult(
                ArtworkFetchKind.Downloaded,
                plan.Source,
                plan.Existing,
                bytes,
                sha256,
                bytes.LongLength,
                contentType,
                response.Headers.ETag?.ToString(),
                response.Content.Headers.LastModified,
                null,
                null);
        }
        catch (Exception exception)
            when (exception is HttpRequestException
                or IOException
                or OperationCanceledException
                or TaskCanceledException)
        {
            return cancellationToken.IsCancellationRequested
                ? throw new OperationCanceledException(
                    cancellationToken)
                : Failure(
                    plan,
                    ArtworkFetchKind.Failed,
                    exception.Message);
        }
    }

    private async Task ApplyFetchResultAsync(
        ArtworkSyncWriterLease lease,
        ArtworkSyncManifest manifest,
        ArtworkFetchResult result,
        CancellationToken cancellationToken)
    {
        if (result.Kind == ArtworkFetchKind.Unchanged)
        {
            var existing = result.Existing!;
            manifest.Items[result.Source.SongId] = existing with
            {
                SourceLastModified = result.Source.LastModified,
                VerifiedAt = _timeProvider.GetUtcNow(),
                ETag = result.ETag ?? existing.ETag,
                LastModifiedHeader =
                    result.LastModifiedHeader
                    ?? existing.LastModifiedHeader,
            };
            manifest.Failures.Remove(result.Source.SongId);
            return;
        }

        if (result.Kind != ArtworkFetchKind.Downloaded)
        {
            if (result.Kind != ArtworkFetchKind.InvalidSource
                && result.Kind != ArtworkFetchKind.Failed)
            {
                return;
            }

            var failures = manifest.Failures.TryGetValue(
                    result.Source.SongId,
                    out var previous)
                ? previous.Failures + 1
                : 1;
            var delayMinutes = Math.Min(
                24 * 60,
                5 * Math.Pow(2, Math.Min(10, failures)));
            RecordFailure(
                manifest,
                result.Source,
                _timeProvider.GetUtcNow()
                    + TimeSpan.FromMinutes(delayMinutes),
                failures);
            _log.LogWarning(
                "Artwork mirror item failed for {SongId}: {Reason}",
                result.Source.SongId,
                result.Error);
            return;
        }

        var downloaded = result.Bytes!;
        await _store.WriteObjectAsync(
            lease,
            result.Sha256!,
            downloaded,
            cancellationToken);
        manifest.PendingDeletes.Remove(result.Sha256!);
        var previousItem = result.Existing;
        var changed = previousItem is null
                      || previousItem.Sha256
                          != result.Sha256
                      || previousItem.Raw
                          != result.Source.Raw;
        manifest.Items[result.Source.SongId] = new ArtworkSyncItem
        {
            SongId = result.Source.SongId,
            Raw = result.Source.Raw,
            SourceUrl = result.Source.SourceUrl,
            Sha256 = result.Sha256!,
            Bytes = result.BytesCount,
            ContentType = result.ContentType!,
            ETag = result.ETag,
            LastModifiedHeader = result.LastModifiedHeader,
            SourceLastModified = result.Source.LastModified,
            VerifiedAt = _timeProvider.GetUtcNow(),
        };
        manifest.Failures.Remove(result.Source.SongId);
        if (changed)
        {
            AddChange(
                manifest,
                "upsert",
                result.Source.SongId);
            if (previousItem is not null
                && previousItem.Sha256 != result.Sha256)
            {
                AddPendingDelete(
                    manifest,
                    previousItem);
            }
        }
    }

    private void ApplyRemovals(
        ArtworkSyncManifest manifest,
        IReadOnlyDictionary<string, ArtworkCatalogSource> catalog,
        bool catalogCollapsed)
    {
        if (catalogCollapsed)
            return;

        foreach (var songId in manifest.Items.Keys
                     .Where(songId => !catalog.ContainsKey(songId))
                     .Order(StringComparer.Ordinal)
                     .ToArray())
        {
            var item = manifest.Items[songId];
            manifest.Items.Remove(songId);
            manifest.Failures.Remove(songId);
            AddChange(manifest, "remove", songId);
            AddPendingDelete(manifest, item);
        }

        foreach (var songId in manifest.Failures.Keys
                     .Where(songId => !catalog.ContainsKey(songId))
                     .ToArray())
        {
            manifest.Failures.Remove(songId);
        }
    }

    private static void PruneNonCatalogFailures(
        ArtworkSyncManifest manifest,
        IReadOnlyDictionary<string, ArtworkCatalogSource> catalog)
    {
        foreach (var songId in manifest.Failures.Keys
                     .Where(songId => !catalog.ContainsKey(songId))
                     .ToArray())
        {
            manifest.Failures.Remove(songId);
        }
    }

    private bool ObjectFileExistsWithExpectedSize(
        ArtworkSyncItem item)
    {
        try
        {
            var information = new FileInfo(
                Path.Combine(
                    _store.ObjectDirectory,
                    $"{item.Sha256}.img"));
            return information.Exists
                && information.Length == item.Bytes;
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void AddChange(
        ArtworkSyncManifest manifest,
        string kind,
        string songId)
    {
        manifest.Revision++;
        manifest.Changes.Add(
            new ArtworkSyncChange(
                manifest.Revision,
                kind,
                songId,
                _timeProvider.GetUtcNow()));
    }

    private void AddPendingDelete(
        ArtworkSyncManifest manifest,
        ArtworkSyncItem item)
    {
        if (manifest.Items.Values.Any(candidate =>
                candidate.Sha256 == item.Sha256))
        {
            return;
        }

        manifest.PendingDeletes[item.Sha256] =
            new ArtworkSyncPendingDelete
            {
                Sha256 = item.Sha256,
                ContentType = item.ContentType,
                RemoveNotBefore = _timeProvider.GetUtcNow()
                                  + _options.OrphanGrace,
            };
    }

    private static void RecordFailure(
        ArtworkSyncManifest manifest,
        ArtworkCatalogSource source,
        DateTimeOffset? nextRetryAt,
        int? failureCount = null)
    {
        var previousCount =
            manifest.Failures.TryGetValue(
                source.SongId,
                out var previous)
                ? previous.Failures
                : 0;
        manifest.Failures[source.SongId] =
            new ArtworkSyncFailure
            {
                Failures = failureCount ?? previousCount + 1,
                NextRetryAt = nextRetryAt
                              ?? DateTimeOffset.MaxValue,
                SourceUrl = source.SourceUrl,
            };
    }

    private void CompactChanges(ArtworkSyncManifest manifest)
    {
        var oldest = _timeProvider.GetUtcNow()
                     - _options.ChangeRetention;
        var retained = manifest.Changes
            .Where(change => change.OccurredAt >= oldest)
            .OrderBy(change => change.Revision)
            .ToList();
        if (retained.Count > _options.MaxChangeEntries)
        {
            retained = retained
                .Skip(retained.Count - _options.MaxChangeEntries)
                .ToList();
        }

        if (retained.Count != manifest.Changes.Count)
        {
            var retainedRevisions = retained
                .Select(change => change.Revision)
                .ToArray();
            var minRetained = retainedRevisions.Length == 0
                ? manifest.Revision
                : retainedRevisions[0] - 1;
            manifest.MinRetainedRevision = Math.Max(
                manifest.MinRetainedRevision,
                minRetained);
            manifest.Changes = retained;
        }
    }

    private TimeSpan GetFailureBackoff(int consecutiveFailures)
    {
        var interval = _options.Interval > TimeSpan.Zero
            ? _options.Interval
            : TimeSpan.FromMinutes(30);
        var exponent = Math.Min(30, consecutiveFailures - 1);
        var requestedTicks = TimeSpan.FromMinutes(1).Ticks
            * Math.Pow(2, exponent);
        if (requestedTicks >= interval.Ticks)
        {
            return interval;
        }

        return TimeSpan.FromTicks((long)requestedTicks);
    }

    private async Task WaitForNextPassAsync(
        CancellationToken cancellationToken)
    {
        var interval = _options.Interval > TimeSpan.Zero
            ? _options.Interval
            : TimeSpan.FromMinutes(30);
        var nextPassAt = _store.GetSnapshot().NextPassAt;
        if (nextPassAt.HasValue)
        {
            var untilRetry = nextPassAt.Value
                              - _timeProvider.GetUtcNow();
            if (untilRetry > TimeSpan.Zero
                && untilRetry < interval)
            {
                interval = untilRetry;
            }
        }

        using var waitCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
        var delay = Task.Delay(
            interval,
            _timeProvider,
            waitCancellation.Token);
        var trigger = _triggers.Reader
            .ReadAsync(waitCancellation.Token)
            .AsTask();
        var completed = await Task.WhenAny(delay, trigger);
        waitCancellation.Cancel();
        if (completed == trigger)
        {
            await trigger;
        }
        else
        {
            try
            {
                await trigger;
            }
            catch (OperationCanceledException)
                when (!cancellationToken.IsCancellationRequested)
            {
            }
        }
    }

    private async Task<byte[]> ReadBoundedAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        await using var input =
            await content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var read = await input.ReadAsync(
                buffer.AsMemory(0, buffer.Length),
                cancellationToken);
            if (read == 0)
                return output.ToArray();
            if (output.Length + read > _options.MaxBytes)
                throw new IOException(
                    "Artwork payload exceeds the configured byte cap.");
            await output.WriteAsync(
                buffer.AsMemory(0, read),
                cancellationToken);
        }
    }

    private DateTimeOffset? GetRateLimitRetryAt(
        HttpResponseMessage response)
    {
        var now = _timeProvider.GetUtcNow();
        var retryAfter = response.Headers.RetryAfter;
        var requested = retryAfter?.Delta
                        ?? (retryAfter?.Date - now);
        var delay = requested.HasValue
                    && requested.Value > TimeSpan.Zero
            ? requested.Value
            : _options.Interval;
        return now
               + (delay > TimeSpan.FromMinutes(10)
                   ? TimeSpan.FromMinutes(10)
                   : delay);
    }

    private ArtworkFetchResult Failure(
        ArtworkFetchPlan plan,
        ArtworkFetchKind kind,
        string error) =>
        new(
            kind,
            plan.Source,
            plan.Existing,
            null,
            string.Empty,
            0,
            string.Empty,
            null,
            null,
            null,
            error);

    private static DateTimeOffset? MinDate(
        DateTimeOffset? left,
        DateTimeOffset? right) =>
        !left.HasValue
            ? right
            : !right.HasValue
                ? left
                : left < right
                    ? left
                    : right;

    internal static bool TryGetContentType(
        ReadOnlySpan<byte> bytes,
        out string contentType)
    {
        if (bytes.Length >= 8
            && bytes[..8].SequenceEqual(
                new byte[]
                {
                    0x89, 0x50, 0x4E, 0x47,
                    0x0D, 0x0A, 0x1A, 0x0A,
                }))
        {
            contentType = "image/png";
            return true;
        }

        if (bytes.Length >= 3
            && bytes[0] == 0xFF
            && bytes[1] == 0xD8
            && bytes[2] == 0xFF)
        {
            contentType = "image/jpeg";
            return true;
        }

        if (bytes.Length >= 12
            && bytes[..4].SequenceEqual("RIFF"u8)
            && bytes[8..12].SequenceEqual("WEBP"u8))
        {
            contentType = "image/webp";
            return true;
        }

        contentType = string.Empty;
        return false;
    }
}

internal sealed record ArtworkSyncMirrorPassResult(
    int DownloadAttempts,
    bool Aborted,
    bool CatalogCollapsed)
{
    internal static ArtworkSyncMirrorPassResult Disabled { get; } =
        new(0, false, false);
    internal static ArtworkSyncMirrorPassResult LockContended { get; } =
        new(0, false, false);
    internal static ArtworkSyncMirrorPassResult ManifestUnavailable { get; } =
        new(0, false, false);
}

internal sealed record ArtworkCatalogSource(
    string SongId,
    string SourceUrl,
    string Raw,
    DateTimeOffset LastModified);

internal sealed record ArtworkFetchPlan(
    ArtworkCatalogSource Source,
    ArtworkSyncItem? Existing,
    bool Conditional);

internal enum ArtworkFetchKind
{
    Downloaded,
    Unchanged,
    RateLimited,
    InvalidSource,
    Failed,
}

internal sealed record ArtworkFetchResult(
    ArtworkFetchKind Kind,
    ArtworkCatalogSource Source,
    ArtworkSyncItem? Existing,
    byte[]? Bytes,
    string? Sha256,
    long BytesCount,
    string? ContentType,
    string? ETag,
    DateTimeOffset? LastModifiedHeader,
    DateTimeOffset? NextRetryAt,
    string? Error);
