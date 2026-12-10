using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using FortniteFestival.Core;
using FortniteFestival.Core.Services;
using FSTService.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace FSTService.Scraping;

public interface ISongInstrumentSupportCache
{
    void RefreshSongInstrumentSupport();
    void RefreshLiveSongInstrumentSupport()
        => RefreshSongInstrumentSupport();
    void InvalidateSongInstrumentSupport();
}

/// <summary>
/// Fetches *all* entries from a Fortnite Festival V1 leaderboard by paging
/// through every page (page 0 … totalPages-1).
///
/// Unlike the Core FestivalService (which fetches only the authenticated
/// user's personal entry via teamAccountIds), this scrapes the full global
/// leaderboard for a given song + instrument combination.
///
/// Both instrument-level and page-level requests are parallelised.
/// </summary>
public class GlobalLeaderboardScraper
    : ILeaderboardQuerier,
      ISongInstrumentSupportCache
{
    private const string EventsBase = "https://events-public-service-live.ol.epicgames.com";

    /// <summary>User-Agent string matching the real Fortnite game client.</summary>
    private const string FortniteUserAgent = "Fortnite/++Fortnite+Release-40.10-CL-52157884 Windows/10.0.26220.1.256.64bit";

    /// <summary>Default max concurrent HTTP requests across ALL instruments for one song.</summary>
    private const int DefaultMaxConcurrency = 16;

    /// <summary>
    /// Generates an X-Epic-Correlation-ID matching the real client format: FN-{22 URL-safe base64 chars}.
    /// </summary>
    private static string GenerateCorrelationId()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return "FN-" + Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    /// <summary>
    /// Applies standard Fortnite client headers to an outbound request.
    /// </summary>
    private static void ApplyFortniteHeaders(HttpRequestMessage req, string accessToken)
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.TryAddWithoutValidation("User-Agent", FortniteUserAgent);
        req.Headers.TryAddWithoutValidation("X-Epic-Correlation-ID", GenerateCorrelationId());
        req.Headers.TryAddWithoutValidation("Accept", "*/*");
        req.Headers.TryAddWithoutValidation("Accept-Encoding", "deflate, gzip");
    }

    /// <summary>
    /// The 9 instrument API keys used in the leaderboard URL.
    /// </summary>
    public static readonly IReadOnlyList<string> AllInstruments = new[]
    {
        "Solo_Guitar",
        "Solo_Bass",
        "Solo_Vocals",
        "Solo_Drums",
        "Solo_PeripheralGuitar",
        "Solo_PeripheralBass",
        "Solo_PeripheralVocals",
        "Solo_PeripheralCymbals",
        "Solo_PeripheralDrums",
    };

    /// <summary>
    /// Earliest Fortnite Festival season in which a given instrument existed.
    /// Used to skip seasonal API calls that cannot possibly return data
    /// (e.g. Pro Lead/Bass before S3, Pro Vocals/Cymbals/Drums before S14).
    /// </summary>
    public static int GetInstrumentLaunchSeason(string instrument) => instrument switch
    {
        "Solo_PeripheralGuitar" or "Solo_PeripheralBass" => 3,
        "Solo_PeripheralVocals" or "Solo_PeripheralCymbals" or "Solo_PeripheralDrums" => 14,
        _ => 1,
    };

    private readonly HttpClient _http;
    private readonly ILogger<GlobalLeaderboardScraper> _log;
    private readonly ScrapeProgressTracker _progress;
    private readonly ResilientHttpExecutor _executor;
    private readonly EpicTrafficCoordinator? _trafficCoordinator;
    private readonly int _maxLookupRetries;
    private readonly FestivalService? _festivalService;
    private readonly IPathDataStore? _pathDataStore;
    private volatile IReadOnlyDictionary<string, PathGenerationState>?
        _pathGenerationStates;
    private readonly object _pathGenerationStatesLock = new();

    /// <summary>Exposes the underlying HTTP executor for diagnostics (CDN wire counters).</summary>
    public ResilientHttpExecutor Executor => _executor;

    [ActivatorUtilitiesConstructor]
    public GlobalLeaderboardScraper(
        HttpClient http,
        ScrapeProgressTracker progress,
        ILogger<GlobalLeaderboardScraper> log,
        FestivalService? festivalService = null,
        EpicTrafficCoordinator? trafficCoordinator = null,
        IProxyHealthReporter? proxyHealth = null,
        IPathDataStore? pathDataStore = null)
        : this(
            http,
            progress,
            log,
            ResilientHttpExecutor.DefaultMaxRetries,
            festivalService,
            trafficCoordinator,
            proxyHealth,
            pathDataStore)
    {
    }

    public GlobalLeaderboardScraper(
        HttpClient http,
        ScrapeProgressTracker progress,
        ILogger<GlobalLeaderboardScraper> log,
        int maxLookupRetries,
        FestivalService? festivalService)
        : this(
            http,
            progress,
            log,
            maxLookupRetries,
            festivalService,
            trafficCoordinator: null,
            proxyHealth: null,
            pathDataStore: null)
    {
    }

    public GlobalLeaderboardScraper(
        HttpClient http,
        ScrapeProgressTracker progress,
        ILogger<GlobalLeaderboardScraper> log,
        int maxLookupRetries = ResilientHttpExecutor.DefaultMaxRetries,
        FestivalService? festivalService = null,
        EpicTrafficCoordinator? trafficCoordinator = null,
        IProxyHealthReporter? proxyHealth = null,
        IPathDataStore? pathDataStore = null)
    {
        _http = http;
        _progress = progress;
        _log = log;
        _trafficCoordinator = trafficCoordinator;
        _maxLookupRetries = maxLookupRetries;
        _festivalService = festivalService;
        _pathDataStore = pathDataStore;
        _executor = new ResilientHttpExecutor(http, log, trafficCoordinator, proxyHealth);
    }

    internal async Task AcquireEpicSlotAsync(AdaptiveConcurrencyLimiter limiter, CancellationToken ct)
    {
        if (_trafficCoordinator is not null)
            await _trafficCoordinator.WaitForTurnAsync(ct);

        await limiter.WaitAsync(ct);
    }

    private bool SupportsSongInstrument(string songId, string instrument)
    {
        if (_festivalService is null)
            return true;

        foreach (var candidate in _festivalService.Songs)
        {
            if (!string.Equals(candidate.track?.su, songId, StringComparison.OrdinalIgnoreCase))
                continue;

            if (TrackSupportsInstrument(candidate.track, instrument))
                return true;

            return PathStateSupportsInstrument(
                candidate,
                GetPathGenerationState(songId),
                instrument);
        }

        return true;
    }

    private PathGenerationState? GetPathGenerationState(string songId)
    {
        if (_pathDataStore is null)
            return null;

        var states = _pathGenerationStates;
        if (states is null)
        {
            lock (_pathGenerationStatesLock)
            {
                states = _pathGenerationStates;
                if (states is null)
                {
                    states =
                        _pathDataStore.GetPathGenerationStates();
                    _pathGenerationStates = states;
                }
            }
        }

        return states.TryGetValue(songId, out var state)
            ? state
            : null;
    }

    internal static bool PathStateSupportsInstrument(
        Song song,
        PathGenerationState? state,
        string instrument)
    {
        if (state is null
            || state.PathGenerationPending
            || state.Revision <= 0
            || state.GeneratedAtUtc is null
            || string.IsNullOrWhiteSpace(state.ArtifactGenerationId)
            || !string.Equals(
                state.SongId,
                song.track?.su,
                StringComparison.OrdinalIgnoreCase)
            || song.lastModified == DateTime.MinValue
            || !ProviderTimestampIdentity.Equivalent(
                state.CatalogLastModified,
                NormalizeCatalogLastModified(
                    song.lastModified))
            || !PathGenerationInstruments.Definitions.Any(
                definition => string.Equals(
                    definition.Instrument,
                    instrument,
                    StringComparison.Ordinal)))
        {
            return false;
        }

        return state.ExpectedInstruments.Contains(
                   instrument,
                   StringComparer.Ordinal)
               && state.MaxScores.GetByInstrument(instrument)
                   is > 0;
    }

    private static string NormalizeCatalogLastModified(
        DateTime lastModified)
    {
        var utc = lastModified.Kind switch
        {
            DateTimeKind.Utc => lastModified,
            DateTimeKind.Local => lastModified.ToUniversalTime(),
            _ => DateTime.SpecifyKind(
                lastModified,
                DateTimeKind.Utc),
        };
        return utc.ToString("O");
    }

    internal static bool TrackSupportsInstrument(
        Track? track,
        string instrument)
    {
        var intensity = track?.@in;
        if (intensity is null)
            return false;

        return instrument switch
        {
            "Solo_Guitar" =>
                ProviderChartIsSupportedOrUnknown(
                    intensity,
                    "gr",
                    intensity.gr),
            "Solo_Bass" =>
                ProviderChartIsSupportedOrUnknown(
                    intensity,
                    "ba",
                    intensity.ba),
            "Solo_Drums" =>
                ProviderChartIsSupportedOrUnknown(
                    intensity,
                    "ds",
                    intensity.ds),
            "Solo_Vocals" =>
                ProviderChartIsSupportedOrUnknown(
                    intensity,
                    "vl",
                    intensity.vl),
            "Solo_PeripheralGuitar" =>
                ProviderChartIsSupportedOrUnknown(
                    intensity,
                    "pg",
                    intensity.pg),
            "Solo_PeripheralBass" =>
                ProviderChartIsSupportedOrUnknown(
                    intensity,
                    "pb",
                    intensity.pb),
            "Solo_PeripheralDrums" or "Solo_PeripheralCymbals" =>
                ProviderChartIsSupportedOrUnknown(
                    intensity,
                    "pd",
                    intensity.pd),
            "Solo_PeripheralVocals" =>
                ProviderChartIsSupportedOrUnknown(
                    intensity,
                    "bd",
                    intensity.bd),
            _ => true,
        };
    }

    private static bool ProviderChartIsSupportedOrUnknown(
        In intensity,
        string propertyName,
        int difficulty)
    {
        // Epic can omit an instrument difficulty even when its leaderboard exists.
        // Only an explicit non-charted sentinel is authoritative enough to skip.
        return !intensity.HasProviderProperty(propertyName)
               || Track.HasChartedDifficulty(difficulty);
    }

    /// <summary>
    /// Reset CDN cooldown state on the underlying executor. Call at the start of
    /// each scrape pass to prevent stale state from a previous CDN block.
    /// </summary>
    public void ResetCdnState() => _executor.ResetCdnState();

    public void RefreshSongInstrumentSupport()
        => RefreshSongInstrumentSupport(
            useLiveState: false);

    public void RefreshLiveSongInstrumentSupport()
        => RefreshSongInstrumentSupport(
            useLiveState: true);

    private void RefreshSongInstrumentSupport(bool useLiveState)
    {
        if (_pathDataStore is null)
            return;

        lock (_pathGenerationStatesLock)
        {
            _pathGenerationStates = useLiveState
                ? _pathDataStore.GetLivePathGenerationStates()
                : _pathDataStore.GetPathGenerationStates();
        }
    }

    public void InvalidateSongInstrumentSupport()
    {
        lock (_pathGenerationStatesLock)
        {
            _pathGenerationStates = null;
        }
    }

    // ─── Targeted account lookup ─────────────────────

    /// <summary>
    /// Fetch a specific player's leaderboard entry for one song + instrument
    /// using the V2 POST API with <c>teams</c> body. Returns the player's entry
    /// or null if the player has no score. Throws on API errors.
    /// </summary>
    public async Task<LeaderboardEntry?> LookupAccountAsync(
        string songId,
        string instrument,
        string targetAccountId,
        string accessToken,
        string callerAccountId,
        AdaptiveConcurrencyLimiter? limiter = null,
        CancellationToken ct = default)
    {
        if (!SupportsSongInstrument(songId, instrument)) return null;

        return await LookupAccountInWindowAsync(
            songId, instrument, "alltime", targetAccountId,
            accessToken, callerAccountId, limiter, ct);
    }

    /// <summary>
    /// Fetch a player's entry plus up to ±<paramref name="neighborRadius"/> rank neighbors
    /// on a single song/instrument. Uses V2 POST (1 call) to get the target's rank,
    /// then V1 GET with <c>rank=</c> (1 call) to fetch the page containing that rank.
    /// Returns the target entry (Source=backfill) and neighbor entries (Source=neighbor).
    /// </summary>
    /// <returns>
    /// A tuple of (target entry or null, list of neighbor entries). If the target has
    /// no score on this song/instrument, returns (null, empty list).
    /// </returns>
    public async Task<(LeaderboardEntry? Target, List<LeaderboardEntry> Neighbors)> LookupAccountWithNeighborsAsync(
        string songId,
        string instrument,
        string targetAccountId,
        string accessToken,
        string callerAccountId,
        int neighborRadius = 50,
        AdaptiveConcurrencyLimiter? limiter = null,
        CancellationToken ct = default)
    {
        // Step 1: V2 lookup to get the target's rank + score
        var target = await LookupAccountAsync(songId, instrument, targetAccountId, accessToken, callerAccountId, limiter, ct);
        if (target is null || target.Rank <= 0)
            return (target, []);

        target.Source = "backfill";
        target.ApiRank = target.Rank;

        // Step 2: V1 GET to fetch the page containing the target's rank
        List<LeaderboardEntry> neighbors;
        try
        {
            neighbors = await FetchNeighborhoodPageAsync(
                songId, instrument, target.Rank, targetAccountId, accessToken, callerAccountId,
                neighborRadius, limiter, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug(ex, "Neighborhood V1 fetch failed for {Account}/{Song}/{Instrument} rank {Rank}. Returning target only.",
                targetAccountId, songId, instrument, target.Rank);
            return (target, []);
        }

        return (target, neighbors);
    }

    /// <summary>
    /// Fetch a single V1 leaderboard page containing the given rank and extract
    /// up to ±<paramref name="neighborRadius"/> entries around that rank.
    /// Sets Source=neighbor and ApiRank on each returned entry.
    /// </summary>
    internal async Task<List<LeaderboardEntry>> FetchNeighborhoodPageAsync(
        string songId,
        string instrument,
        int targetRank,
        string targetAccountId,
        string accessToken,
        string callerAccountId,
        int neighborRadius,
        AdaptiveConcurrencyLimiter? limiter,
        CancellationToken ct)
    {
        var url = $"{EventsBase}/api/v1/leaderboards/FNFestival/alltime_{songId}_{instrument}" +
                  $"/alltime/{callerAccountId}?page=0&rank={targetRank}&appId=Fortnite&showLiveSessions=false";

        var label = $"{songId}/{instrument}/neighborhood(rank={targetRank})";

        HttpRequestMessage CreateRequest()
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyFortniteHeaders(req, accessToken);
            return req;
        }

        using var res = await _executor.SendAsync(CreateRequest, limiter, label, _maxLookupRetries, ct);

        if (!res.IsSuccessStatusCode)
        {
            _log.LogDebug("Neighborhood fetch returned {Status} for {Label}", res.StatusCode, label);
            return [];
        }

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        var parsed = await ParsePageAsync(stream, ct);
        if (parsed is null || parsed.Entries.Count == 0)
            return [];

        // Find the target's index on the page to determine the ± window
        int targetIdx = -1;
        for (int i = 0; i < parsed.Entries.Count; i++)
        {
            if (parsed.Entries[i].AccountId.Equals(targetAccountId, StringComparison.OrdinalIgnoreCase))
            {
                targetIdx = i;
                break;
            }
        }

        // If target not found on page (shouldn't happen), use rank-based position
        if (targetIdx < 0)
        {
            // Estimate index from rank offset within the page
            int pageFirstRank = parsed.Entries[0].Rank;
            targetIdx = Math.Clamp(targetRank - pageFirstRank, 0, parsed.Entries.Count - 1);
        }

        // Collect up to neighborRadius above and below
        int startIdx = Math.Max(0, targetIdx - neighborRadius);
        int endIdx = Math.Min(parsed.Entries.Count - 1, targetIdx + neighborRadius);

        var neighbors = new List<LeaderboardEntry>();
        long totalEntries = (long)parsed.TotalPages * 100;

        for (int i = startIdx; i <= endIdx; i++)
        {
            var entry = parsed.Entries[i];
            // Skip the target account itself — it's returned separately
            if (entry.AccountId.Equals(targetAccountId, StringComparison.OrdinalIgnoreCase))
                continue;

            entry.Source = "neighbor";
            entry.ApiRank = entry.Rank;
            // V1 returns percentile = -1 beyond capped range; compute from rank/totalEntries
            if (entry.Percentile < 0 && entry.Rank > 0 && totalEntries > 0)
                entry.Percentile = (double)entry.Rank / totalEntries;

            neighbors.Add(entry);
        }

        _log.LogDebug(
            "Neighborhood for {Account}/{Song}/{Instrument}: rank {Rank}, page had {PageEntries} entries, " +
            "captured {NeighborCount} neighbors (idx {Start}-{End} around target idx {TargetIdx})",
            targetAccountId, songId, instrument, targetRank, parsed.Entries.Count,
            neighbors.Count, startIdx, endIdx, targetIdx);

        return neighbors;
    }

    /// <summary>
    /// Fetch alltime entries for multiple accounts on one song/instrument in a single
    /// batched V2 POST. The <c>teams</c> body includes the caller plus all targets.
    /// Pages through the response (25 entries per page) until all targets are collected
    /// or no more results. Filters out the caller's own entry from results.
    /// </summary>
    public async Task<List<LeaderboardEntry>> LookupMultipleAccountsAsync(
        string songId,
        string instrument,
        IReadOnlyList<string> targetAccountIds,
        string accessToken,
        string callerAccountId,
        AdaptiveConcurrencyLimiter? limiter = null,
        CancellationToken ct = default,
        bool throwOnFailure = false)
    {
        if (targetAccountIds.Count == 0) return [];
        if (!SupportsSongInstrument(songId, instrument)) return [];

        var eventId = $"alltime_{songId}_{instrument}";
        var baseUrl = $"{EventsBase}/api/v2/games/FNFestival/leaderboards/{eventId}/alltime/scores" +
                      $"?accountId={callerAccountId}&findTeams=false";

        // Build teams body: [["callerAccountId"], ["target1"], ["target2"], ...]
        var sb = new System.Text.StringBuilder();
        sb.Append("{\"teams\":[[\"").Append(callerAccountId).Append("\"]");
        foreach (var targetId in targetAccountIds)
            sb.Append(",[\"").Append(targetId).Append("\"]");
        sb.Append("]}");
        var teamsJson = sb.ToString();
        var label = $"{songId}/{instrument}/batch({targetAccountIds.Count})";

        // Collect target IDs for fast lookup
        var targetSet = new HashSet<string>(targetAccountIds, StringComparer.OrdinalIgnoreCase);
        var results = new List<LeaderboardEntry>();

        // Page through response (25 entries per page)
        const int pageSize = 25;
        for (int fromIndex = 0; ; fromIndex += pageSize)
        {
            ct.ThrowIfCancellationRequested();

            // First page uses the rate token consumed on DOP slot acquisition.
            // Subsequent pages must acquire their own token to stay within RPS.
            if (fromIndex > 0)
                await (limiter?.AcquireRateTokenAsync(ct) ?? Task.CompletedTask);

            var url = $"{baseUrl}&fromIndex={fromIndex}";

            HttpRequestMessage CreateRequest()
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                ApplyFortniteHeaders(req, accessToken);
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                req.Content = new StringContent(teamsJson, System.Text.Encoding.UTF8, "application/json");
                return req;
            }

            HttpResponseMessage res;
            try
            {
                // Pages 2+ pass limiter:null so AIMD doesn't count each page as
                // a separate success/failure (rate token already acquired above).
                var pageLimiter = fromIndex == 0 ? limiter : null;
                res = await _executor.SendAsync(CreateRequest, pageLimiter, label, _maxLookupRetries, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not CdnBlockedException)
            {
                _log.LogWarning(ex, "Batch lookup failed for {Label} at fromIndex={FromIndex}.",
                    label, fromIndex);
                if (throwOnFailure)
                    throw;
                break;
            }

            if (!res.IsSuccessStatusCode)
            {
                var body = await res.Content.ReadAsStringAsync(ct);
                var statusCode = res.StatusCode;
                res.Dispose();
                if (body.Contains("no_score_found", StringComparison.Ordinal))
                    break; // No more results
                if (IsMissingBatchLeaderboard(statusCode, fromIndex, body))
                    break;

                _log.LogWarning("Batch lookup returned {Status} for {Label}: {Body}",
                    statusCode, label, body);
                if (throwOnFailure)
                {
                    throw new HttpRequestException(
                        $"Batch leaderboard lookup failed: {label} returned {(int)statusCode}",
                        null,
                        statusCode);
                }
                break;
            }

            List<LeaderboardEntry>? pageEntries;
            await using (var stream = await res.Content.ReadAsStreamAsync(ct))
            {
                pageEntries = await ParseV2ResponseAsync(stream, ct);
            }
            res.Dispose();

            if (pageEntries is null)
            {
                if (throwOnFailure)
                    throw new InvalidDataException($"Batch leaderboard lookup returned an invalid payload for {label}.");
                break;
            }

            if (pageEntries.Count == 0)
                break; // No more results

            // Filter to only requested targets (exclude caller's own entry)
            foreach (var entry in pageEntries)
            {
                if (targetSet.Contains(entry.AccountId))
                    results.Add(entry);
            }

            // If we got fewer than a full page, there are no more results
            if (pageEntries.Count < pageSize)
                break;

            // If we've found all targets, no need to page further
            if (results.Count >= targetAccountIds.Count)
                break;
        }

        return results;
    }

    /// <summary>
    /// Fetch all sessions for multiple accounts on one song/instrument in a seasonal window.
    /// Returns a flat list of <see cref="SessionHistoryEntry"/> across all accounts.
    /// Pages through the V2 response (25 entries per page).
    /// </summary>
    public async Task<List<SessionHistoryEntry>> LookupMultipleAccountSessionsAsync(
        string songId,
        string instrument,
        string seasonPrefix,
        IReadOnlyList<string> targetAccountIds,
        string accessToken,
        string callerAccountId,
        AdaptiveConcurrencyLimiter? limiter = null,
        CancellationToken ct = default,
        bool throwOnFailure = false)
    {
        if (targetAccountIds.Count == 0) return [];
        if (!SupportsSongInstrument(songId, instrument)) return [];

        var eventId = $"{seasonPrefix}_{songId}";
        var windowId = $"{songId}_{instrument}";
        var baseUrl = $"{EventsBase}/api/v2/games/FNFestival/leaderboards/{eventId}/{windowId}/scores" +
                      $"?accountId={callerAccountId}";

        var sb = new System.Text.StringBuilder();
        sb.Append("{\"teams\":[[\"").Append(callerAccountId).Append("\"]");
        foreach (var targetId in targetAccountIds)
            sb.Append(",[\"").Append(targetId).Append("\"]");
        sb.Append("]}");
        var teamsJson = sb.ToString();
        var label = $"{songId}/{instrument}/{seasonPrefix}/sessions({targetAccountIds.Count})";

        var targetSet = new HashSet<string>(targetAccountIds, StringComparer.OrdinalIgnoreCase);
        var allSessions = new List<SessionHistoryEntry>();

        const int pageSize = 25;
        for (int fromIndex = 0; ; fromIndex += pageSize)
        {
            ct.ThrowIfCancellationRequested();

            // First page uses the rate token consumed on DOP slot acquisition.
            // Subsequent pages must acquire their own token to stay within RPS.
            if (fromIndex > 0)
                await (limiter?.AcquireRateTokenAsync(ct) ?? Task.CompletedTask);

            var url = $"{baseUrl}&fromIndex={fromIndex}";

            HttpRequestMessage CreateRequest()
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                ApplyFortniteHeaders(req, accessToken);
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                req.Content = new StringContent(teamsJson, System.Text.Encoding.UTF8, "application/json");
                return req;
            }

            HttpResponseMessage res;
            try
            {
                // Pages 2+ pass limiter:null so AIMD doesn't count each page as
                // a separate success/failure (rate token already acquired above).
                var pageLimiter = fromIndex == 0 ? limiter : null;
                res = await _executor.SendAsync(CreateRequest, pageLimiter, label, _maxLookupRetries, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not CdnBlockedException)
            {
                _log.LogWarning(ex, "Batch session lookup failed for {Label} at fromIndex={FromIndex}.",
                    label, fromIndex);
                if (throwOnFailure)
                    throw;
                break;
            }

            if (!res.IsSuccessStatusCode)
            {
                var body = await res.Content.ReadAsStringAsync(ct);
                var statusCode = res.StatusCode;
                res.Dispose();
                if (body.Contains("no_score_found", StringComparison.Ordinal))
                    break;
                if (IsMissingBatchLeaderboard(statusCode, fromIndex, body))
                    break;
                _log.LogWarning("Batch session lookup returned {Status} for {Label}: {Body}",
                    statusCode, label, body);

                // Other first-page BadRequest responses remain failures. Known
                // invalid/uninstantiated leaderboards are handled above as a
                // terminal empty scope, including under strict completion.
                if ((int)statusCode == 400 && fromIndex == 0)
                    throw new HttpRequestException(
                        $"Seasonal leaderboard not found: {label} returned {(int)statusCode}",
                        null, statusCode);

                if (throwOnFailure)
                {
                    throw new HttpRequestException(
                        $"Batch session lookup failed: {label} returned {(int)statusCode}",
                        null,
                        statusCode);
                }

                break;
            }

            int entriesOnPage = 0;
            await using (var stream = await res.Content.ReadAsStreamAsync(ct))
            {
                // Parse all entries on this page, extracting sessions for target accounts
                using var doc = await System.Text.Json.JsonDocument.ParseAsync(stream, cancellationToken: ct);
                var root = doc.RootElement;
                if (root.ValueKind != System.Text.Json.JsonValueKind.Array)
                {
                    res.Dispose();
                    if (throwOnFailure)
                        throw new InvalidDataException($"Batch session lookup returned an invalid payload for {label}.");
                    break;
                }

                foreach (var e in root.EnumerateArray())
                {
                    entriesOnPage++;
                    string accountId = "";
                    if (e.TryGetProperty("teamId", out var tid) && tid.ValueKind == System.Text.Json.JsonValueKind.String)
                        accountId = tid.GetString()!;

                    if (!targetSet.Contains(accountId))
                        continue;

                    int rank = e.TryGetProperty("rank", out var rk) && rk.ValueKind == System.Text.Json.JsonValueKind.Number
                        ? rk.GetInt32() : 0;
                    double percentile = e.TryGetProperty("percentile", out var pct) && pct.ValueKind == System.Text.Json.JsonValueKind.Number
                        ? pct.GetDouble() : 0;

                    var sessions = ParseAllSessionsFromEntry(e, accountId, rank, percentile);
                    allSessions.AddRange(sessions);
                }
            }
            res.Dispose();

            if (entriesOnPage < pageSize)
                break;
        }

        return allSessions;
    }

    private static bool IsMissingBatchLeaderboard(
        HttpStatusCode statusCode,
        int fromIndex,
        string body) =>
        fromIndex == 0 &&
        (
            statusCode == HttpStatusCode.NotFound &&
            body.Contains(
                "com.epicgames.events.event_not_found",
                StringComparison.Ordinal)
            ||
            statusCode == HttpStatusCode.BadRequest &&
            body.Contains(
                "com.epicgames.events.invalid_leaderboard",
                StringComparison.Ordinal)
        );

    /// <summary>
    /// Fetch one exact band team's V2 row. <paramref name="windowId"/> is either
    /// <c>alltime</c> or a season prefix such as <c>season014</c>.
    /// </summary>
    public async Task<BandLeaderboardEntry?> LookupBandAsync(
        string songId,
        string bandType,
        IReadOnlyList<string> teamAccountIds,
        string windowId,
        string accessToken,
        string callerAccountId,
        AdaptiveConcurrencyLimiter? limiter = null,
        CancellationToken ct = default)
    {
        if (teamAccountIds.Count < 2) return null;
        if (!SupportsSongInstrument(songId, bandType)) return null;

        using var res = await SendV2BandLookupWithRetryAsync(
            songId, bandType, teamAccountIds, windowId,
            accessToken, callerAccountId, limiter, ct);

        if (res is null) return null;

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        var entries = await ParseV2BandResponseAsync(stream, ct);
        if (entries.Count == 0) return null;

        var teamKey = string.Join(':', teamAccountIds.OrderBy(static id => id, StringComparer.OrdinalIgnoreCase));
        var entry = entries.FirstOrDefault(e => e.TeamKey.Equals(teamKey, StringComparison.OrdinalIgnoreCase));
        if (entry is not null)
            entry.Source = "findteams";
        return entry;
    }

    /// <summary>
    /// Discover band teams containing one target account. The request body intentionally
    /// contains only the target account; the caller account is URL/auth context only.
    /// </summary>
    public async Task<List<BandLeaderboardEntry>> FindBandsForAccountAsync(
        string songId,
        string bandType,
        string targetAccountId,
        string windowId,
        string accessToken,
        string callerAccountId,
        AdaptiveConcurrencyLimiter? limiter = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetAccountId)) return [];
        if (!SupportsSongInstrument(songId, bandType)) return [];

        using var res = await SendV2BandFindTeamsWithRetryAsync(
            songId, bandType, targetAccountId, windowId,
            accessToken, callerAccountId, limiter, ct);

        if (res is null) return [];

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        var entries = await ParseV2BandResponseAsync(stream, ct);
        foreach (var entry in entries)
            entry.Source = "findteams";

        return entries
            .Where(entry => entry.TeamMembers.Contains(targetAccountId, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Fetch a specific player's leaderboard entry for one song + instrument
    /// in a specific seasonal window. Returns null if the player has no entry
    /// in that season.
    /// </summary>
    public async Task<LeaderboardEntry?> LookupSeasonalAsync(
        string songId,
        string instrument,
        string windowId,
        string targetAccountId,
        string accessToken,
        string callerAccountId,
        AdaptiveConcurrencyLimiter? limiter = null,
        CancellationToken ct = default)
    {
        if (!SupportsSongInstrument(songId, instrument)) return null;

        return await LookupAccountInWindowAsync(
            songId, instrument, windowId, targetAccountId,
            accessToken, callerAccountId, limiter, ct);
    }

    /// <summary>
    /// Fetch ALL sessions from a player's <c>sessionHistory</c> for one song + instrument
    /// in a specific seasonal window. Returns every individual run/play, not just the best.
    /// Returns null if the player has no entry in that season.
    /// </summary>
    public async Task<List<SessionHistoryEntry>?> LookupSeasonalSessionsAsync(
        string songId,
        string instrument,
        string windowId,
        string targetAccountId,
        string accessToken,
        string callerAccountId,
        AdaptiveConcurrencyLimiter? limiter = null,
        CancellationToken ct = default)
    {
        if (!SupportsSongInstrument(songId, instrument)) return [];

        return await LookupAllSessionsInWindowAsync(
            songId, instrument, windowId, targetAccountId,
            accessToken, callerAccountId, limiter, ct);
    }

    /// <summary>
    /// Internal helper: fetch a player's entry in a specific window (alltime or seasonal)
    /// using the V2 POST API with <c>teams</c> body to jump directly to the player's entry.
    /// Uses <see cref="ResilientHttpExecutor"/> for automatic retry on transient failures.
    /// Returns null only when the player genuinely has no entry.
    /// </summary>
    private async Task<LeaderboardEntry?> LookupAccountInWindowAsync(
        string songId,
        string instrument,
        string windowId,
        string targetAccountId,
        string accessToken,
        string callerAccountId,
        AdaptiveConcurrencyLimiter? limiter,
        CancellationToken ct)
    {
        using var res = await SendV2LookupWithRetryAsync(
            songId, instrument, windowId, targetAccountId,
            accessToken, callerAccountId, limiter, ct);

        if (res is null) return null; // no_score_found

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        var entries = await ParseV2ResponseAsync(stream, ct);
        if (entries is null || entries.Count == 0) return null;

        // Find the specific account in the returned entries
        return entries.FirstOrDefault(e =>
            e.AccountId.Equals(targetAccountId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Internal helper: fetch ALL sessions from a player's <c>sessionHistory</c>
    /// in a specific window. Same HTTP call as <see cref="LookupAccountInWindowAsync"/>
    /// but returns every session, not just the best.
    /// Uses <see cref="ResilientHttpExecutor"/> for automatic retry on transient failures.
    /// </summary>
    private async Task<List<SessionHistoryEntry>?> LookupAllSessionsInWindowAsync(
        string songId,
        string instrument,
        string windowId,
        string targetAccountId,
        string accessToken,
        string callerAccountId,
        AdaptiveConcurrencyLimiter? limiter,
        CancellationToken ct)
    {
        using var res = await SendV2LookupWithRetryAsync(
            songId, instrument, windowId, targetAccountId,
            accessToken, callerAccountId, limiter, ct);

        if (res is null) return null; // no_score_found

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        return await ParseV2AllSessionsResponseAsync(stream, targetAccountId, ct);
    }

    /// <summary>
    /// Shared V2 lookup: builds URL, sends POST with retry, handles no_score_found.
    /// Returns the <see cref="HttpResponseMessage"/> on success, null on no_score_found,
    /// or throws on non-retryable errors after retries are exhausted.
    /// </summary>
    private async Task<HttpResponseMessage?> SendV2LookupWithRetryAsync(
        string songId,
        string instrument,
        string windowId,
        string targetAccountId,
        string accessToken,
        string callerAccountId,
        AdaptiveConcurrencyLimiter? limiter,
        CancellationToken ct)
    {
        // V2 URL format: /api/v2/games/{gameId}/leaderboards/{eventId}/{windowId}/scores
        var eventId = windowId == "alltime"
            ? $"alltime_{songId}_{instrument}"        // alltime event format
            : $"{windowId}_{songId}";                  // seasonal: "season_N_{su}"
        var v2WindowId = windowId == "alltime"
            ? "alltime"                                // alltime window is just "alltime"
            : $"{songId}_{instrument}";                // seasonal: "{su}_{type}"

        var url = $"{EventsBase}/api/v2/games/FNFestival/leaderboards/{eventId}/{v2WindowId}/scores" +
                  $"?accountId={callerAccountId}&fromIndex=0&findTeams=false";

        var teamsJson = $"{{\"teams\":[[\"{callerAccountId}\"],[\"{targetAccountId}\"]]}}";
        var label = $"{songId}/{instrument}/{windowId}";

        HttpRequestMessage CreateRequest()
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            ApplyFortniteHeaders(req, accessToken);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Content = new StringContent(teamsJson, System.Text.Encoding.UTF8, "application/json");
            return req;
        }

        var res = await _executor.SendAsync(CreateRequest, limiter, label, _maxLookupRetries, ct);

        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);

            // "no_score_found" means the leaderboard exists but the player has
            // no entry — that's a valid "not found" result, not an error.
            if (body.Contains("no_score_found", StringComparison.Ordinal))
            {
                _log.LogDebug("No score for {Account} on {Song}/{Instrument} (no_score_found).",
                    targetAccountId, songId, instrument);
                res.Dispose();
                return null;
            }

            _log.LogWarning("Account lookup failed for {Account} on {Song}/{Instrument}: {Status} {Body}",
                targetAccountId, songId, instrument, res.StatusCode, body);
            res.Dispose();
            throw new HttpRequestException(
                $"Account lookup returned {res.StatusCode} for {songId}/{instrument}",
                null, res.StatusCode);
        }

        return res;
    }

    private async Task<HttpResponseMessage?> SendV2BandLookupWithRetryAsync(
        string songId,
        string bandType,
        IReadOnlyList<string> teamAccountIds,
        string windowId,
        string accessToken,
        string callerAccountId,
        AdaptiveConcurrencyLimiter? limiter,
        CancellationToken ct)
    {
        var eventId = windowId == "alltime"
            ? $"alltime_{songId}_{bandType}"
            : $"{windowId}_{songId}";
        var v2WindowId = windowId == "alltime"
            ? "alltime"
            : $"{songId}_{bandType}";

        var url = $"{EventsBase}/api/v2/games/FNFestival/leaderboards/{eventId}/{v2WindowId}/scores" +
                  $"?accountId={callerAccountId}&fromIndex=0&findTeams=false";
        var teamsJson = JsonSerializer.Serialize(new { teams = new[] { teamAccountIds.ToArray() } });
        var label = $"{songId}/{bandType}/{windowId}/band";

        HttpRequestMessage CreateRequest()
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            ApplyFortniteHeaders(req, accessToken);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Content = new StringContent(teamsJson, System.Text.Encoding.UTF8, "application/json");
            return req;
        }

        var res = await _executor.SendAsync(CreateRequest, limiter, label, _maxLookupRetries, ct);

        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            if (body.Contains("no_score_found", StringComparison.Ordinal))
            {
                _log.LogDebug("No band score for {TeamKey} on {Song}/{BandType}/{Window}.",
                    string.Join(':', teamAccountIds), songId, bandType, windowId);
                res.Dispose();
                return null;
            }
            if (EpicLeaderboardUnavailableException.IsExactInvalidLeaderboard(body))
            {
                res.Dispose();
                throw new EpicLeaderboardUnavailableException();
            }

            _log.LogWarning("Band lookup failed for {TeamKey} on {Song}/{BandType}/{Window}: {Status} {Body}",
                string.Join(':', teamAccountIds), songId, bandType, windowId, res.StatusCode, body);
            res.Dispose();
            throw new HttpRequestException(
                $"Band lookup returned {res.StatusCode} for {songId}/{bandType}/{windowId}",
                null, res.StatusCode);
        }

        return res;
    }

    private async Task<HttpResponseMessage?> SendV2BandFindTeamsWithRetryAsync(
        string songId,
        string bandType,
        string targetAccountId,
        string windowId,
        string accessToken,
        string callerAccountId,
        AdaptiveConcurrencyLimiter? limiter,
        CancellationToken ct)
    {
        var eventId = windowId == "alltime"
            ? $"alltime_{songId}_{bandType}"
            : $"{windowId}_{songId}";
        var v2WindowId = windowId == "alltime"
            ? "alltime"
            : $"{songId}_{bandType}";

        var url = $"{EventsBase}/api/v2/games/FNFestival/leaderboards/{eventId}/{v2WindowId}/scores" +
                  $"?accountId={callerAccountId}&fromIndex=0&findTeams=true";
        var teamsJson = JsonSerializer.Serialize(new { teams = new[] { new[] { targetAccountId } } });
        var label = $"{songId}/{bandType}/{windowId}/findteams";

        HttpRequestMessage CreateRequest()
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            ApplyFortniteHeaders(req, accessToken);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Content = new StringContent(teamsJson, System.Text.Encoding.UTF8, "application/json");
            return req;
        }

        var res = await _executor.SendAsync(CreateRequest, limiter, label, _maxLookupRetries, ct);

        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            if (body.Contains("no_score_found", StringComparison.Ordinal))
            {
                _log.LogDebug("No discovered band score for {Account} on {Song}/{BandType}/{Window}.",
                    targetAccountId, songId, bandType, windowId);
                res.Dispose();
                return null;
            }
            if (EpicLeaderboardUnavailableException.IsExactInvalidLeaderboard(body))
            {
                res.Dispose();
                throw new EpicLeaderboardUnavailableException();
            }

            _log.LogWarning("Band findTeams lookup failed for {Account} on {Song}/{BandType}/{Window}: {Status} {Body}",
                targetAccountId, songId, bandType, windowId, res.StatusCode, body);
            res.Dispose();
            throw new HttpRequestException(
                $"Band findTeams lookup returned {res.StatusCode} for {songId}/{bandType}/{windowId}",
                null, res.StatusCode);
        }

        return res;
    }

    /// <summary>
    /// Parse a V2 response and extract ALL individual sessions from the target account's
    /// <c>sessionHistory</c> array. Each session becomes a separate <see cref="SessionHistoryEntry"/>.
    /// </summary>
    internal static async Task<List<SessionHistoryEntry>?> ParseV2AllSessionsResponseAsync(
        Stream stream, string targetAccountId, CancellationToken ct)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var e in root.EnumerateArray())
            {
                // Find the target account
                string accountId = "";
                if (e.TryGetProperty("teamId", out var tid) && tid.ValueKind == JsonValueKind.String)
                    accountId = tid.GetString()!;
                else if (e.TryGetProperty("team_id", out var tid2) && tid2.ValueKind == JsonValueKind.String)
                    accountId = tid2.GetString()!;

                if (!accountId.Equals(targetAccountId, StringComparison.OrdinalIgnoreCase))
                    continue;

                int rank = 0;
                double percentile = 0;
                if (e.TryGetProperty("rank", out var rk) && rk.ValueKind == JsonValueKind.Number)
                    rank = rk.GetInt32();
                if (e.TryGetProperty("percentile", out var pct) && pct.ValueKind == JsonValueKind.Number)
                    percentile = pct.GetDouble();

                return ParseAllSessionsFromEntry(e, accountId, rank, percentile);
            }

            return null; // target account not found
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Extract every session from a single entry's <c>sessionHistory</c> array.
    /// </summary>
    internal static List<SessionHistoryEntry> ParseAllSessionsFromEntry(
        JsonElement entry, string accountId, int rank, double percentile)
    {
        var sessions = new List<SessionHistoryEntry>();

        if (!entry.TryGetProperty("sessionHistory", out var sh) || sh.ValueKind != JsonValueKind.Array)
            return sessions;

        foreach (var session in sh.EnumerateArray())
        {
            if (!session.TryGetProperty("trackedStats", out var ts) || ts.ValueKind != JsonValueKind.Object)
                continue;

            int score = ts.TryGetProperty("SCORE", out var sc) && sc.ValueKind == JsonValueKind.Number
                ? sc.GetInt32() : 0;
            int accuracy = ts.TryGetProperty("ACCURACY", out var ac) && ac.ValueKind == JsonValueKind.Number
                ? ac.GetInt32() : 0;
            int fullCombo = ts.TryGetProperty("FULL_COMBO", out var fc) && fc.ValueKind == JsonValueKind.Number
                ? fc.GetInt32() : 0;
            int stars = ts.TryGetProperty("STARS_EARNED", out var se) && se.ValueKind == JsonValueKind.Number
                ? se.GetInt32() : 0;
            int season = ts.TryGetProperty("SEASON", out var sn) && sn.ValueKind == JsonValueKind.Number
                ? sn.GetInt32() : 0;
            int difficulty = ts.TryGetProperty("DIFFICULTY", out var df) && df.ValueKind == JsonValueKind.Number
                ? df.GetInt32() : 0;
            string? endTime = session.TryGetProperty("endTime", out var et) && et.ValueKind == JsonValueKind.String
                ? et.GetString() : null;

            sessions.Add(new SessionHistoryEntry
            {
                AccountId = accountId,
                Rank = rank,
                Percentile = percentile,
                Score = score,
                Accuracy = accuracy,
                IsFullCombo = fullCombo == 1,
                Stars = stars,
                Season = season,
                Difficulty = difficulty,
                EndTime = endTime,
            });
        }

        return sessions;
    }

    // ─── Single page fetch (with retry) ─────────────

    /// <summary>Max retries for transient HTTP failures (5xx, 409).</summary>
    private const int MaxRetries = 3;

    /// <summary>Max retries for non-edge HTTP 429 responses so transient rate-limit bursts do not drop pages.</summary>
    private const int MaxRateLimitRetries = 10;

    /// <summary>Consecutive 403 Forbidden responses before cancelling remaining pages.</summary>
    private const int ForbiddenThreshold = 3;

    /// <summary>Outcome of a single page fetch.</summary>
    public enum FetchStatus
    {
        Success,
        Forbidden,
        Unauthorized,
        ParseFailure,
        RetryExhausted,
        HttpFailure,
        OtherFailure,
    }

    internal static bool IsMissingLeaderboardEvent(int statusCode, int page, string body) =>
        statusCode == 404 &&
        page == 0 &&
        body.Contains(
            "com.epicgames.events.event_not_found",
            StringComparison.Ordinal);

    internal static bool IsExactMissingLeaderboardEvent(
        int statusCode,
        int page,
        string body)
    {
        if (!IsMissingLeaderboardEvent(
                statusCode,
                page,
                body))
        {
            return false;
        }

        try
        {
            using var document =
                JsonDocument.Parse(body);
            var root = document.RootElement;
            return root.ValueKind ==
                       JsonValueKind.Object &&
                   root.TryGetProperty(
                       "errorCode",
                       out var errorCode) &&
                   errorCode.ValueKind ==
                       JsonValueKind.String &&
                   string.Equals(
                       errorCode.GetString(),
                       "com.epicgames.events.event_not_found",
                       StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Fetch and parse a single leaderboard page with automatic retry on
    /// transient failures (429, 5xx, network errors, timeouts) and CDN blocks.
    /// Delegates all retry/CDN logic to <see cref="ResilientHttpExecutor"/>.
    /// Thread-safe (no shared mutable state).
    /// </summary>
    internal async Task<(ParsedPage? Page, int BodyLength, FetchStatus Status)> FetchPageAsync(
        string songId,
        string instrument,
        int page,
        string accessToken,
        string accountId,
        AdaptiveConcurrencyLimiter? limiter,
        CancellationToken ct,
        ScrapeAccessTokenProvider? accessTokenProvider = null,
        bool captureProjection = false)
    {
        var url = $"{EventsBase}/api/v1/leaderboards/FNFestival/alltime_{songId}_{instrument}" +
                  $"/alltime/{accountId}?page={page}&rank=0&appId=Fortnite&showLiveSessions=false";

        var label = $"{songId}/{instrument}/page({page})";

        var authRetryCount = 0;
        var outerSendCount = 0;
        string sentAccessToken = accessToken;

        HttpRequestMessage CreateRequest()
        {
            sentAccessToken = accessTokenProvider?.CurrentAccessToken ?? accessToken;
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyFortniteHeaders(req, sentAccessToken);
            return req;
        }

        // Outer loop: retries on transient 403 and 500 with escalating backoff.
        // Caps at 2 outer attempts (× 4 executor retries = 8 total HTTP attempts).
        // Some Epic pages are permanently broken (server-side data corruption);
        // a tight cap prevents one bad page from stalling the entire scrape.
        var exhaustedStatus = FetchStatus.RetryExhausted;
        for (int fetchAttempt = 0; fetchAttempt < 2; fetchAttempt++)
        {
            if (fetchAttempt > 0)
                await Task.Delay(TimeSpan.FromSeconds(5), ct);

            HttpResponseMessage res;
            try
            {
                if (outerSendCount++ > 0)
                {
                    await (limiter?.AcquireRateTokenAsync(ct) ??
                        Task.CompletedTask);
                }
                res = await _executor.SendAsync(
                    CreateRequest, limiter, label, MaxRetries, ct, maxRateLimitRetries: MaxRateLimitRetries);
            }
            catch (HttpRequestException ex)
            {
                _log.LogWarning("HTTP error for {Song}/{Instrument} page {Page}: {Error}",
                    songId, instrument, page, ex.Message);
                _progress.ReportRetry();
                return (null, 0, FetchStatus.RetryExhausted);
            }

            using (res)
            {
                if (res.IsSuccessStatusCode)
                {
                    await using var stream = await res.Content.ReadAsStreamAsync(ct);
                    var contentLength = (int)(res.Content.Headers.ContentLength ?? 0);
                    var parsed = await ParsePageAsync(
                        stream,
                        ct,
                        captureProjection);

                    if (parsed is not null)
                        return (parsed, contentLength > 0 ? contentLength : parsed.EstimatedBytes, FetchStatus.Success);

                    _log.LogWarning("Failed to parse {Song}/{Instrument} page {Page}: ContentLength={CL}, ContentType={CT}",
                        songId, instrument, page, contentLength, res.Content.Headers.ContentType);
                    if (string.Equals(
                            res.Content.Headers.ContentType?.MediaType,
                            "text/html",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        _executor.ReportMalformedSuccessResponse(res, label);
                    }
                    exhaustedStatus = FetchStatus.ParseFailure;
                    _progress.ReportRetry();
                    continue;
                }

                var statusCode = (int)res.StatusCode;

                if (statusCode == 401)
                {
                    if (accessTokenProvider is null)
                    {
                        _log.LogWarning("Leaderboard request failed for {Song}/{Instrument} page {Page}: 401 unauthorized and no refresh provider is available.",
                            songId, instrument, page);
                        return (null, 0, FetchStatus.Unauthorized);
                    }

                    if (authRetryCount > 0)
                    {
                        throw new ScrapeAuthenticationException(
                            $"Leaderboard request for {songId}/{instrument} page {page} still returned 401 after token refresh.");
                    }

                    authRetryCount++;
                    _progress.ReportRetry();

                    var refreshed = await accessTokenProvider.RefreshAfterUnauthorizedAsync(sentAccessToken, label, ct);
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(refreshed) || string.Equals(refreshed, sentAccessToken, StringComparison.Ordinal))
                    {
                        throw new ScrapeAuthenticationException(
                            $"Unable to refresh access token after 401 for {songId}/{instrument} page {page}.");
                    }

                    fetchAttempt--;
                    continue;
                }

                // 409 is an edge error retried like 500 (see ResilientHttpExecutor).
                if (statusCode is 403 or 409 or 500)
                {
                    exhaustedStatus = statusCode == 403
                        ? FetchStatus.Forbidden
                        : FetchStatus.RetryExhausted;
                    _progress.ReportRetry();
                    continue;
                }

                // Non-retryable / exhausted retries
                string errorBody = "";
                string responseBody = "";
                try
                {
                    responseBody =
                        await res.Content.ReadAsStringAsync(ct);
                    errorBody = responseBody.Length > 200
                        ? responseBody[..200]
                        : responseBody;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch { }

                if (IsMissingLeaderboardEvent(
                        statusCode,
                        page,
                        errorBody) &&
                    (!captureProjection ||
                     IsExactMissingLeaderboardEvent(
                         statusCode,
                         page,
                         responseBody)))
                {
                    _log.LogInformation(
                        "Leaderboard event is not available yet for {Song}/{Instrument}; treating page 0 as a legitimate empty scope.",
                        songId,
                        instrument);
                    return (
                        new ParsedPage
                        {
                            Page = 0,
                            TotalPages = 0,
                            Entries = [],
                            EstimatedBytes = 0,
                            ProviderEntryCount = 0,
                            ProviderReportedTotalEntries = 0,
                            IsSyntheticEventNotFound = true,
                        },
                        errorBody.Length,
                        FetchStatus.Success);
                }

                _log.LogWarning("Leaderboard request failed for {Song}/{Instrument} page {Page}: {StatusCode} {Body}",
                    songId, instrument, page, statusCode, errorBody);
                return (null, 0, FetchStatus.HttpFailure);
            }
        }

        // All outer retry attempts exhausted
        _log.LogWarning("Exhausted all retry attempts for {Song}/{Instrument} page {Page}.", songId, instrument, page);
        return (null, 0, exhaustedStatus);
    }

    // ─── Single instrument (parallel pages) ─────────

    /// <summary>
    /// Scrape all pages of a single leaderboard (one song + one instrument).
    /// Page 0 is fetched first to discover totalPages, then pages 1…N are
    /// fetched concurrently, throttled by <paramref name="limiter"/>.
    /// </summary>
    public async Task<GlobalLeaderboardResult> ScrapeLeaderboardAsync(
        string songId,
        string instrument,
        string accessToken,
        string accountId,
        AdaptiveConcurrencyLimiter? limiter = null,
        CancellationToken ct = default,
        string? label = null,
        int maxPages = 0,
        int? choptMaxScore = null,
        double overThresholdMultiplier = 1.05,
        int overThresholdExtraPages = 100,
        int validEntryTarget = 0,
        bool deferDeepScrape = false,
        double validCutoffMultiplier = 0.95,
        ScrapeAccessTokenProvider? accessTokenProvider = null)
    {
        var pageStatuses = new ConcurrentDictionary<int, FetchStatus>();

        if (!SupportsSongInstrument(songId, instrument))
        {
            _progress.ReportPage0(1);
            _progress.ReportLeaderboardComplete(instrument);
            return new GlobalLeaderboardResult
            {
                SongId = songId,
                Instrument = instrument,
                Entries = [],
                EntriesCount = 0,
                TotalPages = 0,
                ReportedTotalPages = 0,
                PagesScraped = 0,
                Requests = 0,
                BytesReceived = 0,
                CompletenessManifest = ScopeCompletenessManifest.Unsupported([]),
            };
        }

        // ── Page 0: discover totalPages ──
        bool page0Acquired = false;
        IDisposable? page0Admission = null;
        if (limiter is not null) { await AcquireEpicSlotAsync(limiter, ct); page0Acquired = true; }
        (ParsedPage? firstPage, int firstLen, FetchStatus firstStatus) page0;
        try
        {
            if (page0Acquired)
                page0Admission = _trafficCoordinator?.BeginAdmittedRequest();
            page0 = await FetchPageAsync(songId, instrument, 0, accessToken, accountId, limiter, ct, accessTokenProvider);
        }
        finally
        {
            page0Admission?.Dispose();
            if (page0Acquired) limiter?.Release();
        }
        pageStatuses[0] = page0.firstPage is not null
            ? FetchStatus.Success
            : page0.firstStatus;

        // Report page-0 to progress tracker (even if empty)
        if (page0.firstPage is not null)
        {
            _progress.ReportPageFetched(page0.firstLen);
        }

        if (page0.firstPage is null || page0.firstPage.TotalPages == 0)
        {
            _progress.ReportPage0(1);
            _progress.ReportLeaderboardComplete(instrument);
            var entries = page0.firstPage?.Entries ?? [];
            return new GlobalLeaderboardResult
            {
                SongId = songId,
                Instrument = instrument,
                Entries = entries,
                EntriesCount = entries.Count,
                TotalPages = page0.firstPage?.TotalPages ?? 0,
                ReportedTotalPages = page0.firstPage?.TotalPages ?? 0,
                PagesScraped = page0.firstPage is not null ? 1 : 0,
                Requests = 1,
                BytesReceived = page0.firstLen,
                CompletenessManifest = ScopeCompletenessManifest.Create(
                    expectedFirstPage: 0,
                    expectedLastPage: 0,
                    pageStatuses,
                    entries,
                    reportedTotalPages: page0.firstPage?.TotalPages ?? 0,
                    terminalBoundary: page0.firstPage is not null
                        ? ScopeTerminalBoundaryKind.EpicEmpty
                        : ScopeTerminalBoundaryKind.None),
            };
        }

        int totalPages = page0.firstPage.TotalPages;
        int entriesPerPage = page0.firstPage.Entries.Count;

        // Clamp to configured max to avoid spawning millions of tasks
        int reportedPages = totalPages;
        totalPages =
            LeaderboardPaginationPlanner.InitialPageCount(
                totalPages,
                maxPages);
        var requestedLastPage = totalPages - 1;
        var hitEpicBoundary = false;
        int? deepStartPage = null;
        int? deepEndPage = null;

        // ── Deep scrape detection: check if page 0's top score exceeds CHOpt threshold ──
        // overThreshold = trigger threshold (CHOpt × multiplier) — used only to decide whether to deep scrape.
        // validCutoff   = CHOpt max × cutoff multiplier — entries above this are "over-threshold" (exploited/cheated);
        //                 valid entry counting and pruning use this value.
        bool deepScrapeTriggered = false;
        int overThreshold = 0;
        int validCutoff = 0;
        if (LeaderboardPaginationPlanner.TryGetSoloThresholds(
                choptMaxScore,
                overThresholdMultiplier,
                validCutoffMultiplier,
                out overThreshold,
                out validCutoff) &&
            page0.firstPage.Entries.Count > 0)
        {
            int topScore =
                page0.firstPage.Entries.Max(
                    static entry => entry.Score);
            if (LeaderboardPaginationPlanner
                .ShouldDeepScrapeSolo(
                    page0.firstPage.Entries,
                    overThreshold))
            {
                deepScrapeTriggered = true;
                _log.LogInformation(
                    "Deep scrape triggered for {Label} ({Song}/{Instrument}): top score {TopScore:N0} exceeds " +
                    "{Multiplier:P0} CHOpt max {ChoptMax:N0} (trigger {Threshold:N0}, valid cutoff {Cutoff:N0}).",
                    label ?? songId, songId, instrument, topScore,
                    overThresholdMultiplier, choptMaxScore.GetValueOrDefault(), overThreshold, validCutoff);
            }
        }

        // Report capped page count for progress tracking (after clamp)
        _progress.ReportPage0(totalPages);

        if (totalPages > 1)
        {
            _log.LogDebug(
                "Scraping {Label} ({Song}/{Instrument}): {EntriesPerPage} entries/page × {TotalPages:N0} pages (of {ReportedPages:N0} reported, ~{EstEntries:N0} entries reported by Epic).",
                label ?? songId, songId, instrument, entriesPerPage, totalPages, reportedPages, (long)entriesPerPage * reportedPages);
        }

        var allEntries = new ConcurrentDictionary<int, List<LeaderboardEntry>>();
        allEntries[0] = page0.firstPage.Entries;

        int requestCount = 1;
        long totalBytes = page0.firstLen;

        if (totalPages > 1)
        {
            // Track consecutive 403s to detect Epic's access boundary.
            // Once we hit ForbiddenThreshold consecutive 403s, cancel remaining pages.
            int consecutive403s = 0;
            int boundaryLogged = 0; // 0 = not logged, 1 = logged (for atomic once-only)
            using var pageCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            // ── Pages 1…N in parallel (no Task.Run — pure async I/O) ──
            var tasks = new List<Task>(totalPages - 1);
            for (int p = 1; p < totalPages; p++)
            {
                int pageNum = p; // capture
                tasks.Add(FetchAndCollectPageAsync(pageNum));
            }

            async Task FetchAndCollectPageAsync(int pageNum)
            {
                if (pageCts.IsCancellationRequested) return;
                try
                {
                    var (parsed, bodyLen, status) = await _executor.WithCdnResilienceAsync(
                        work: () => FetchPageAsync(
                            songId, instrument, pageNum, accessToken, accountId, limiter, pageCts.Token, accessTokenProvider),
                        ct,
                        acquireSlot: limiter is not null ? () => AcquireEpicSlotAsync(limiter, pageCts.Token) : null,
                        releaseSlot: limiter is not null ? limiter.Release : null);
                    Interlocked.Increment(ref requestCount);
                    Interlocked.Add(ref totalBytes, bodyLen);
                    _progress.ReportPageFetched(bodyLen);
                    pageStatuses[pageNum] = parsed is not null
                        ? FetchStatus.Success
                        : status;

                    if (parsed is not null)
                    {
                        allEntries[pageNum] = parsed.Entries;
                        Interlocked.Exchange(ref consecutive403s, 0); // reset on success
                    }
                    else if (status == FetchStatus.Forbidden)
                    {
                        var count = Interlocked.Increment(ref consecutive403s);
                        if (count >= ForbiddenThreshold &&
                            Interlocked.CompareExchange(ref boundaryLogged, 1, 0) == 0)
                        {
                            hitEpicBoundary = true;
                            var entryCount = allEntries.Values.Sum(e => e.Count);
                            _log.LogInformation(
                                "Hit access boundary for {Label} ({Song}/{Instrument}) at page {Page}. " +
                                "Epic reported {ReportedPages:N0} pages but served {Fetched} pages ({Entries:N0} entries).",
                                label ?? songId, songId, instrument, pageNum,
                                reportedPages, allEntries.Count, entryCount);
                            try { pageCts.Cancel(); } catch { }
                        }
                        else if (!pageCts.IsCancellationRequested && count >= ForbiddenThreshold)
                        {
                            hitEpicBoundary = true;
                            // Already logged — just ensure cancellation
                            try { pageCts.Cancel(); } catch { }
                        }
                    }
                }
                catch (OperationCanceledException) when (pageCts.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // Cancelled due to access boundary — not an error
                }
            }

            await Task.WhenAll(tasks);
        }

        // ── Wave 2: deep scrape extension ──
        // If deep scrape was triggered, fetch additional pages beyond the normal cap.
        // When deferDeepScrape is true and target-driven mode is active, skip wave 2
        // and return metadata so a DeepScrapeCoordinator can run it breadth-first.
        // When validEntryTarget == 0 (legacy): fetch a fixed OverThresholdExtraPages block inline.
        if (deepScrapeTriggered && totalPages < reportedPages)
        {
            int wave2Start = totalPages;
            deepStartPage = wave2Start;

            if (deferDeepScrape && validEntryTarget > 0)
            {
                // ── Deferred mode: return metadata for coordinated deep scrape ──
                int validCount = allEntries.Values.Sum(page => page.Count(e => e.Score <= validCutoff));
                var needsDeepScrape =
                    LeaderboardPaginationPlanner
                        .NeedsTargetDrivenSoloExtension(
                            deepScrapeTriggered,
                            totalPages,
                            reportedPages,
                            validCount,
                            validEntryTarget);
                if (needsDeepScrape)
                {
                    _log.LogInformation(
                        "Deferring deep scrape for {Label} ({Song}/{Instrument}): " +
                        "{ValidCount:N0} valid entries from wave 1, wave 2 starts at page {Wave2Start} (of {ReportedPages:N0} reported).",
                        label ?? songId, songId, instrument, validCount, wave2Start, reportedPages);
                }
                else
                {
                    _log.LogInformation(
                        "Skipping coordinated deep scrape for {Label} ({Song}/{Instrument}): " +
                        "wave 1 already captured {ValidCount:N0}/{Target:N0} valid entries.",
                        label ?? songId,
                        songId,
                        instrument,
                        validCount,
                        validEntryTarget);
                }

                var wave1Ordered = allEntries
                    .OrderBy(x => x.Key)
                    .SelectMany(x => x.Value)
                    .ToList();

                _progress.ReportLeaderboardComplete(instrument);

                return new GlobalLeaderboardResult
                {
                    SongId = songId,
                    Instrument = instrument,
                    Entries = wave1Ordered,
                    EntriesCount = wave1Ordered.Count,
                    TotalPages = totalPages,
                    ReportedTotalPages = reportedPages,
                    PagesScraped = allEntries.Count,
                    Requests = requestCount,
                    BytesReceived = totalBytes,
                    CompletenessManifest = ScopeCompletenessManifest.Create(
                        expectedFirstPage: 0,
                        expectedLastPage: requestedLastPage,
                        pageStatuses,
                        wave1Ordered,
                        reportedPages,
                        hitEpicBoundary
                            ? ScopeTerminalBoundaryKind.EpicForbidden
                            : ScopeTerminalBoundaryKind.None,
                        GetTerminalBoundaryPage(pageStatuses),
                        needsDeepScrape ? deepStartPage : null,
                        deepEndPage),
                    DeferredDeepScrape = needsDeepScrape
                        ? new DeepScrapeMetadata
                        {
                            SongId = songId,
                            Instrument = instrument,
                            Label = label,
                            ValidCutoff = validCutoff,
                            Wave2Start = wave2Start,
                            ReportedPages = reportedPages,
                            InitialValidCount = validCount,
                        }
                        : null,
                };
            }

            if (validEntryTarget > 0)
            {
                // ── Target-driven mode (inline): fetch in batches until valid entry target is met ──
                // Valid entries are those at or below the cutoff (CHOpt max × cutoff multiplier), not the trigger threshold.
                int validCount = allEntries.Values.Sum(page => page.Count(e => e.Score <= validCutoff));
                int nextPage = wave2Start;

                while (LeaderboardPaginationPlanner
                    .NeedsTargetDrivenSoloExtension(
                        deepScrapeTriggered,
                        nextPage,
                        reportedPages,
                        validCount,
                        validEntryTarget))
                {
                    int batchEnd =
                        LeaderboardPaginationPlanner
                            .NextSoloBatchEnd(
                                nextPage,
                                reportedPages,
                                overThresholdExtraPages);
                    int batchSize = batchEnd - nextPage;
                    requestedLastPage = Math.Max(requestedLastPage, batchEnd - 1);
                    deepEndPage = batchEnd - 1;

                    _log.LogInformation(
                        "Deep scrape for {Label} ({Song}/{Instrument}): fetching pages {Start}–{End} " +
                        "({BatchSize} pages, {ValidCount:N0}/{Target:N0} valid entries so far).",
                        label ?? songId, songId, instrument, nextPage, batchEnd - 1,
                        batchSize, validCount, validEntryTarget);

                    int batchConsecutive403s = 0;
                    int batchBoundaryLogged = 0;
                    bool hitBoundary = false;
                    using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

                    var batchTasks = new List<Task>(batchSize);
                    for (int p = nextPage; p < batchEnd; p++)
                    {
                        int pageNum = p;
                        batchTasks.Add(FetchDeepScrapeBatchPageAsync(pageNum));
                    }

                    async Task FetchDeepScrapeBatchPageAsync(int pageNum)
                    {
                        if (batchCts.IsCancellationRequested) return;
                        bool acquired = false;
                        IDisposable? admittedRequest = null;
                        try
                        {
                            if (limiter is not null)
                            {
                                await AcquireEpicSlotAsync(limiter, batchCts.Token);
                                acquired = true;
                                admittedRequest = _trafficCoordinator?.BeginAdmittedRequest();
                            }

                            var (parsed, bodyLen, status) = await FetchPageAsync(
                                songId, instrument, pageNum, accessToken, accountId, limiter, batchCts.Token, accessTokenProvider);
                            Interlocked.Increment(ref requestCount);
                            Interlocked.Add(ref totalBytes, bodyLen);
                            _progress.ReportPageFetched(bodyLen);
                            pageStatuses[pageNum] = parsed is not null
                                ? FetchStatus.Success
                                : status;

                            if (parsed is not null)
                            {
                                allEntries[pageNum] = parsed.Entries;
                                Interlocked.Exchange(ref batchConsecutive403s, 0);
                            }
                            else if (status == FetchStatus.Forbidden)
                            {
                                var count = Interlocked.Increment(ref batchConsecutive403s);
                                if (count >= ForbiddenThreshold &&
                                    Interlocked.CompareExchange(ref batchBoundaryLogged, 1, 0) == 0)
                                {
                                    hitEpicBoundary = true;
                                    _log.LogInformation(
                                        "Hit access boundary during deep scrape for {Label} ({Song}/{Instrument}) at page {Page}.",
                                        label ?? songId, songId, instrument, pageNum);
                                    hitBoundary = true;
                                    try { batchCts.Cancel(); } catch { }
                                }
                                else if (!batchCts.IsCancellationRequested && count >= ForbiddenThreshold)
                                {
                                    hitEpicBoundary = true;
                                    hitBoundary = true;
                                    try { batchCts.Cancel(); } catch { }
                                }
                            }
                        }
                        catch (OperationCanceledException) when (batchCts.IsCancellationRequested && !ct.IsCancellationRequested)
                        {
                            // Cancelled due to access boundary — not an error
                        }
                        finally
                        {
                            admittedRequest?.Dispose();
                            if (acquired) limiter?.Release();
                        }
                    }

                    await Task.WhenAll(batchTasks);

                    // Count new valid entries from this batch
                    for (int p = nextPage; p < batchEnd; p++)
                    {
                        if (allEntries.TryGetValue(p, out var pageEntries))
                            validCount += pageEntries.Count(e => e.Score <= validCutoff);
                    }

                    nextPage = batchEnd;

                    if (hitBoundary) break;
                }

                if (validCount < validEntryTarget && nextPage >= reportedPages)
                {
                    _log.LogWarning(
                        "Deep scrape for {Label} ({Song}/{Instrument}): leaderboard exhausted with only " +
                        "{ValidCount:N0}/{Target:N0} valid entries ({TotalPages:N0} pages scraped).",
                        label ?? songId, songId, instrument, validCount, validEntryTarget, allEntries.Count);
                }
                else if (validCount >= validEntryTarget)
                {
                    _log.LogInformation(
                        "Deep scrape for {Label} ({Song}/{Instrument}): target met with " +
                        "{ValidCount:N0}/{Target:N0} valid entries ({TotalPages:N0} pages scraped).",
                        label ?? songId, songId, instrument, validCount, validEntryTarget, allEntries.Count);
                }
            }
            else
            {
                // ── Legacy mode: fixed page range ──
                int lastOverThresholdPage = 0;
                foreach (var (pageNum, pageEntries) in allEntries)
                {
                    if (pageEntries.Any(e => e.Score > validCutoff))
                        lastOverThresholdPage = Math.Max(lastOverThresholdPage, pageNum);
                }

                int wave2End =
                    LeaderboardPaginationPlanner
                        .LegacySoloExtensionEnd(
                            totalPages,
                            reportedPages,
                            lastOverThresholdPage,
                            overThresholdExtraPages);

                if (wave2End > wave2Start)
                {
                    int wave2PageCount = wave2End - wave2Start;
                    requestedLastPage = Math.Max(requestedLastPage, wave2End - 1);
                    deepEndPage = wave2End - 1;
                    _log.LogInformation(
                        "Deep scrape wave 2 for {Label} ({Song}/{Instrument}): fetching pages {Start}–{End} " +
                        "({PageCount} pages, last over-threshold entry on page {LastPage}).",
                        label ?? songId, songId, instrument, wave2Start, wave2End - 1,
                        wave2PageCount, lastOverThresholdPage);

                    int wave2Consecutive403s = 0;
                    int wave2BoundaryLogged = 0;
                    using var wave2Cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

                    var wave2Tasks = new List<Task>(wave2PageCount);
                    for (int p = wave2Start; p < wave2End; p++)
                    {
                        int pageNum = p;
                        wave2Tasks.Add(FetchWave2PageAsync(pageNum));
                    }

                    async Task FetchWave2PageAsync(int pageNum)
                    {
                        if (wave2Cts.IsCancellationRequested) return;
                        bool acquired = false;
                        IDisposable? admittedRequest = null;
                        try
                        {
                            if (limiter is not null)
                            {
                                await AcquireEpicSlotAsync(limiter, wave2Cts.Token);
                                acquired = true;
                                admittedRequest = _trafficCoordinator?.BeginAdmittedRequest();
                            }

                            var (parsed, bodyLen, status) = await FetchPageAsync(
                                songId, instrument, pageNum, accessToken, accountId, limiter, wave2Cts.Token, accessTokenProvider);
                            Interlocked.Increment(ref requestCount);
                            Interlocked.Add(ref totalBytes, bodyLen);
                            _progress.ReportPageFetched(bodyLen);
                            pageStatuses[pageNum] = parsed is not null
                                ? FetchStatus.Success
                                : status;

                            if (parsed is not null)
                            {
                                allEntries[pageNum] = parsed.Entries;
                                Interlocked.Exchange(ref wave2Consecutive403s, 0);
                            }
                            else if (status == FetchStatus.Forbidden)
                            {
                                var count = Interlocked.Increment(ref wave2Consecutive403s);
                                if (count >= ForbiddenThreshold &&
                                    Interlocked.CompareExchange(ref wave2BoundaryLogged, 1, 0) == 0)
                                {
                                    hitEpicBoundary = true;
                                    _log.LogInformation(
                                        "Hit access boundary during deep scrape wave 2 for {Label} ({Song}/{Instrument}) at page {Page}.",
                                        label ?? songId, songId, instrument, pageNum);
                                    try { wave2Cts.Cancel(); } catch { }
                                }
                                else if (!wave2Cts.IsCancellationRequested && count >= ForbiddenThreshold)
                                {
                                    hitEpicBoundary = true;
                                    try { wave2Cts.Cancel(); } catch { }
                                }
                            }
                        }
                        catch (OperationCanceledException) when (wave2Cts.IsCancellationRequested && !ct.IsCancellationRequested)
                        {
                            // Cancelled due to access boundary — not an error
                        }
                        finally
                        {
                            admittedRequest?.Dispose();
                            if (acquired) limiter?.Release();
                        }
                    }

                    await Task.WhenAll(wave2Tasks);

                    // Warn if over-threshold entries extend beyond wave 2
                    int wave2LastOverThreshold = 0;
                    for (int p = wave2Start; p < wave2End; p++)
                    {
                        if (allEntries.TryGetValue(p, out var entries) && entries.Any(e => e.Score > validCutoff))
                            wave2LastOverThreshold = p;
                    }
                    if (wave2LastOverThreshold >= wave2End - 1)
                    {
                        _log.LogWarning(
                            "Over-threshold entries may extend beyond deep scrape range for {Label} ({Song}/{Instrument}). " +
                            "Last over-threshold entry found on page {Page} (wave 2 end = {Wave2End}).",
                            label ?? songId, songId, instrument, wave2LastOverThreshold, wave2End - 1);
                    }
                }
            }
        }

        // Reassemble entries in page order
        var ordered = allEntries
            .OrderBy(x => x.Key)
            .SelectMany(x => x.Value)
            .ToList();

        _progress.ReportLeaderboardComplete(instrument);

        return new GlobalLeaderboardResult
        {
            SongId = songId,
            Instrument = instrument,
            Entries = ordered,
            EntriesCount = ordered.Count,
            TotalPages = totalPages,
            ReportedTotalPages = reportedPages,
            PagesScraped = allEntries.Count,
            Requests = requestCount,
            BytesReceived = totalBytes,
            CompletenessManifest = ScopeCompletenessManifest.Create(
                expectedFirstPage: 0,
                expectedLastPage: requestedLastPage,
                pageStatuses,
                ordered,
                reportedPages,
                hitEpicBoundary
                    ? ScopeTerminalBoundaryKind.EpicForbidden
                    : ScopeTerminalBoundaryKind.None,
                GetTerminalBoundaryPage(pageStatuses),
                deepStartPage,
                deepEndPage),
        };
    }

    private static int? GetTerminalBoundaryPage(
        IReadOnlyDictionary<int, FetchStatus> pageStatuses)
    {
        var forbiddenPages = pageStatuses
            .Where(static pair => pair.Value == FetchStatus.Forbidden)
            .Select(static pair => pair.Key)
            .ToArray();
        return forbiddenPages.Length == 0 ? null : forbiddenPages.Min();
    }

    /// <summary>
    /// Scrape all instruments for a single song, all in parallel.
    /// When called standalone, creates its own limiter; when called from
    /// <see cref="ScrapeManySongsAsync"/>, shares the cross-song adaptive limiter.
    /// </summary>
    public async Task<List<GlobalLeaderboardResult>> ScrapeSongAsync(
        string songId,
        string accessToken,
        string accountId,
        IEnumerable<string>? instruments = null,
        int maxConcurrency = DefaultMaxConcurrency,
        AdaptiveConcurrencyLimiter? sharedLimiter = null,
        CancellationToken ct = default,
        string? label = null,
        int maxPages = 0,
        SongMaxScores? maxScores = null,
        double overThresholdMultiplier = 1.05,
        int overThresholdExtraPages = 100,
        int validEntryTarget = 0,
        bool deferDeepScrape = false,
        double validCutoffMultiplier = 0.95,
        ScrapeAccessTokenProvider? accessTokenProvider = null)
    {
        var instList = (instruments ?? AllInstruments).ToList();
        var limiter = sharedLimiter ?? new AdaptiveConcurrencyLimiter(
            maxConcurrency, 4, maxConcurrency,
            _log);

        // Launch all instruments in parallel
        var tasks = instList.Select(inst =>
        {
            int? choptMax = maxScores?.GetByInstrument(inst);
            return ScrapeLeaderboardAsync(songId, inst, accessToken, accountId, limiter, ct, label, maxPages,
                choptMaxScore: choptMax, overThresholdMultiplier: overThresholdMultiplier,
                overThresholdExtraPages: overThresholdExtraPages,
                validEntryTarget: validEntryTarget,
                deferDeepScrape: deferDeepScrape,
                validCutoffMultiplier: validCutoffMultiplier,
                accessTokenProvider: accessTokenProvider);
        }).ToList();

        var resultsArr = await Task.WhenAll(tasks);
        var resultsList = resultsArr.ToList();

        // Deep scrape metadata is propagated via DeferredDeepScrape on each result.
        // The caller (ScrapeManySongsAsync) runs a single breadth-first coordinator
        // across ALL songs, avoiding per-song coordinators that starve the DOP pool.

        return resultsList;
    }

    /// <summary>
    /// Represents one song to scrape along with the instruments to query.
    /// </summary>
    public sealed class SongScrapeRequest
    {
        public required string SongId { get; init; }
        public required IReadOnlyList<string> Instruments { get; init; }
        /// <summary>Optional display label for logging (e.g. song title).</summary>
        public string? Label { get; init; }
        /// <summary>Optional CHOpt max scores for this song, used to trigger deep scrape when entries exceed the theoretical max.</summary>
        public SongMaxScores? MaxScores { get; init; }
    }

    /// <summary>
    /// Scrape many songs in parallel, sharing a single concurrency-limiting
    /// semaphore across ALL songs × instruments × pages.  This keeps the
    /// Epic API at a steady request rate without idle gaps between songs.
    /// </summary>
    /// <param name="onSongComplete">
    /// Optional callback invoked as each song completes, enabling pipelined
    /// persistence (disk I/O overlaps with remaining network I/O).
    /// </param>
    /// <returns>Dictionary keyed by songId → list of per-instrument results.</returns>
    public virtual async Task<Dictionary<string, List<GlobalLeaderboardResult>>> ScrapeManySongsAsync(
        IReadOnlyList<SongScrapeRequest> requests,
        string accessToken,
        string accountId,
        int maxConcurrency = DefaultMaxConcurrency,
        Func<string, List<GlobalLeaderboardResult>, ValueTask>? onSongComplete = null,
        CancellationToken ct = default,
        int maxPages = 0,
        bool sequential = false,
        int pageConcurrency = 10,
        int songConcurrency = 1,
        int maxRequestsPerSecond = 0,
        double overThresholdMultiplier = 1.05,
        int overThresholdExtraPages = 100,
        int validEntryTarget = 0,
        AdaptiveConcurrencyLimiter? sharedLimiter = null,
        bool deferDeepScrape = false,
        double validCutoffMultiplier = 0.95,
        Func<string, string, IReadOnlyList<LeaderboardEntry>, ValueTask>? onPageScraped = null,
        Func<string, string, IReadOnlyList<BandLeaderboardEntry>, ValueTask>? onBandPageScraped = null,
        ScrapeAccessTokenProvider? accessTokenProvider = null)
    {
        if (sequential)
        {
            return await ScrapeManySongsSequentialAsync(
                requests, accessToken, accountId, onSongComplete, ct, maxPages, pageConcurrency, songConcurrency,
                maxRequestsPerSecond, overThresholdMultiplier, overThresholdExtraPages, validEntryTarget,
                validCutoffMultiplier: validCutoffMultiplier,
                onPageScraped: onPageScraped,
                onBandPageScraped: onBandPageScraped,
                accessTokenProvider: accessTokenProvider);
        }

        var ownsLimiter = sharedLimiter is null;
        var limiter = sharedLimiter ?? new AdaptiveConcurrencyLimiter(
            maxConcurrency, minDop: Math.Min(32, maxConcurrency), maxDop: maxConcurrency,
            _log, maxRequestsPerSecond);
        try
        {
            _progress.SetAdaptiveLimiter(limiter);
            var results = new ConcurrentDictionary<string, List<GlobalLeaderboardResult>>();

            _log.LogInformation("Starting multi-song scrape: {SongCount} songs, DOP={MaxConcurrency} (adaptive)",
                requests.Count, maxConcurrency);

            var tasks = requests.Select(async req =>
            {
                var songResults = await ScrapeSongAsync(
                    req.SongId, accessToken, accountId,
                    instruments: req.Instruments,
                    sharedLimiter: limiter,
                    ct: ct,
                    label: req.Label,
                    maxPages: maxPages,
                    maxScores: req.MaxScores,
                    overThresholdMultiplier: overThresholdMultiplier,
                    overThresholdExtraPages: overThresholdExtraPages,
                    validEntryTarget: validEntryTarget,
                    deferDeepScrape: deferDeepScrape,
                    validCutoffMultiplier: validCutoffMultiplier,
                    accessTokenProvider: accessTokenProvider);

                results[req.SongId] = songResults;

                // Deferred scopes must retain their wave-1 rows until the coordinated
                // deep result is merged. Persist every other scope immediately.
                var immediateResults = songResults
                    .Where(static result => result.DeferredDeepScrape is null)
                    .ToList();
                if (onSongComplete is not null && immediateResults.Count > 0)
                    await onSongComplete(req.SongId, immediateResults);

                foreach (var r in immediateResults)
                {
                    r.Entries = [];
                }

                _progress.ReportSongComplete();
            }).ToList();

            await Task.WhenAll(tasks);

            // ── Phase 2: Coordinated deep scrape ──
            // Collect deferred deep scrape metadata from wave 1 results.
            // Run them breadth-first through the coordinator so lowest pages
            // across all combos are fetched first, keeping the DOP saturated.
            if (deferDeepScrape && validEntryTarget > 0)
            {
                var deferredMetadata = results.Values
                    .SelectMany(songResults => songResults)
                    .Where(r => r.DeferredDeepScrape is not null)
                    .Select(r => r.DeferredDeepScrape!)
                    .ToList();

                if (deferredMetadata.Count > 0)
                {
                    _log.LogInformation(
                        "Starting coordinated deep scrape: {Count} combos deferred from wave 1.",
                        deferredMetadata.Count);

                    _progress.SetSubOperation("deep_scraping");

                    var coordinator = new DeepScrapeCoordinator(this, _progress, _log);
                    var deepJobs = DeepScrapeCoordinator.BuildJobs(deferredMetadata, validEntryTarget);
                    long completedDeepJobs = 0;
                    _progress.SetDeepScrapeProgress(0, deepJobs.Count);

                    var deepResults = await coordinator.RunAsync(
                        deepJobs, limiter, accessToken, accountId,
                        seedBatch: overThresholdExtraPages,
                        onJobComplete: _ =>
                        {
                            _progress.SetDeepScrapeProgress(
                                Interlocked.Increment(ref completedDeepJobs),
                                deepJobs.Count);
                            return ValueTask.CompletedTask;
                        },
                        ct,
                        accessTokenProvider);

                    var deepResultsByScope = deepResults.ToDictionary(
                        static result => (result.SongId, result.Instrument));
                    var mergedResultsBySong = new Dictionary<string, List<GlobalLeaderboardResult>>(
                        StringComparer.OrdinalIgnoreCase);

                    foreach (var (songId, songResults) in results)
                    {
                        for (var index = 0; index < songResults.Count; index++)
                        {
                            var wave1 = songResults[index];
                            if (wave1.DeferredDeepScrape is null)
                                continue;

                            if (!deepResultsByScope.TryGetValue((wave1.SongId, wave1.Instrument), out var deep))
                                throw new InvalidOperationException(
                                    $"Coordinated deep scrape returned no result for {wave1.SongId}/{wave1.Instrument}.");

                            var mergedEntries = new List<LeaderboardEntry>(
                                wave1.Entries.Count + deep.Entries.Count);
                            mergedEntries.AddRange(wave1.Entries);
                            mergedEntries.AddRange(deep.Entries);

                            var merged = new GlobalLeaderboardResult
                            {
                                SongId = wave1.SongId,
                                Instrument = wave1.Instrument,
                                Entries = mergedEntries,
                                EntriesCount = mergedEntries.Count,
                                TotalPages = Math.Max(wave1.TotalPages, deep.TotalPages),
                                ReportedTotalPages = Math.Max(
                                    wave1.ReportedTotalPages,
                                    deep.ReportedTotalPages),
                                PagesScraped = wave1.PagesScraped + deep.PagesScraped,
                                Requests = wave1.Requests + deep.Requests,
                                BytesReceived = wave1.BytesReceived + deep.BytesReceived,
                                CompletenessManifest =
                                    wave1.CompletenessManifest is not null
                                    && deep.CompletenessManifest is not null
                                        ? ScopeCompletenessManifest.Merge(
                                            wave1.CompletenessManifest,
                                            deep.CompletenessManifest,
                                            mergedEntries)
                                        : null,
                            };

                            songResults[index] = merged;
                            if (!mergedResultsBySong.TryGetValue(songId, out var pending))
                            {
                                pending = [];
                                mergedResultsBySong[songId] = pending;
                            }
                            pending.Add(merged);
                        }
                    }

                    foreach (var (songId, mergedResults) in mergedResultsBySong)
                    {
                        if (onSongComplete is not null)
                            await onSongComplete(songId, mergedResults);

                        foreach (var result in mergedResults)
                            result.Entries = [];
                    }
                }
            }

            _progress.SetAdaptiveLimiter(null);

            return new Dictionary<string, List<GlobalLeaderboardResult>>(results);
        }
        finally
        {
            if (ownsLimiter) limiter.Dispose();
        }
    }

    /// <summary>
    /// Sequential scrape: one song at a time (or songConcurrency at a time),
    /// instruments in parallel, pages gated by the shared adaptive limiter.
    /// </summary>
    [ExcludeFromCodeCoverage(Justification = "Requires real HTTP with 5s retry delays; tested manually via --once mode.")]
    private async Task<Dictionary<string, List<GlobalLeaderboardResult>>> ScrapeManySongsSequentialAsync(
        IReadOnlyList<SongScrapeRequest> requests,
        string accessToken,
        string accountId,
        Func<string, List<GlobalLeaderboardResult>, ValueTask>? onSongComplete,
        CancellationToken ct,
        int maxPages,
        int pageConcurrency,
        int songConcurrency,
        int maxRequestsPerSecond = 0,
        double overThresholdMultiplier = 1.05,
        int overThresholdExtraPages = 100,
        int validEntryTarget = 0,
        double validCutoffMultiplier = 0.95,
        Func<string, string, IReadOnlyList<LeaderboardEntry>, ValueTask>? onPageScraped = null,
        Func<string, string, IReadOnlyList<BandLeaderboardEntry>, ValueTask>? onBandPageScraped = null,
        AdaptiveConcurrencyLimiter? sharedLimiter = null,
        int maxConcurrency = DefaultMaxConcurrency,
        ScrapeAccessTokenProvider? accessTokenProvider = null)
    {
        var results = new ConcurrentDictionary<string, List<GlobalLeaderboardResult>>();
        int effectiveSongConcurrency = Math.Max(1, songConcurrency);

        var limiter = new AdaptiveConcurrencyLimiter(
            pageConcurrency, minDop: Math.Min(32, pageConcurrency), maxDop: pageConcurrency, _log, maxRequestsPerSecond);

        _log.LogInformation(
            "Starting sequential scrape: {SongCount} songs ({SongDop} at a time, DOP={MaxDop}, adaptive)",
            requests.Count, effectiveSongConcurrency, limiter.MaxDop);
        try
        {
            _progress.SetAdaptiveLimiter(limiter);

            using var songSemaphore = new SemaphoreSlim(effectiveSongConcurrency, effectiveSongConcurrency);

            var tasks = requests.Select(async req =>
            {
                await songSemaphore.WaitAsync(ct);
                List<GlobalLeaderboardResult> songResults;
                try
                {
                    var instTasks = req.Instruments.Select(async inst =>
                    {
                        int? choptMax = req.MaxScores?.GetByInstrument(inst);
                        var result = await ScrapeLeaderboardSequentialAsync(
                            req.SongId, inst, accessToken, accountId, ct, req.Label, maxPages, limiter,
                            choptMaxScore: choptMax, overThresholdMultiplier: overThresholdMultiplier,
                            overThresholdExtraPages: overThresholdExtraPages,
                            validEntryTarget: validEntryTarget,
                            validCutoffMultiplier: validCutoffMultiplier,
                            onPageScraped: onPageScraped,
                            onBandPageScraped: onBandPageScraped,
                            maxScores: req.MaxScores,
                            accessTokenProvider: accessTokenProvider);

                        // When entries accumulated in-memory (onPageScraped was null),
                        // enqueue per-instrument immediately so memory is freed before
                        // waiting for sibling instruments to finish. This keeps peak
                        // memory proportional to one instrument's pages (~6 MB) rather
                        // than an entire song's (~36 MB) or all concurrent songs.
                        if (result.Entries.Count > 0 && onSongComplete is not null)
                        {
                            await onSongComplete(req.SongId, [result]);
                            result.Entries = [];
                        }

                        return result;
                    }).ToList();

                    songResults = (await Task.WhenAll(instTasks)).ToList();
                }
                finally
                {
                    songSemaphore.Release();
                }

                results[req.SongId] = songResults;

                // For the onPageScraped path, entries are already persisted per-page
                // and result.Entries is empty. For the in-memory path, entries were
                // already enqueued per-instrument above and cleared.
                // Call onSongComplete only if there are leftover entries (shouldn't
                // happen, but safety net for non-sequential callers).
                if (onSongComplete is not null)
                {
                    var remaining = songResults.Where(r => r.Entries.Count > 0).ToList();
                    if (remaining.Count > 0)
                        await onSongComplete(req.SongId, remaining);
                }

                // Release entry data after persistence callback
                foreach (var r in songResults)
                {
                    r.Entries = [];
                    r.DeferredDeepScrape = null;
                }

                _progress.ReportSongComplete();
            }).ToList();

            await Task.WhenAll(tasks);

            return new Dictionary<string, List<GlobalLeaderboardResult>>(results);
        }
        finally
        {
            _progress.SetAdaptiveLimiter(null);
            limiter.Dispose();
        }
    }

    /// <summary>
    /// Page fetching for one song/instrument gated by the shared adaptive limiter.
    /// Handles both solo instruments and band types (Band_Duets/Trios/Quad).
    /// </summary>
    [ExcludeFromCodeCoverage(Justification = "Requires real HTTP with 5s retry delays; tested manually via --once mode.")]
    private async Task<GlobalLeaderboardResult> ScrapeLeaderboardSequentialAsync(
        string songId,
        string instrument,
        string accessToken,
        string accountId,
        CancellationToken ct,
        string? label = null,
        int maxPages = 0,
        AdaptiveConcurrencyLimiter? limiter = null,
        int? choptMaxScore = null,
        double overThresholdMultiplier = 1.05,
        int overThresholdExtraPages = 100,
        int validEntryTarget = 0,
        double validCutoffMultiplier = 0.95,
        Func<string, string, IReadOnlyList<LeaderboardEntry>, ValueTask>? onPageScraped = null,
        Func<string, string, IReadOnlyList<BandLeaderboardEntry>, ValueTask>? onBandPageScraped = null,
        SongMaxScores? maxScores = null,
        ScrapeAccessTokenProvider? accessTokenProvider = null)
    {
        bool isBand = BandInstrumentMapping.AllBandTypes.Contains(instrument);

        // ── Page 0 ──
        // Band and solo use the same URL pattern; only the parser differs.
        ParsedPage? soloPage0 = null;
        ParsedBandPage? bandPage0 = null;
        int page0BodyLen = 0;
        int page0EntryCount = 0;
        int page0TotalPages = 0;

        if (isBand)
        {
            var bandFetched = await _executor.WithCdnResilienceAsync(
                work: () => FetchBandPageAsync(songId, instrument, 0, accessToken, accountId, limiter, ct, accessTokenProvider),
                ct,
                acquireSlot: limiter is not null ? () => AcquireEpicSlotAsync(limiter, ct) : null,
                releaseSlot: limiter is not null ? limiter.Release : null);
            bandPage0 = bandFetched.Page;
            page0BodyLen = bandFetched.BodyLength;
            if (bandPage0 is not null)
            {
                _progress.ReportPageFetched(page0BodyLen);
                page0EntryCount = bandPage0.Entries.Count;
                page0TotalPages = bandPage0.TotalPages;
            }
        }
        else
        {
            var fetched = await _executor.WithCdnResilienceAsync(
                work: () => FetchPageAsync(songId, instrument, 0, accessToken, accountId, limiter, ct, accessTokenProvider),
                ct,
                acquireSlot: limiter is not null ? () => AcquireEpicSlotAsync(limiter, ct) : null,
                releaseSlot: limiter is not null ? limiter.Release : null);
            soloPage0 = fetched.Page;
            page0BodyLen = fetched.BodyLength;
            if (soloPage0 is not null)
            {
                _progress.ReportPageFetched(page0BodyLen);
                page0EntryCount = soloPage0.Entries.Count;
                page0TotalPages = soloPage0.TotalPages;
            }
        }

        if (page0TotalPages == 0 && page0EntryCount == 0)
        {
            _progress.ReportPage0(1);
            _progress.ReportLeaderboardComplete(instrument);
            return new GlobalLeaderboardResult
            {
                SongId = songId,
                Instrument = instrument,
                Entries = [],
                EntriesCount = 0,
                TotalPages = 0,
                ReportedTotalPages = 0,
                PagesScraped = soloPage0 is not null || bandPage0 is not null ? 1 : 0,
                Requests = 1,
                BytesReceived = page0BodyLen,
            };
        }

        int reportedPages = page0TotalPages;
        int totalPages =
            LeaderboardPaginationPlanner.InitialPageCount(
                reportedPages,
                maxPages);

        _progress.ReportPage0(totalPages);

        var allEntries = (!isBand && onPageScraped is null) ? new ConcurrentDictionary<int, List<LeaderboardEntry>>() : null;
        int entriesCount = page0EntryCount;
        int pagesScraped = 1;

        // Persist or accumulate page 0
        if (isBand)
        {
            foreach (var entry in bandPage0!.Entries)
                BandScrapePhase.ApplyChOptValidation(entry, maxScores);
            if (onBandPageScraped is not null)
                await onBandPageScraped(songId, instrument, bandPage0.Entries);
        }
        else if (onPageScraped is not null)
            await onPageScraped(songId, instrument, soloPage0!.Entries);
        else
            allEntries![0] = soloPage0!.Entries;

        int requestCount = 1;
        long totalBytes = page0BodyLen;
        int consecutive403s = 0;
        int boundaryLogged = 0;

        if (totalPages > 1)
        {
            using var pageCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var tasks = new List<Task>(totalPages - 1);
            for (int p = 1; p < totalPages; p++)
            {
                int pageNum = p;
                tasks.Add(FetchPageWithLimiterAsync(pageNum));
            }

            async Task FetchPageWithLimiterAsync(int pageNum)
            {
                if (pageCts.IsCancellationRequested) return;
                try
                {
                    if (isBand)
                    {
                        var (bandParsed, bandBodyLen, bandStatus) = await _executor.WithCdnResilienceAsync(
                            work: () => FetchBandPageAsync(
                                songId, instrument, pageNum, accessToken, accountId, limiter, pageCts.Token, accessTokenProvider),
                            pageCts.Token,
                            acquireSlot: limiter is not null ? () => AcquireEpicSlotAsync(limiter, pageCts.Token) : null,
                            releaseSlot: limiter is not null ? limiter.Release : null);
                        Interlocked.Increment(ref requestCount);
                        Interlocked.Add(ref totalBytes, bandBodyLen);
                        _progress.ReportPageFetched(bandBodyLen);

                        if (bandParsed is not null && bandParsed.Entries.Count > 0)
                        {
                            foreach (var entry in bandParsed.Entries)
                                BandScrapePhase.ApplyChOptValidation(entry, maxScores);
                            if (onBandPageScraped is not null)
                                await onBandPageScraped(songId, instrument, bandParsed.Entries);
                            Interlocked.Add(ref entriesCount, bandParsed.Entries.Count);
                            Interlocked.Increment(ref pagesScraped);
                        }
                    }
                    else
                    {
                        var (parsed, bodyLen, status) = await _executor.WithCdnResilienceAsync(
                            work: () => FetchPageAsync(
                                songId, instrument, pageNum, accessToken, accountId, limiter, pageCts.Token, accessTokenProvider),
                            pageCts.Token,
                            acquireSlot: limiter is not null ? () => AcquireEpicSlotAsync(limiter, pageCts.Token) : null,
                            releaseSlot: limiter is not null ? limiter.Release : null);
                        Interlocked.Increment(ref requestCount);
                        Interlocked.Add(ref totalBytes, bodyLen);
                        _progress.ReportPageFetched(bodyLen);

                        if (parsed is not null)
                        {
                            if (onPageScraped is not null)
                                await onPageScraped(songId, instrument, parsed.Entries);
                            else
                                allEntries![pageNum] = parsed.Entries;
                            Interlocked.Add(ref entriesCount, parsed.Entries.Count);
                            Interlocked.Increment(ref pagesScraped);
                            Interlocked.Exchange(ref consecutive403s, 0);
                        }
                        else if (status == FetchStatus.Forbidden)
                        {
                            var count = Interlocked.Increment(ref consecutive403s);
                            if (count >= ForbiddenThreshold &&
                                Interlocked.CompareExchange(ref boundaryLogged, 1, 0) == 0)
                            {
                                _log.LogInformation(
                                    "Hit access boundary for {Label} ({Song}/{Instrument}) at page {Page}. " +
                                    "Epic reported {ReportedPages:N0} pages but served {Fetched} pages ({Entries:N0} entries).",
                                    label ?? songId, songId, instrument, pageNum,
                                    reportedPages, pagesScraped, entriesCount);
                                try { pageCts.Cancel(); } catch { }
                            }
                            else if (!pageCts.IsCancellationRequested && count >= ForbiddenThreshold)
                            {
                                try { pageCts.Cancel(); } catch { }
                            }
                        }
                    } // end solo branch
                }
                catch (OperationCanceledException) when (pageCts.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // Cancelled due to access boundary — not an error
                }
            }

            await Task.WhenAll(tasks);
        }

        // When entries were persisted per-page via callback, return metadata only.
        // When no callback was provided (e.g. tests), return accumulated entries.
        List<LeaderboardEntry> ordered;
        if (isBand || onPageScraped is not null)
        {
            ordered = [];
        }
        else
        {
            ordered = allEntries!
                .OrderBy(x => x.Key)
                .SelectMany(x => x.Value)
                .ToList();
            entriesCount = ordered.Count;
            pagesScraped = allEntries!.Count;
            allEntries.Clear(); // Release page-level references immediately
        }

        _progress.ReportLeaderboardComplete(instrument);

        return new GlobalLeaderboardResult
        {
            SongId = songId,
            Instrument = instrument,
            Entries = ordered,
            EntriesCount = entriesCount,
            TotalPages = totalPages,
            ReportedTotalPages = reportedPages,
            PagesScraped = pagesScraped,
            Requests = requestCount,
            BytesReceived = totalBytes,
        };
    }

    // ─── Parsing ────────────────────────────────────

    internal static async Task<ParsedPage?> ParsePageAsync(
        Stream stream,
        CancellationToken ct,
        bool captureProjection = false)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;
            var page = 0;
            var totalPages = 0;
            long? providerReportedTotalEntries = null;
            JsonElement entryArray = default;

            if (captureProjection &&
                !TryReadCaptureEnvelope(
                    root,
                    out page,
                    out totalPages,
                    out providerReportedTotalEntries,
                    out entryArray))
            {
                return null;
            }

            if (!captureProjection)
            {
                page =
                    root.TryGetProperty(
                        "page",
                        out var ordinaryPage) &&
                    ordinaryPage.ValueKind ==
                        JsonValueKind.Number
                        ? ordinaryPage.GetInt32()
                        : 0;
                totalPages =
                    root.TryGetProperty(
                        "totalPages",
                        out var ordinaryTotalPages) &&
                    ordinaryTotalPages.ValueKind ==
                        JsonValueKind.Number
                        ? ordinaryTotalPages.GetInt32()
                        : 0;
                providerReportedTotalEntries = null;
                entryArray =
                    root.TryGetProperty(
                        "entries",
                        out var ordinaryEntries) &&
                    ordinaryEntries.ValueKind ==
                        JsonValueKind.Array
                        ? ordinaryEntries
                        : default;
            }

            var entries = new List<LeaderboardEntry>();
            var providerEntryCount = 0;
            if (entryArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in entryArray.EnumerateArray())
                {
                    providerEntryCount++;
                    if (captureProjection &&
                        !IsStrictCaptureSoloEntry(e))
                    {
                        return null;
                    }
                    entries.Add(ParseEntryElement(e, extractBandContext: false));
                }
            }

            return new ParsedPage
            {
                Page = page,
                TotalPages = totalPages,
                Entries = entries,
                EstimatedBytes = entries.Count * 350 /* rough per-entry estimate */,
                ProviderEntryCount = providerEntryCount,
                ProviderReportedTotalEntries =
                    providerReportedTotalEntries,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal sealed class ParsedPage : IParsedPage<LeaderboardEntry>
    {
        public int Page { get; init; }
        public int TotalPages { get; init; }
        public List<LeaderboardEntry> Entries { get; init; } = [];
        IReadOnlyList<LeaderboardEntry> IParsedPage<LeaderboardEntry>.Entries => Entries;
        public int EstimatedBytes { get; init; }
        internal int ProviderEntryCount { get; init; }
        internal long? ProviderReportedTotalEntries { get; init; }
        internal bool IsSyntheticEventNotFound { get; init; }
    }

    /// <summary>
    /// Parsed result of a band leaderboard page.
    /// </summary>
    internal sealed class ParsedBandPage : IParsedPage<BandLeaderboardEntry>
    {
        public int Page { get; init; }
        public int TotalPages { get; init; }
        public List<BandLeaderboardEntry> Entries { get; init; } = [];
        IReadOnlyList<BandLeaderboardEntry> IParsedPage<BandLeaderboardEntry>.Entries => Entries;
        public int EstimatedBytes => Entries.Count * 500;
        internal int ProviderEntryCount { get; init; }
        internal long? ProviderReportedTotalEntries { get; init; }
        internal bool IsSyntheticEventNotFound { get; init; }
    }

    /// <summary>
    /// Parse a V1 band leaderboard page response, extracting <see cref="BandLeaderboardEntry"/>
    /// entries with per-member stats from <c>trackedStats</c>.
    /// </summary>
    internal static async Task<ParsedBandPage?> ParseBandPageAsync(
        Stream stream,
        CancellationToken ct,
        bool captureProjection = false,
        string? captureBandType = null)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;
            var page = 0;
            var totalPages = 0;
            long? providerReportedTotalEntries = null;
            JsonElement entryArray = default;

            if (captureProjection &&
                !TryReadCaptureEnvelope(
                    root,
                    out page,
                    out totalPages,
                    out providerReportedTotalEntries,
                    out entryArray))
            {
                return null;
            }

            if (!captureProjection)
            {
                page =
                    root.TryGetProperty(
                        "page",
                        out var ordinaryPage) &&
                    ordinaryPage.ValueKind ==
                        JsonValueKind.Number
                        ? ordinaryPage.GetInt32()
                        : 0;
                totalPages =
                    root.TryGetProperty(
                        "totalPages",
                        out var ordinaryTotalPages) &&
                    ordinaryTotalPages.ValueKind ==
                        JsonValueKind.Number
                        ? ordinaryTotalPages.GetInt32()
                        : 0;
                providerReportedTotalEntries = null;
                entryArray =
                    root.TryGetProperty(
                        "entries",
                        out var ordinaryEntries) &&
                    ordinaryEntries.ValueKind ==
                        JsonValueKind.Array
                        ? ordinaryEntries
                        : default;
            }

            var entries = new List<BandLeaderboardEntry>();
            var providerEntryCount = 0;
            if (entryArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in entryArray.EnumerateArray())
                {
                    providerEntryCount++;
                    if (captureProjection &&
                        !IsStrictCaptureBandEntry(
                            e,
                            captureBandType))
                    {
                        return null;
                    }
                    var bandEntry = ParseBandEntryElement(e);
                    if (bandEntry is not null)
                        entries.Add(bandEntry);
                }
            }

            return new ParsedBandPage
            {
                Page = page,
                TotalPages = totalPages,
                Entries = entries,
                ProviderEntryCount = providerEntryCount,
                ProviderReportedTotalEntries =
                    providerReportedTotalEntries,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Fetch a single page of a band leaderboard (V1 GET).
    /// Returns the parsed band page, content length, and status — matching
    /// the solo <see cref="FetchPageAsync"/> contract including 403 retry.
    /// </summary>
    internal async Task<(ParsedBandPage? Page, int BodyLength, FetchStatus Status)> FetchBandPageAsync(
        string songId,
        string bandType,
        int page,
        string accessToken,
        string accountId,
        AdaptiveConcurrencyLimiter? limiter,
        CancellationToken ct,
        ScrapeAccessTokenProvider? accessTokenProvider = null,
        bool captureProjection = false)
    {
        var url = $"{EventsBase}/api/v1/leaderboards/FNFestival/alltime_{songId}_{bandType}" +
                  $"/alltime/{accountId}?page={page}&rank=0&appId=Fortnite&showLiveSessions=false";

        var label = $"{songId}/{bandType}/page({page})";

        var authRetryCount = 0;
        var outerSendCount = 0;
        string sentAccessToken = accessToken;

        HttpRequestMessage CreateRequest()
        {
            sentAccessToken = accessTokenProvider?.CurrentAccessToken ?? accessToken;
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", sentAccessToken);
            return req;
        }

        // Outer loop: retries on transient 403 and 500 with escalating backoff.
        var exhaustedStatus = FetchStatus.RetryExhausted;
        for (int fetchAttempt = 0; fetchAttempt < 2; fetchAttempt++)
        {
            if (fetchAttempt > 0)
                await Task.Delay(TimeSpan.FromSeconds(5), ct);

            HttpResponseMessage res;
            try
            {
                if (outerSendCount++ > 0)
                {
                    await (limiter?.AcquireRateTokenAsync(ct) ??
                        Task.CompletedTask);
                }
                res = await _executor.SendAsync(
                    CreateRequest, limiter, label, MaxRetries, ct, maxRateLimitRetries: MaxRateLimitRetries);
            }
            catch (HttpRequestException ex)
            {
                _log.LogWarning("HTTP error for {Song}/{BandType} page {Page}: {Error}",
                    songId, bandType, page, ex.Message);
                _progress.ReportRetry();
                return (null, 0, FetchStatus.RetryExhausted);
            }

            using (res)
            {
                if (res.IsSuccessStatusCode)
                {
                    await using var stream = await res.Content.ReadAsStreamAsync(ct);
                    var contentLength = (int)(res.Content.Headers.ContentLength ?? 0);
                    var parsed = await ParseBandPageAsync(
                        stream,
                        ct,
                        captureProjection,
                        captureProjection
                            ? bandType
                            : null);

                    if (parsed is not null)
                        return (parsed, contentLength > 0 ? contentLength : parsed.Entries.Count * 500, FetchStatus.Success);

                    _log.LogWarning("Failed to parse {Song}/{BandType} page {Page}: ContentLength={CL}",
                        songId, bandType, page, contentLength);
                    if (string.Equals(
                            res.Content.Headers.ContentType?.MediaType,
                            "text/html",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        _executor.ReportMalformedSuccessResponse(res, label);
                    }
                    exhaustedStatus = FetchStatus.ParseFailure;
                    _progress.ReportRetry();
                    continue;
                }

                var statusCode = (int)res.StatusCode;

                if (statusCode == 401)
                {
                    if (accessTokenProvider is null)
                    {
                        _log.LogWarning("Band leaderboard request failed for {Song}/{BandType} page {Page}: 401 unauthorized and no refresh provider is available.",
                            songId, bandType, page);
                        return (null, 0, FetchStatus.Unauthorized);
                    }

                    if (authRetryCount > 0)
                    {
                        throw new ScrapeAuthenticationException(
                            $"Band leaderboard request for {songId}/{bandType} page {page} still returned 401 after token refresh.");
                    }

                    authRetryCount++;
                    _progress.ReportRetry();

                    var refreshed = await accessTokenProvider.RefreshAfterUnauthorizedAsync(sentAccessToken, label, ct);
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(refreshed) || string.Equals(refreshed, sentAccessToken, StringComparison.Ordinal))
                    {
                        throw new ScrapeAuthenticationException(
                            $"Unable to refresh access token after 401 for {songId}/{bandType} page {page}.");
                    }

                    fetchAttempt--;
                    continue;
                }

                // 409 is an edge error retried like 500 (see ResilientHttpExecutor).
                if (statusCode is 403 or 409 or 500)
                {
                    exhaustedStatus = statusCode == 403
                        ? FetchStatus.Forbidden
                        : FetchStatus.RetryExhausted;
                    _progress.ReportRetry();
                    continue;
                }

                string errorBody = "";
                string responseBody = "";
                try
                {
                    responseBody =
                        await res.Content.ReadAsStringAsync(ct);
                    errorBody = responseBody.Length > 200
                        ? responseBody[..200]
                        : responseBody;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch { }

                if (IsMissingLeaderboardEvent(
                        statusCode,
                        page,
                        errorBody) &&
                    (!captureProjection ||
                     IsExactMissingLeaderboardEvent(
                         statusCode,
                         page,
                         responseBody)))
                {
                    _log.LogInformation(
                        "Band leaderboard event is not available yet for {Song}/{BandType}; treating page 0 as a legitimate empty scope.",
                        songId,
                        bandType);
                    return (
                        new ParsedBandPage
                        {
                            Page = 0,
                            TotalPages = 0,
                            Entries = [],
                            ProviderEntryCount = 0,
                            ProviderReportedTotalEntries = 0,
                            IsSyntheticEventNotFound = true,
                        },
                        errorBody.Length,
                        FetchStatus.Success);
                }

                _log.LogWarning("Band leaderboard request failed for {Song}/{BandType} page {Page}: {StatusCode} {Body}",
                    songId, bandType, page, statusCode, errorBody);
                return (null, 0, FetchStatus.HttpFailure);
            }
        }

        _log.LogWarning("Exhausted all retry attempts for {Song}/{BandType} page {Page}.", songId, bandType, page);
        return (null, 0, exhaustedStatus);
    }

    private static bool TryReadCaptureEnvelope(
        JsonElement root,
        out int page,
        out int totalPages,
        out long? totalEntries,
        out JsonElement entries)
    {
        page = 0;
        totalPages = 0;
        totalEntries = null;
        entries = default;
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        var required = new HashSet<string>(
            StringComparer.Ordinal);
        var knownNames = new HashSet<string>(
            [
                "page",
                "totalPages",
                "totalEntries",
                "entries",
            ],
            StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (knownNames.Contains(property.Name))
            {
                if (!required.Add(property.Name))
                    return false;
            }
            else if (knownNames.Contains(
                         property.Name,
                         StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        if (required.Count != 4 ||
            !root.TryGetProperty("page", out var pageValue) ||
            pageValue.ValueKind != JsonValueKind.Number ||
            !pageValue.TryGetInt32(out page) ||
            page < 0 ||
            !root.TryGetProperty(
                "totalPages",
                out var totalPagesValue) ||
            totalPagesValue.ValueKind != JsonValueKind.Number ||
            !totalPagesValue.TryGetInt32(out totalPages) ||
            totalPages < 0 ||
            !root.TryGetProperty(
                "totalEntries",
                out var totalEntriesValue) ||
            totalEntriesValue.ValueKind != JsonValueKind.Number ||
            !totalEntriesValue.TryGetInt64(
                out var parsedTotalEntries) ||
            parsedTotalEntries < 0 ||
            !root.TryGetProperty("entries", out entries) ||
            entries.ValueKind != JsonValueKind.Array ||
            entries.EnumerateArray().Any(
                static entry =>
                    entry.ValueKind !=
                    JsonValueKind.Object))
        {
            return false;
        }

        totalEntries = parsedTotalEntries;
        return true;
    }

    /// <summary>
    /// Parse a V2 leaderboard response, which is a flat JSON array of entry objects
    /// (unlike V1 which wraps entries in <c>{"entries": [...]}</c>).
    /// </summary>
    private static async Task<List<LeaderboardEntry>?> ParseV2ResponseAsync(Stream stream, CancellationToken ct)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Array)
                return null;

            var entries = new List<LeaderboardEntry>();
            foreach (var e in root.EnumerateArray())
            {
                var entry = ParseEntryElement(e, extractBandContext: true);
                entries.Add(entry);
            }
            return entries;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<List<BandLeaderboardEntry>> ParseV2BandResponseAsync(Stream stream, CancellationToken ct)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return [];

            var entries = new List<BandLeaderboardEntry>();
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                var entry = ParseBandEntryElement(element);
                if (entry is not null)
                    entries.Add(entry);
            }

            return entries;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Parse a single leaderboard entry JSON element (shared between V1 and V2 parsers).
    /// </summary>
    private static LeaderboardEntry ParseEntryElement(JsonElement e, bool extractBandContext = true)
    {
        var entry = new LeaderboardEntry();

        if (e.TryGetProperty("teamId", out var tid) && tid.ValueKind == JsonValueKind.String)
            entry.AccountId = tid.GetString()!;
        else if (e.TryGetProperty("team_id", out var tid2) && tid2.ValueKind == JsonValueKind.String)
            entry.AccountId = tid2.GetString()!;

        if (e.TryGetProperty("rank", out var rk) && rk.ValueKind == JsonValueKind.Number)
            entry.Rank = rk.GetInt32();
        if (e.TryGetProperty("percentile", out var pct) && pct.ValueKind == JsonValueKind.Number)
            entry.Percentile = pct.GetDouble();

        if (e.TryGetProperty("sessionHistory", out var sh) && sh.ValueKind == JsonValueKind.Array)
        {
            int bestScore = 0;
            int bestAccuracy = 0;
            int bestFullCombo = 0;
            int bestStars = 0;
            int bestSeason = 0;
            int bestDifficulty = 0;
            string? bestEndTime = null;
            JsonElement bestStats = default;
            bool hasBestStats = false;

            foreach (var session in sh.EnumerateArray())
            {
                if (!session.TryGetProperty("trackedStats", out var ts) || ts.ValueKind != JsonValueKind.Object)
                    continue;

                int score = ts.TryGetProperty("SCORE", out var sc) && sc.ValueKind == JsonValueKind.Number
                    ? sc.GetInt32() : 0;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestAccuracy = ts.TryGetProperty("ACCURACY", out var ac) && ac.ValueKind == JsonValueKind.Number
                        ? ac.GetInt32() : 0;
                    bestFullCombo = ts.TryGetProperty("FULL_COMBO", out var fc) && fc.ValueKind == JsonValueKind.Number
                        ? fc.GetInt32() : 0;
                    bestStars = ts.TryGetProperty("STARS_EARNED", out var se) && se.ValueKind == JsonValueKind.Number
                        ? se.GetInt32() : 0;
                    bestSeason = ts.TryGetProperty("SEASON", out var sn) && sn.ValueKind == JsonValueKind.Number
                        ? sn.GetInt32() : 0;
                    bestDifficulty = ts.TryGetProperty("DIFFICULTY", out var df) && df.ValueKind == JsonValueKind.Number
                        ? df.GetInt32() : 0;
                    bestEndTime = session.TryGetProperty("endTime", out var et) && et.ValueKind == JsonValueKind.String
                        ? et.GetString() : null;
                    bestStats = ts;
                    hasBestStats = true;
                }
            }

            entry.Score = bestScore;
            entry.Accuracy = bestAccuracy;
            entry.IsFullCombo = bestFullCombo == 1;
            entry.Stars = bestStars;
            entry.Season = bestSeason;
            entry.Difficulty = bestDifficulty;
            entry.EndTime = bestEndTime;

            // Extract band context from best session if it was a group play.
            // Presence of M_1_* fields indicates multiple members.
            // Only extracted for V2 lookups (registered user data) — V1 solo scrape
            // skips this since band data is collected via BandScrapePhase instead.
            if (extractBandContext && hasBestStats)
            {
                ExtractBandContext(entry, bestStats);
            }
        }

        return entry;
    }

    /// <summary>
    /// Check if the best session's trackedStats contains multi-member (band) context
    /// and populate the entry's band fields if so.
    /// </summary>
    private static void ExtractBandContext(LeaderboardEntry entry, JsonElement stats)
    {
        // Quick check: if M_1_INSTRUMENT exists, this was a group session
        if (!stats.TryGetProperty("M_1_INSTRUMENT", out _))
            return;

        var members = ParseMemberStats(stats);
        if (members.Count < 2)
            return;

        entry.BandMembers = members;
        entry.BandScore = GetNullableIntStat(stats, "B_SCORE");
        entry.BaseScore = GetNullableIntStat(stats, "B_BASESCORE");
        entry.InstrumentBonus = GetNullableIntStat(stats, "B_INSTRUMENT_BONUS");
        entry.OverdriveBonus = GetNullableIntStat(stats, "B_OVERDRIVE_BONUS");
        entry.InstrumentCombo = string.Join(':',
            members.Select(m => m.InstrumentId).OrderBy(id => id));
    }

    private static bool IsStrictCaptureSoloEntry(
        JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object ||
            !TryReadExclusiveString(
                entry,
                "teamId",
                "team_id",
                out _) ||
            !TryReadRequiredInt(
                entry,
                "rank",
                out var rank) ||
            rank <= 0 ||
            !entry.TryGetProperty(
                "percentile",
                out var percentile) ||
            percentile.ValueKind !=
                JsonValueKind.Number ||
            !percentile.TryGetDouble(
                out var percentileValue) ||
            !double.IsFinite(percentileValue) ||
            !entry.TryGetProperty(
                "sessionHistory",
                out var sessionHistory) ||
            sessionHistory.ValueKind !=
                JsonValueKind.Array)
        {
            return false;
        }

        JsonElement bestSession = default;
        JsonElement bestStats = default;
        var bestScore = int.MinValue;
        var foundBest = false;
        foreach (var session in
                 sessionHistory.EnumerateArray())
        {
            if (session.ValueKind !=
                    JsonValueKind.Object ||
                !session.TryGetProperty(
                    "trackedStats",
                    out var stats) ||
                stats.ValueKind !=
                    JsonValueKind.Object ||
                !TryReadRequiredInt(
                    stats,
                    "SCORE",
                    out var score) ||
                score <= 0)
            {
                return false;
            }
            if (!foundBest || score > bestScore)
            {
                bestScore = score;
                bestSession = session;
                bestStats = stats;
                foundBest = true;
            }
        }
        if (!foundBest ||
            !TryReadRequiredInt(
                bestStats,
                "ACCURACY",
                out _) ||
            !TryReadRequiredInt(
                bestStats,
                "FULL_COMBO",
                out var fullCombo) ||
            fullCombo is < 0 or > 1 ||
            !TryReadRequiredInt(
                bestStats,
                "STARS_EARNED",
                out _) ||
            !TryReadRequiredInt(
                bestStats,
                "SEASON",
                out _) ||
            !TryReadRequiredInt(
                bestStats,
                "DIFFICULTY",
                out _))
        {
            return false;
        }
        return !bestSession.TryGetProperty(
                   "endTime",
                   out var endTime) ||
               endTime.ValueKind ==
                   JsonValueKind.String;
    }

    // ─── Band entry parsing ─────────────────────────────

    /// <summary>
    /// Parse a band leaderboard entry from a V1 or V2 JSON element.
    /// Extracts <c>teamAccountIds</c>, sorts them to form a deterministic <c>TeamKey</c>,
    /// and parses <c>trackedStats</c> for per-member instrument/score data.
    /// Returns null if the entry has empty/invalid member IDs.
    /// </summary>
    internal static BandLeaderboardEntry? ParseBandEntryElement(JsonElement e)
    {
        // Extract team member IDs
        if (!e.TryGetProperty("teamAccountIds", out var taIds) || taIds.ValueKind != JsonValueKind.Array)
            return null;

        var members = new List<string>();
        foreach (var id in taIds.EnumerateArray())
        {
            if (id.ValueKind != JsonValueKind.String)
                continue;
            var accountId = id.GetString();
            if (string.IsNullOrWhiteSpace(accountId))
                continue;
            members.Add(accountId);
        }

        if (members.Count < 2)
            return null; // Need at least 2 members for a band

        // Sort lexicographically for deterministic team_key (Epic's ordering is NOT stable)
        var sorted = members.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
        var teamKey = string.Join(':', sorted);

        var entry = new BandLeaderboardEntry
        {
            TeamKey = teamKey,
            TeamMembers = members.ToArray(),
        };

        if (e.TryGetProperty("rank", out var rk) && rk.ValueKind == JsonValueKind.Number)
            entry.Rank = rk.GetInt32();
        if (e.TryGetProperty("percentile", out var pct) && pct.ValueKind == JsonValueKind.Number)
            entry.Percentile = pct.GetDouble();

        // Parse trackedStats from the best session (highest SCORE)
        if (e.TryGetProperty("sessionHistory", out var sh) && sh.ValueKind == JsonValueKind.Array)
        {
            ParseBandBestSession(entry, sh);
        }
        else
        {
            // V1 may have score at top level without sessionHistory
            if (e.TryGetProperty("score", out var topScore) && topScore.ValueKind == JsonValueKind.Number)
                entry.Score = topScore.GetInt32();
            if (e.TryGetProperty("pointsEarned", out var pts) && pts.ValueKind == JsonValueKind.Number && entry.Score == 0)
                entry.Score = pts.GetInt32();
        }

        return entry;
    }

    private static bool IsStrictCaptureBandEntry(
        JsonElement entry,
        string? bandType)
    {
        var expectedMemberCount =
            BandInstrumentMapping.ExpectedMemberCount(
                bandType ?? "");
        if (expectedMemberCount <= 0 ||
            !TryReadRequiredInt(
                entry,
                "rank",
                out var rank) ||
            rank <= 0 ||
            !entry.TryGetProperty(
                "percentile",
                out var percentile) ||
            percentile.ValueKind !=
                JsonValueKind.Number ||
            !percentile.TryGetDouble(
                out var percentileValue) ||
            !double.IsFinite(percentileValue) ||
            !entry.TryGetProperty(
                "teamAccountIds",
                out var teamAccountIds) ||
            teamAccountIds.ValueKind !=
                JsonValueKind.Array ||
            teamAccountIds.GetArrayLength() !=
                expectedMemberCount)
        {
            return false;
        }

        var teamMembers = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var account in
                 teamAccountIds.EnumerateArray())
        {
            if (account.ValueKind !=
                    JsonValueKind.String ||
                string.IsNullOrWhiteSpace(
                    account.GetString()) ||
                !teamMembers.Add(account.GetString()!))
            {
                return false;
            }
        }

        if (!entry.TryGetProperty(
                "sessionHistory",
                out var sessionHistory) ||
            sessionHistory.ValueKind !=
                JsonValueKind.Array)
        {
            return false;
        }

        JsonElement bestStats = default;
        var bestScore = int.MinValue;
        var foundBest = false;
        foreach (var session in
                 sessionHistory.EnumerateArray())
        {
            if (session.ValueKind !=
                    JsonValueKind.Object ||
                !session.TryGetProperty(
                    "trackedStats",
                    out var stats) ||
                stats.ValueKind !=
                    JsonValueKind.Object ||
                !stats.TryGetProperty(
                    "SCORE",
                    out var scoreElement) ||
                scoreElement.ValueKind !=
                    JsonValueKind.Number ||
                !scoreElement.TryGetInt32(
                    out var score))
            {
                return false;
            }
            if (!foundBest || score > bestScore)
            {
                bestScore = score;
                bestStats = stats;
                foundBest = true;
            }
        }
        if (!foundBest)
            return false;
        if (!TryReadRequiredInt(
                bestStats,
                "ACCURACY",
                out _) ||
            !TryReadRequiredInt(
                bestStats,
                "FULL_COMBO",
                out var fullCombo) ||
            fullCombo is < 0 or > 1 ||
            !TryReadRequiredInt(
                bestStats,
                "STARS_EARNED",
                out _) ||
            !TryReadRequiredInt(
                bestStats,
                "SEASON",
                out _) ||
            !TryReadRequiredInt(
                bestStats,
                "DIFFICULTY",
                out _))
        {
            return false;
        }

        var memberAccounts = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);
        var memberIndexes = new HashSet<int>();
        foreach (var property in
                 bestStats.EnumerateObject())
        {
            if (!property.Name.StartsWith(
                    "M_",
                    StringComparison.Ordinal) ||
                !property.Name.Contains(
                    "_ID_",
                    StringComparison.Ordinal))
            {
                continue;
            }

            var parts = property.Name.Split('_', 4);
            if (parts.Length != 4 ||
                !int.TryParse(
                    parts[1],
                    out var memberIndex) ||
                memberIndex < 0 ||
                memberIndex >= expectedMemberCount ||
                string.IsNullOrWhiteSpace(parts[3]) ||
                !memberIndexes.Add(memberIndex) ||
                !memberAccounts.Add(parts[3]))
            {
                return false;
            }
        }
        if (memberIndexes.Count !=
                expectedMemberCount ||
            !memberAccounts.SetEquals(teamMembers))
        {
            return false;
        }

        for (var memberIndex = 0;
             memberIndex < expectedMemberCount;
             memberIndex++)
        {
            if (!bestStats.TryGetProperty(
                    $"M_{memberIndex}_INSTRUMENT",
                    out var instrumentElement) ||
                instrumentElement.ValueKind !=
                    JsonValueKind.Number ||
                !instrumentElement.TryGetInt32(
                    out var instrumentId) ||
                BandInstrumentMapping.ToLeaderboardType(
                    instrumentId) is null)
            {
                return false;
            }
            foreach (var suffix in new[]
                     {
                         "SCORE",
                         "ACCURACY",
                         "FULL_COMBO",
                         "STARS_EARNED",
                         "DIFFICULTY",
                     })
            {
                if (!TryReadRequiredInt(
                        bestStats,
                        $"M_{memberIndex}_{suffix}",
                        out var value) ||
                    suffix == "FULL_COMBO" &&
                    value is < 0 or > 1)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool TryReadRequiredInt(
        JsonElement element,
        string propertyName,
        out int value)
    {
        value = 0;
        return element.TryGetProperty(
                   propertyName,
                   out var property) &&
               property.ValueKind ==
                   JsonValueKind.Number &&
               property.TryGetInt32(out value);
    }

    private static bool TryReadExclusiveString(
        JsonElement element,
        string primaryName,
        string alternateName,
        out string value)
    {
        value = "";
        var hasPrimary = element.TryGetProperty(
            primaryName,
            out var primary);
        var hasAlternate = element.TryGetProperty(
            alternateName,
            out var alternate);
        if (hasPrimary == hasAlternate)
            return false;
        var selected = hasPrimary
            ? primary
            : alternate;
        if (selected.ValueKind !=
                JsonValueKind.String)
        {
            return false;
        }
        value = selected.GetString() ?? "";
        return !string.IsNullOrWhiteSpace(value);
    }

    /// <summary>
    /// Parse the best session from a band entry's <c>sessionHistory</c> array.
    /// Extracts band-level stats (<c>B_*</c>) and per-member stats (<c>M_{i}_*</c>).
    /// </summary>
    private static void ParseBandBestSession(BandLeaderboardEntry entry, JsonElement sessionHistory)
    {
        int bestScore = 0;
        JsonElement bestStats = default;
        string? bestEndTime = null;

        foreach (var session in sessionHistory.EnumerateArray())
        {
            if (!session.TryGetProperty("trackedStats", out var ts) || ts.ValueKind != JsonValueKind.Object)
                continue;

            int score = ts.TryGetProperty("SCORE", out var sc) && sc.ValueKind == JsonValueKind.Number
                ? sc.GetInt32() : 0;

            if (score > bestScore)
            {
                bestScore = score;
                bestStats = ts;
                bestEndTime = session.TryGetProperty("endTime", out var et) && et.ValueKind == JsonValueKind.String
                    ? et.GetString() : null;
            }
        }

        if (bestScore == 0)
            return;

        entry.Score = bestScore;
        entry.EndTime = bestEndTime;

        // Band-level stats
        entry.Accuracy = GetIntStat(bestStats, "ACCURACY");
        entry.IsFullCombo = GetIntStat(bestStats, "FULL_COMBO") == 1;
        entry.Stars = GetIntStat(bestStats, "STARS_EARNED");
        entry.Difficulty = GetIntStat(bestStats, "DIFFICULTY");
        entry.Season = GetIntStat(bestStats, "SEASON");
        entry.BaseScore = GetNullableIntStat(bestStats, "B_BASESCORE");
        entry.InstrumentBonus = GetNullableIntStat(bestStats, "B_INSTRUMENT_BONUS");
        entry.OverdriveBonus = GetNullableIntStat(bestStats, "B_OVERDRIVE_BONUS");

        // Per-member stats: parse M_{i}_* fields
        ParseBandMemberStats(entry, bestStats);

        // Build canonical instrument combo from member stats (sorted instrument IDs, colon-joined)
        if (entry.MemberStats.Count > 0)
        {
            entry.InstrumentCombo = string.Join(':',
                entry.MemberStats.Select(m => m.InstrumentId).OrderBy(id => id));
        }
    }

    /// <summary>
    /// Extract per-member stats from <c>trackedStats</c> using the <c>M_{i}_*</c> field pattern.
    /// Maps member index → account ID via <c>M_{i}_ID_{accountId}</c> keys.
    /// Shared between band entry parsing and solo entry band-context extraction.
    /// </summary>
    internal static List<BandMemberStats> ParseMemberStats(JsonElement stats)
    {
        var memberStats = new Dictionary<int, BandMemberStats>();

        foreach (var prop in stats.EnumerateObject())
        {
            var name = prop.Name;

            // M_{i}_ID_{accountId} → maps index to account
            if (name.StartsWith("M_") && name.Contains("_ID_"))
            {
                var parts = name.Split('_', 4); // M, {i}, ID, {accountId}
                if (parts.Length >= 4 && int.TryParse(parts[1], out var idx))
                {
                    var ms = GetOrCreateMemberStats(memberStats, idx);
                    ms.AccountId = parts[3];
                }
            }
            // M_{i}_INSTRUMENT
            else if (name.StartsWith("M_") && name.EndsWith("_INSTRUMENT"))
            {
                var parts = name.Split('_', 3);
                if (parts.Length >= 3 && int.TryParse(parts[1], out var idx) && prop.Value.ValueKind == JsonValueKind.Number)
                {
                    GetOrCreateMemberStats(memberStats, idx).InstrumentId = prop.Value.GetInt32();
                }
            }
            // M_{i}_SCORE
            else if (name.StartsWith("M_") && name.EndsWith("_SCORE"))
            {
                var parts = name.Split('_', 3);
                if (parts.Length >= 3 && int.TryParse(parts[1], out var idx) && prop.Value.ValueKind == JsonValueKind.Number)
                {
                    GetOrCreateMemberStats(memberStats, idx).Score = prop.Value.GetInt32();
                }
            }
            // M_{i}_ACCURACY
            else if (name.StartsWith("M_") && name.EndsWith("_ACCURACY"))
            {
                var parts = name.Split('_', 3);
                if (parts.Length >= 3 && int.TryParse(parts[1], out var idx) && prop.Value.ValueKind == JsonValueKind.Number)
                {
                    GetOrCreateMemberStats(memberStats, idx).Accuracy = prop.Value.GetInt32();
                }
            }
            // M_{i}_FULL_COMBO
            else if (name.StartsWith("M_") && name.EndsWith("_FULL_COMBO"))
            {
                var parts = name.Split('_', 3);
                if (parts.Length >= 3 && int.TryParse(parts[1], out var idx) && prop.Value.ValueKind == JsonValueKind.Number)
                {
                    GetOrCreateMemberStats(memberStats, idx).IsFullCombo = prop.Value.GetInt32() == 1;
                }
            }
            // M_{i}_STARS_EARNED
            else if (name.StartsWith("M_") && name.EndsWith("_STARS_EARNED"))
            {
                var parts = name.Split('_', 3);
                if (parts.Length >= 3 && int.TryParse(parts[1], out var idx) && prop.Value.ValueKind == JsonValueKind.Number)
                {
                    GetOrCreateMemberStats(memberStats, idx).Stars = prop.Value.GetInt32();
                }
            }
            // M_{i}_DIFFICULTY
            else if (name.StartsWith("M_") && name.EndsWith("_DIFFICULTY"))
            {
                var parts = name.Split('_', 3);
                if (parts.Length >= 3 && int.TryParse(parts[1], out var idx) && prop.Value.ValueKind == JsonValueKind.Number)
                {
                    GetOrCreateMemberStats(memberStats, idx).Difficulty = prop.Value.GetInt32();
                }
            }
        }

        return memberStats
            .OrderBy(kv => kv.Key)
            .Select(kv => kv.Value)
            .ToList();
    }

    /// <summary>
    /// Extract per-member stats and apply to a <see cref="BandLeaderboardEntry"/>.
    /// Delegates to <see cref="ParseMemberStats"/> for the actual field extraction.
    /// </summary>
    private static void ParseBandMemberStats(BandLeaderboardEntry entry, JsonElement stats)
    {
        entry.MemberStats = ParseMemberStats(stats);
    }

    private static BandMemberStats GetOrCreateMemberStats(Dictionary<int, BandMemberStats> dict, int index)
    {
        if (!dict.TryGetValue(index, out var ms))
        {
            ms = new BandMemberStats { MemberIndex = index };
            dict[index] = ms;
        }
        return ms;
    }

    private static int GetIntStat(JsonElement stats, string key) =>
        stats.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    private static int? GetNullableIntStat(JsonElement stats, string key) =>
        stats.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
}

// ─── Models ──────────────────────────────────────

/// <summary>
/// A single player's entry on a global leaderboard.
/// </summary>
public sealed class LeaderboardEntry
{
    public string AccountId { get; set; } = "";
    public int Rank { get; set; }
    public double Percentile { get; set; }
    public int Score { get; set; }
    public int Accuracy { get; set; }
    public bool IsFullCombo { get; set; }
    public int Stars { get; set; }
    public int Season { get; set; }
    /// <summary>Epic difficulty level: 0 = Easy, 1 = Medium, 2 = Hard, 3 = Expert.</summary>
    public int Difficulty { get; set; }
    /// <summary>ISO 8601 timestamp when the best session ended (from API's endTime field). Null when not available.</summary>
    public string? EndTime { get; set; }
    /// <summary>Real rank from Epic API (backfill/lookup). Survives RecomputeAllRanks. 0 = not set.</summary>
    public int ApiRank { get; set; }
    /// <summary>Origin of this entry: "scrape" (global scrape), "backfill" (user backfill target), "neighbor" (backfill neighborhood).</summary>
    public string Source { get; set; } = "scrape";

    // ─── Band context (populated when best session was a group play) ───

    /// <summary>
    /// Per-member stats extracted from <c>M_{i}_*</c> fields in trackedStats.
    /// Null when the best session was truly solo (only M_0 present).
    /// When non-null, contains 2–4 members including the entry owner.
    /// </summary>
    public List<BandMemberStats>? BandMembers { get; set; }

    /// <summary>Band total score (<c>B_SCORE</c>). Null for solo sessions.</summary>
    public int? BandScore { get; set; }

    /// <summary>Sum of member base scores before bonuses (<c>B_BASESCORE</c>). Null for solo sessions.</summary>
    public int? BaseScore { get; set; }

    /// <summary>Instrument diversity bonus (<c>B_INSTRUMENT_BONUS</c>). Null for solo sessions.</summary>
    public int? InstrumentBonus { get; set; }

    /// <summary>Overdrive bonus (<c>B_OVERDRIVE_BONUS</c>). Null for solo sessions.</summary>
    public int? OverdriveBonus { get; set; }

    /// <summary>
    /// Sorted instrument IDs colon-joined (e.g., "0:3:4" = Guitar+Drums+ProGuitar).
    /// Null for solo sessions.
    /// </summary>
    public string? InstrumentCombo { get; set; }
}

/// <summary>
/// A single session from a player's <c>sessionHistory</c> array.
/// Each session represents one play/run of the song in that leaderboard window.
/// </summary>
public sealed class SessionHistoryEntry
{
    public string AccountId { get; set; } = "";
    public int Rank { get; set; }
    public double Percentile { get; set; }
    public int Score { get; set; }
    public int Accuracy { get; set; }
    public bool IsFullCombo { get; set; }
    public int Stars { get; set; }
    public int Season { get; set; }
    /// <summary>Epic difficulty level: 0 = Easy, 1 = Medium, 2 = Hard, 3 = Expert.</summary>
    public int Difficulty { get; set; }
    /// <summary>ISO 8601 timestamp when the session ended.</summary>
    public string? EndTime { get; set; }
}

/// <summary>
/// Metadata needed to run a deferred deep scrape for one song+instrument.
/// Populated when <c>deferDeepScrape</c> is true and the leaderboard triggers deep scraping.
/// </summary>
public sealed class DeepScrapeMetadata
{
    public required string SongId { get; init; }
    public required string Instrument { get; init; }
    public string? Label { get; init; }
    /// <summary>Raw CHOpt max score — entries above this are over-threshold.</summary>
    public required int ValidCutoff { get; init; }
    /// <summary>First page number for wave 2 (= clamped totalPages from wave 1).</summary>
    public required int Wave2Start { get; init; }
    /// <summary>Total pages reported by Epic's API (unclamped).</summary>
    public required int ReportedPages { get; init; }
    /// <summary>Valid entries (≤ ValidCutoff) already captured in wave 1.</summary>
    public required int InitialValidCount { get; init; }
}

/// <summary>
/// Result of scraping one song+instrument leaderboard.
/// </summary>
public sealed class GlobalLeaderboardResult
{
    public string SongId { get; init; } = "";
    public string Instrument { get; init; } = "";
    public List<LeaderboardEntry> Entries { get; set; } = [];
    /// <summary>Snapshot of <c>Entries.Count</c> taken at construction time. Survives after <c>Entries</c> is cleared to free memory.</summary>
    public int EntriesCount { get; init; }
    public int TotalPages { get; init; }
    /// <summary>The uncapped page count reported by Epic's API. Use <c>ReportedTotalPages * 100</c> for population estimate.</summary>
    public int ReportedTotalPages { get; init; }
    public int PagesScraped { get; init; }
    public int Requests { get; init; }
    public long BytesReceived { get; init; }
    public ScopeCompletenessManifest? CompletenessManifest { get; init; }
    /// <summary>
    /// When non-null, deep scraping was triggered but deferred for coordinated execution.
    /// The coordinator should use this metadata to run wave 2 breadth-first across all deferred combos.
    /// </summary>
    public DeepScrapeMetadata? DeferredDeepScrape { get; set; }
}
