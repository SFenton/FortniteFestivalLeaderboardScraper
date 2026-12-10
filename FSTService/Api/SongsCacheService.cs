using System.Text.Json;
using FortniteFestival.Core;
using FortniteFestival.Core.Services;
using FSTService.Persistence;
using FSTService.Scraping;

namespace FSTService.Api;

internal readonly record struct SongsCacheBuildToken(
    long ContentRevision,
    long? PublicationId,
    bool ContentMutationInProgress);

internal enum SongsCacheWriteResult
{
    Stored,
    Stale,
    Blocked,
}

/// <summary>
/// Caches the serialized /api/songs JSON response and its ETag.
/// Primed eagerly after scrape passes, path generation, and catalog sync.
/// Falls back to on-demand build if not yet primed.
/// </summary>
public sealed class SongsCacheService
{
    private readonly object _lock = new();
    private readonly Func<long?>? _publicationIdProvider;
    private readonly TimeSpan _cacheTtl;
    private byte[]? _cachedJson;
    private string? _etag;
    private DateTime _cachedAt;
    private long? _publicationId;
    private long _contentRevision;
    private int _contentMutationDepth;
    private Action? _refresh;
    private static readonly TimeSpan DefaultCacheTtl =
        TimeSpan.FromSeconds(30);

    public SongsCacheService(
        Func<long?>? publicationIdProvider = null,
        TimeSpan? cacheTtl = null)
    {
        _publicationIdProvider = publicationIdProvider;
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
    }

    /// <summary>
    /// Returns (json, etag) if cached and not expired; otherwise null.
    /// </summary>
    public (byte[] Json, string ETag)? Get()
    {
        lock (_lock)
        {
            if (ClearForPublicationMismatch())
                return null;

            if (_cachedJson is not null &&
                DateTime.UtcNow - _cachedAt < _cacheTtl)
                return (_cachedJson, _etag!);
            return null;
        }
    }

    /// <summary>
    /// Returns the last cached response regardless of freshness.
    /// Used as a last-good fallback when rebuilding the live songs payload fails.
    /// </summary>
    public (byte[] Json, string ETag)? GetStale()
    {
        lock (_lock)
        {
            if (ClearForPublicationMismatch())
                return null;

            return _cachedJson is null ? null : (_cachedJson, _etag!);
        }
    }

    /// <summary>
    /// Stores the serialized JSON response and computes an ETag.
    /// </summary>
    public string Set(byte[] json)
    {
        var etag = ResponseCacheService.ComputeETag(json);
        long? publicationId;
        lock (_lock)
        {
            _contentRevision++;
            _cachedJson = json;
            _etag = etag;
            _cachedAt = DateTime.UtcNow;
            publicationId =
                _publicationIdProvider?.Invoke();
            _publicationId = publicationId;
        }
        return etag;
    }

    /// <summary>
    /// Invalidates the cache so the next request rebuilds it.
    /// </summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _contentRevision++;
            _cachedJson = null;
            _etag = null;
            _publicationId = null;
        }
    }

    public void InvalidateForContentChange() => Invalidate();

    internal SongsCacheBuildToken CaptureBuildToken()
    {
        var publicationId = _publicationIdProvider?.Invoke();
        lock (_lock)
        {
            return new SongsCacheBuildToken(
                _contentRevision,
                publicationId,
                _contentMutationDepth > 0);
        }
    }

    internal SongsCacheWriteResult TrySetIfBuildTokenUnchanged(
        byte[] json,
        SongsCacheBuildToken token,
        out string etag)
    {
        etag = ResponseCacheService.ComputeETag(json);
        var publicationId = _publicationIdProvider?.Invoke();
        lock (_lock)
        {
            if (_contentRevision != token.ContentRevision ||
                publicationId != token.PublicationId)
            {
                return SongsCacheWriteResult.Stale;
            }

            if (token.ContentMutationInProgress ||
                _contentMutationDepth > 0)
            {
                return SongsCacheWriteResult.Blocked;
            }

            _contentRevision++;
            _cachedJson = json;
            _etag = etag;
            _cachedAt = DateTime.UtcNow;
            _publicationId = publicationId;
        }
        return SongsCacheWriteResult.Stored;
    }

    internal IDisposable BeginContentMutation()
    {
        lock (_lock)
        {
            _contentMutationDepth++;
            _contentRevision++;
            _cachedJson = null;
            _etag = null;
            _publicationId = null;
        }

        return new ContentMutationLease(this);
    }

    public void SetDurableRefresh(Action durableRefresh)
    {
        _refresh = durableRefresh
            ?? throw new ArgumentNullException(
                nameof(durableRefresh));
    }

    private void EndContentMutation()
    {
        var refresh = false;
        lock (_lock)
        {
            if (_contentMutationDepth <= 0)
                return;

            _contentMutationDepth--;
            _contentRevision++;
            _cachedJson = null;
            _etag = null;
            _publicationId = null;
            refresh = _contentMutationDepth == 0;
        }
        if (refresh)
            _refresh?.Invoke();
    }

    private bool ClearForPublicationMismatch()
    {
        if (_publicationIdProvider is null
            || _cachedJson is null
            || _publicationId == _publicationIdProvider())
        {
            return false;
        }

        _cachedJson = null;
        _etag = null;
        _publicationId = null;
        _contentRevision++;
        return true;
    }

    /// <summary>
    /// Builds the songs JSON and primes the cache in one call.
    /// Replaces Invalidate() at all call sites.
    /// </summary>
    public void Prime(
        FestivalService service,
        IPathDataStore pathStore,
        IMetaDatabase metaDb,
        GlobalLeaderboardPersistence persistence,
        ScrapeTimePrecomputer precomputer,
        JsonSerializerOptions jsonOpts)
    {
        while (true)
        {
            var token = CaptureBuildToken();
            var jsonBytes = BuildSongsJson(
                service,
                pathStore,
                metaDb,
                persistence,
                precomputer,
                jsonOpts);
            var result = TrySetIfBuildTokenUnchanged(
                jsonBytes,
                token,
                out _);
            if (result is SongsCacheWriteResult.Stored
                or SongsCacheWriteResult.Blocked)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Builds the /api/songs JSON payload from current data sources.
    /// </summary>
    public static byte[] BuildSongsJson(
        FestivalService service,
        IPathDataStore pathStore,
        IMetaDatabase metaDb,
        GlobalLeaderboardPersistence persistence,
        ScrapeTimePrecomputer precomputer,
        JsonSerializerOptions jsonOpts)
    {
        var maxScoresMap = pathStore.GetLiveAllMaxScores();
        // Prefer the season_windows table (authoritative, set by events-API discovery)
        // but floor by the max season observed across instrument DBs. This defends
        // against Epic renaming a window in a way our regex doesn't match: if S14
        // data has already been persisted, the UI reflects it even before the next
        // events-API refresh upserts a matching season_windows row.
        var metaSeason = metaDb.GetCurrentSeason();
        var instrumentMax = persistence.GetMaxSeasonAcrossInstruments() ?? 0;
        var currentSeason = Math.Max(metaSeason, instrumentMax);
        var popTiers = precomputer.GetPopulationTiers();
        return BuildSongsJson(
            service.Songs,
            maxScoresMap,
            currentSeason,
            popTiers,
            jsonOpts);
    }

    internal static byte[] BuildSongsJson(
        IReadOnlyCollection<Song> sourceSongs,
        IReadOnlyDictionary<string, SongMaxScores>
            maxScoresMap,
        int currentSeason,
        IReadOnlyDictionary<
            (string SongId, string Instrument),
            PopulationTierData>? popTiers,
        JsonSerializerOptions jsonOpts)
    {
        var allSongs = sourceSongs;
        var droppedSongs = allSongs.Where(s => s.track?.su is null).ToList();
        if (droppedSongs.Count > 0)
        {
            foreach (var d in droppedSongs)
                Console.Error.WriteLine($"[SongsCache] Dropped song from /api/songs: _title='{d._title}', track={(d.track is null ? "null" : "present")}, su={(d.track?.su is null ? "null" : $"'{d.track.su}'")}");
        }
        Console.Error.WriteLine($"[SongsCache] BuildSongsJson: {allSongs.Count} total songs, {droppedSongs.Count} dropped, {allSongs.Count - droppedSongs.Count} returned");
        var songs = OrderSongsForPublicResponse(allSongs)
            .Select(s =>
            {
                maxScoresMap.TryGetValue(s.track.su, out var ms);

                // Build population tiers per instrument (if precomputed)
                Dictionary<string, PopulationTierData>? songPopTiers = null;
                if (popTiers is not null)
                {
                    songPopTiers = new Dictionary<string, PopulationTierData>(StringComparer.OrdinalIgnoreCase);
                    foreach (var inst in FSTService.Scraping.GlobalLeaderboardScraper.AllInstruments)
                    {
                        if (popTiers.TryGetValue((s.track.su, inst), out var pt))
                            songPopTiers[inst] = pt;
                    }
                    if (songPopTiers.Count == 0) songPopTiers = null;
                }

                return new
                {
                    songId     = s.track.su,
                    title      = s.track.tt,
                    artist     = s.track.an,
                    album      = s.track.ab,
                    year       = s.track.ry,
                    tempo      = s.track.mt,
                    sig        = s.track.sig,
                    durationSeconds = s.track.dn == 0 ? (int?)null : s.track.dn,
                    albumArt   = TrimAlbumArt(s.track.au),
                    genres     = s.track.ge,
                    doubleBassSupported = ms?.DoubleBassSupported,
                    // Difficulty per instrument. proDrums and proCymbals share the same
                    // spark-track value (@in.pd) — Epic stores a single plastic-drums difficulty.
                    // proVocals is mic-mode difficulty (@in.bd); 99 means the song has no Karaoke chart.
                    difficulty = s.track.@in is null ? null : new
                    {
                        guitar     = (int?)s.track.@in.gr,
                        bass       = (int?)s.track.@in.ba,
                        vocals     = (int?)s.track.@in.vl,
                        drums      = (int?)s.track.@in.ds,
                        proGuitar  = (int?)s.track.@in.pg,
                        proBass    = (int?)s.track.@in.pb,
                        proDrums   = (int?)s.track.@in.pd,
                        proCymbals = (int?)s.track.@in.pd,
                        proVocals  = Track.HasChartedDifficulty(s.track.@in.bd) ? s.track.@in.bd : (int?)null,
                    },
                    maxScores = BuildPublicMaxScores(ms),
                    populationTiers = songPopTiers,
                    pathsGeneratedAt = ms?.GeneratedAt,
                    pathArtifactGenerationId = ms?.ArtifactGenerationId,
                    pathExpectedInstruments = ms?.ExpectedInstruments,
                    pathChoptVersion = ms?.CHOptVersion,
                    pathChoptBinarySha256 = ms?.CHOptBinarySha256,
                    pathGenerationProfile = ms?.GenerationProfile,
                };
            })
            .ToList();

        var payload = new { count = songs.Count, currentSeason, songs };
        return JsonSerializer.SerializeToUtf8Bytes(payload, jsonOpts);
    }

    private readonly object _incomingLock = new();
    private (long? PublicationId, long? CatalogVersion, string? ContentHash, byte[] Json, string ETag)? _incoming;

    /// <summary>
    /// Returns the cached metadata-only payload for songs ingested into the
    /// exact live catalog after the current publication, rebuilding only when
    /// the live catalog or current publication changes.
    /// </summary>
    internal (byte[] Json, string ETag) GetOrBuildIncoming(
        CatalogAdditionsAwaitingPublication additions,
        JsonSerializerOptions jsonOpts)
    {
        lock (_incomingLock)
        {
            if (_incoming is { } cached
                && cached.PublicationId == additions.PublishedPublicationId
                && cached.CatalogVersion == additions.LiveCatalogVersion
                && cached.ContentHash == additions.LiveContentHash
                && additions.LiveCatalogVersion is not null)
                return (cached.Json, cached.ETag);
        }

        var json = BuildIncomingSongsJson(additions, jsonOpts);
        var etag = ResponseCacheService.ComputeETag(json);
        lock (_incomingLock)
        {
            _incoming = (
                additions.PublishedPublicationId,
                additions.LiveCatalogVersion,
                additions.LiveContentHash,
                json,
                etag);
        }
        return (json, etag);
    }

    /// <summary>
    /// Metadata-only projection of songs that are ingested but not yet in a
    /// publication. They carry no maximum scores, paths, or population tiers,
    /// so they never contribute published leaderboard or ranking data.
    /// </summary>
    internal static byte[] BuildIncomingSongsJson(
        CatalogAdditionsAwaitingPublication additions,
        JsonSerializerOptions jsonOpts)
    {
        var songs = OrderSongsForPublicResponse(
                additions.Songs.Where(static s => s.track?.su is { Length: > 0 }))
            .Select(static s => new
            {
                songId     = s.track.su,
                title      = s.track.tt,
                artist     = s.track.an,
                album      = s.track.ab,
                year       = s.track.ry,
                tempo      = s.track.mt,
                sig        = s.track.sig,
                durationSeconds = s.track.dn == 0 ? (int?)null : s.track.dn,
                albumArt   = TrimAlbumArt(s.track.au),
                genres     = s.track.ge,
                difficulty = s.track.@in is null ? null : new
                {
                    guitar     = (int?)s.track.@in.gr,
                    bass       = (int?)s.track.@in.ba,
                    vocals     = (int?)s.track.@in.vl,
                    drums      = (int?)s.track.@in.ds,
                    proGuitar  = (int?)s.track.@in.pg,
                    proBass    = (int?)s.track.@in.pb,
                    proDrums   = (int?)s.track.@in.pd,
                    proCymbals = (int?)s.track.@in.pd,
                    proVocals  = Track.HasChartedDifficulty(s.track.@in.bd) ? s.track.@in.bd : (int?)null,
                },
                awaitingPublication = true,
            })
            .ToList();

        var payload = new
        {
            count = songs.Count,
            publishedPublicationId = additions.PublishedPublicationId,
            songs,
        };
        return JsonSerializer.SerializeToUtf8Bytes(payload, jsonOpts);
    }

    internal static IReadOnlyDictionary<string, int>? BuildPublicMaxScores(
        SongMaxScores? maxScores)
    {
        if (maxScores is null)
            return null;

        var result = new Dictionary<string, int>(
            StringComparer.Ordinal);
        Add("Solo_Guitar", maxScores.MaxLeadScore);
        Add("Solo_Bass", maxScores.MaxBassScore);
        Add("Solo_Drums", maxScores.MaxDrumsScore);
        Add("Solo_Vocals", maxScores.MaxVocalsScore);
        Add("Solo_PeripheralGuitar", maxScores.MaxProLeadScore);
        Add("Solo_PeripheralBass", maxScores.MaxProBassScore);
        Add(
            "Solo_PeripheralCymbals",
            maxScores.MaxProCymbalsScore);
        Add("Solo_PeripheralDrums", maxScores.MaxProDrumsScore);
        return result.Count == 0 ? null : result;

        void Add(string instrument, int? value)
        {
            if (value.HasValue)
                result[instrument] = value.Value;
        }
    }


    internal static IEnumerable<Song> OrderSongsForPublicResponse(IEnumerable<Song> songs) =>
        songs
            .Where(static song => song.track?.su is not null)
            .OrderBy(static song => song.track.su, StringComparer.Ordinal);

    private static string? TrimAlbumArt(string? url)
        => url is not null && url.StartsWith(ApiEndpoints.AlbumArtPrefix, StringComparison.Ordinal)
            ? url[ApiEndpoints.AlbumArtPrefix.Length..]
            : url;

    private sealed class ContentMutationLease : IDisposable
    {
        private SongsCacheService? _owner;

        public ContentMutationLease(SongsCacheService owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?
                .EndContentMutation();
        }
    }
}
