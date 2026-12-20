using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using FSTService.Scraping;
using Npgsql;
using NpgsqlTypes;

namespace FSTService.Persistence;

/// <summary>
/// Per-instrument leaderboard database (<see cref="IInstrumentDatabase"/> implementation).
/// All queries include WHERE instrument = @instrument since instruments share a single
/// leaderboard_entries table. MVCC handles concurrent reads/writes natively.
/// </summary>
public sealed class InstrumentDatabase : IInstrumentDatabase
{
    private readonly NpgsqlDataSource _ds;
    private readonly ILogger<InstrumentDatabase> _log;
    private readonly Lazy<bool> _rankHistoryHasPrimaryKey;
    private const string LeaderboardEntriesSnapshotTable = "leaderboard_entries_snapshot";
    private const string LeaderboardSnapshotStateTable = "leaderboard_snapshot_state";
    private const string LeaderboardEntriesOverlayTable = "leaderboard_entries_overlay";
    private const string LeaderboardBandContextTable = "leaderboard_band_context";
    private const string SoloCurrentProjectionTable = "current_leaderboard_entries";
    private const string SoloCurrentProjectionScopeTable = "solo_current_projection_scope";
    private const int OverlayPriorityNeighbor = 100;
    private const int OverlayPriorityPreservedCurrent = 200;
    private const string InstrumentScrapeStateTable = "instrument_scrape_state";
    private const string AccountRankingStatsTable = "account_ranking_stats";
    internal const string RankedAccountCountReadSql = "SELECT COUNT(*) FROM account_rankings WHERE instrument = @instrument";
    private const string RankHistorySnapshotStatsTable = "rank_history_snapshot_stats";
    private const string MaxThresholdsCte = """
        max_thresholds AS MATERIALIZED (
            SELECT threshold.song_id, threshold.max_score
            FROM unnest(
                @thresholdSongIds::TEXT[],
                @thresholdMaxScores::INTEGER[])
                AS threshold(song_id, max_score)
        )
        """;
    public string Instrument { get; }

    /// <summary>
    /// When true, current-state reads resolve from the source map selected by
    /// scrape_publication_state instead of the worker's active snapshot state.
    /// </summary>
    public bool UsePublishedScopeSources { get; set; }
    private bool UsePublishedScopeSourcesForRead =>
        UsePublishedScopeSources || PublishedSoloReadScope.Value;

    private static readonly AsyncLocal<bool> PublishedSoloReadScope = new();

    /// <summary>
    /// When true, worker-side current-state reads resolve finalized snapshots
    /// plus overlays and never fall back to leaderboard_entries.
    /// </summary>
    public bool UseSnapshotOverlayWorkerReaders { get; set; }

    /// <summary>
    /// When true, the worker has rebuilt and validated the current projection
    /// against the active snapshot/overlay source for this pass.
    /// </summary>
    public bool UseValidatedCurrentProjectionForWorkerReaders { get; set; }

    private static readonly AsyncLocal<bool> ValidatedProjectionReadScope = new();

    /// <summary>
    /// True inside <see cref="BeginValidatedProjectionReadScope"/> on the current
    /// async flow only; other concurrent operations keep their own matching.
    /// </summary>
    internal static bool IsValidatedProjectionReadScopeActive => ValidatedProjectionReadScope.Value;

    internal static IDisposable BeginPublishedSoloReadScope()
    {
        var previous = PublishedSoloReadScope.Value;
        PublishedSoloReadScope.Value = true;
        return new PublishedSoloReadScopeHandle(previous);
    }

    internal static bool IsPublishedSoloReadScopeActive =>
        PublishedSoloReadScope.Value;

    /// <summary>
    /// Lets projected current-state reads issued from this async flow (and work it
    /// starts) match ready scopes against the active snapshot during the
    /// public-read freeze, without changing reads issued by other operations.
    /// </summary>
    internal static IDisposable BeginValidatedProjectionReadScope()
    {
        var previous = ValidatedProjectionReadScope.Value;
        ValidatedProjectionReadScope.Value = true;
        return new ValidatedProjectionReadScopeHandle(previous);
    }

    private sealed class ValidatedProjectionReadScopeHandle(bool previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                ValidatedProjectionReadScope.Value = previous;
        }
    }

    private sealed class PublishedSoloReadScopeHandle(bool previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                PublishedSoloReadScope.Value = previous;
        }
    }

    /// <summary>
    /// When true, filtered projection reads preserve projection order by using
    /// the stored rank as the window ordering key.
    /// </summary>
    public bool UseStoredProjectionRanksForFilteredReads { get; set; }

    internal bool BypassCurrentProjectionForMaintenance
    { get; set; }

    /// <summary>
    /// When true, supplemental backfill, refresh, and neighbor writes continue
    /// to maintain leaderboard_entries in addition to leaderboard_entries_overlay.
    /// </summary>
    public bool WriteLegacyLiveLeaderboardSupplementalRows { get; set; } = true;

    /// <summary>Exposes the data source for batched writer transactions.</summary>
    internal NpgsqlDataSource DataSource => _ds;

    /// <summary>Below this entry count, use the prepared-statement loop. Above, use COPY + merge.</summary>
    internal const int BulkThreshold = 50;

    private bool MustBypassCurrentProjection =>
        BypassCurrentProjectionForMaintenance
        || UseSnapshotOverlayWorkerReaders
        && !UseValidatedCurrentProjectionForWorkerReaders;

    private const string LeaderboardEntryConflictUpdateWhere =
        " WHERE EXCLUDED.score != leaderboard_entries.score " +
        "OR (EXCLUDED.rank > 0 AND leaderboard_entries.rank IS DISTINCT FROM EXCLUDED.rank) " +
        "OR (EXCLUDED.api_rank > 0 AND leaderboard_entries.api_rank IS DISTINCT FROM EXCLUDED.api_rank) " +
        "OR (EXCLUDED.percentile > 0 AND leaderboard_entries.percentile <= 0) " +
        "OR (EXCLUDED.difficulty >= 0 AND leaderboard_entries.difficulty < 0) " +
        "OR (EXCLUDED.source = 'scrape' AND leaderboard_entries.source != 'scrape') " +
        "OR (EXCLUDED.source = 'backfill' AND leaderboard_entries.source NOT IN ('scrape', 'backfill')) " +
        "OR (EXCLUDED.band_members_json IS NOT NULL AND leaderboard_entries.band_members_json IS DISTINCT FROM EXCLUDED.band_members_json) " +
        "OR (EXCLUDED.band_score IS NOT NULL AND leaderboard_entries.band_score IS DISTINCT FROM EXCLUDED.band_score) " +
        "OR (EXCLUDED.base_score IS NOT NULL AND leaderboard_entries.base_score IS DISTINCT FROM EXCLUDED.base_score) " +
        "OR (EXCLUDED.instrument_bonus IS NOT NULL AND leaderboard_entries.instrument_bonus IS DISTINCT FROM EXCLUDED.instrument_bonus) " +
        "OR (EXCLUDED.overdrive_bonus IS NOT NULL AND leaderboard_entries.overdrive_bonus IS DISTINCT FROM EXCLUDED.overdrive_bonus) " +
        "OR (EXCLUDED.instrument_combo IS NOT NULL AND leaderboard_entries.instrument_combo IS DISTINCT FROM EXCLUDED.instrument_combo)";

    /// <summary>Serialize band member stats to compact JSON for storage. Returns null for solo entries.</summary>
    private static string? SerializeBandMembers(LeaderboardEntry e)
    {
        if (e.BandMembers is not { Count: >= 2 }) return null;
        return JsonSerializer.Serialize(e.BandMembers, BandMembersJsonContext.Default.ListBandMemberStats);
    }

    public InstrumentDatabase(string instrument, NpgsqlDataSource dataSource, ILogger<InstrumentDatabase> log)
    {
        Instrument = instrument;
        _ds = dataSource;
        _log = log;
        _rankHistoryHasPrimaryKey = new Lazy<bool>(ResolveRankHistoryHasPrimaryKey);
    }

    public void EnsureSchema() { }

    // ── Shared utility methods ───────────────────────────────────────

    private static int? GetMaxObservedSeason(IReadOnlyList<LeaderboardEntry> entries)
    {
        var maxObservedSeason = 0;
        foreach (var entry in entries)
        {
            if (entry.Season > maxObservedSeason)
                maxObservedSeason = entry.Season;
        }

        return maxObservedSeason > 0 ? maxObservedSeason : null;
    }

    private int? GetCachedMaxSeason(NpgsqlConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT max_observed_season FROM {InstrumentScrapeStateTable} WHERE instrument = @instrument";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var result = cmd.ExecuteScalar();
        return result is DBNull or null ? null : Convert.ToInt32(result);
    }

    private void UpsertInstrumentScrapeState(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        int maxObservedSeason)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            $"INSERT INTO {InstrumentScrapeStateTable} (instrument, max_observed_season, updated_at) " +
            "VALUES (@instrument, @maxObservedSeason, @updatedAt) " +
            $"ON CONFLICT (instrument) DO UPDATE SET " +
            $"max_observed_season = GREATEST({InstrumentScrapeStateTable}.max_observed_season, EXCLUDED.max_observed_season), " +
            $"updated_at = CASE WHEN EXCLUDED.max_observed_season >= {InstrumentScrapeStateTable}.max_observed_season THEN EXCLUDED.updated_at ELSE {InstrumentScrapeStateTable}.updated_at END";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("maxObservedSeason", maxObservedSeason);
        cmd.Parameters.AddWithValue("updatedAt", DateTime.UtcNow);
        cmd.ExecuteNonQuery();
    }

    private int? GetCachedRankedAccountCount(NpgsqlConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT ranked_account_count FROM {AccountRankingStatsTable} WHERE instrument = @instrument";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var result = cmd.ExecuteScalar();
        return result is DBNull or null ? null : Convert.ToInt32(result);
    }

    private int CountRankedAccounts(NpgsqlConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = RankedAccountCountReadSql;
        cmd.Parameters.AddWithValue("instrument", Instrument);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private int GetRankedAccountCountWithBackfill(NpgsqlConnection conn, bool cacheRankedCount = true)
    {
        if (!cacheRankedCount)
            return CountRankedAccounts(conn);
        var cached = GetCachedRankedAccountCount(conn);
        if (cached.HasValue)
            return cached.Value;

        var total = CountRankedAccounts(conn);
        UpsertAccountRankingStats(conn, tx: null, total, DateTime.UtcNow);
        return total;
    }

    private Dictionary<string, int> GetSongCountsFromSongStats(NpgsqlConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT song_id, entry_count FROM song_stats WHERE instrument = @instrument";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            counts[reader.GetString(0)] = reader.GetInt32(1);
        return counts;
    }

    private Dictionary<string, int> GetSongCountsFromLeaderboardEntries(NpgsqlConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT song_id, COUNT(*) FROM leaderboard_entries WHERE instrument = @instrument GROUP BY song_id";
        cmd.CommandTimeout = 0;
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            counts[reader.GetString(0)] = reader.GetInt32(1);
        return counts;
    }

    private Dictionary<string, int>? TryGetCurrentProjectionSongCounts(NpgsqlConnection conn)
    {
        if (MustBypassCurrentProjection)
            return null;

        try
        {
            if (!HasAnyReadyCurrentProjectionScope(conn))
                return null;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                WITH {BuildProjectionSourceCtes(filterSong: false)}
                SELECT scope.song_id, LEAST(scope.row_count, @maxInt)::INT
                FROM {SoloCurrentProjectionScopeTable} scope
                JOIN selected_sources source
                  ON source.song_id = scope.song_id
                 AND scope.source_snapshot_id IS NOT DISTINCT FROM source.source_snapshot_id
                WHERE scope.instrument = @instrument
                  AND scope.status = 'ready'
                """;
            cmd.Parameters.AddWithValue("instrument", Instrument);
            cmd.Parameters.AddWithValue("maxInt", int.MaxValue);
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                counts[reader.GetString(0)] = reader.GetInt32(1);
            return counts.Count > 0 ? counts : null;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return null;
        }
    }

    private long? TryGetReadyCurrentProjectionRowCount(NpgsqlConnection conn, string songId)
    {
        if (MustBypassCurrentProjection)
            return null;

        try
        {
            using var cmd =
                CreateReadyCurrentProjectionRowCountCommand(
                    conn,
                    songId);
            var result = cmd.ExecuteScalar();
            return result is DBNull or null ? null : Convert.ToInt64(result);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return null;
        }
    }

    private async Task<long?>
        TryGetReadyCurrentProjectionRowCountAsync(
            NpgsqlConnection conn,
            string songId,
            CancellationToken ct)
    {
        if (MustBypassCurrentProjection)
            return null;

        try
        {
            await using var cmd =
                CreateReadyCurrentProjectionRowCountCommand(
                    conn,
                    songId);
            var result = await cmd.ExecuteScalarAsync(ct);
            return result is DBNull or null
                ? null
                : Convert.ToInt64(result);
        }
        catch (PostgresException ex)
            when (ex.SqlState ==
                  PostgresErrorCodes.UndefinedTable)
        {
            return null;
        }
    }

    private NpgsqlCommand
        CreateReadyCurrentProjectionRowCountCommand(
            NpgsqlConnection conn,
            string songId)
    {
        var cmd = conn.CreateCommand();
        var projectionGenerationGuard = UsePublishedScopeSourcesForRead
            ? $"""
                AND (
                    scope.row_count = 0
                    OR EXISTS (
                        SELECT 1
                        FROM {SoloCurrentProjectionTable} projection
                        WHERE projection.song_id = scope.song_id
                          AND projection.instrument = scope.instrument
                          AND projection.projection_generation =
                                scope.projection_generation
                    )
                )
                """
            : string.Empty;
        cmd.CommandText = $"""
            WITH {BuildProjectionSourceCtes(filterSong: true)}
            SELECT scope.row_count
            FROM {SoloCurrentProjectionScopeTable} scope
            JOIN selected_sources source
              ON source.song_id = scope.song_id
            WHERE scope.song_id = @songId
              AND scope.instrument = @instrument
              AND scope.status = 'ready'
              AND source.source_kind IN ('snapshot', 'empty')
              AND scope.source_snapshot_id IS NOT DISTINCT FROM
                    source.source_snapshot_id
              {projectionGenerationGuard}
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        return cmd;
    }

    private bool HasAnyReadyCurrentProjectionScope(NpgsqlConnection conn)
    {
        if (MustBypassCurrentProjection)
            return false;

        try
        {
            using var cmd =
                CreateAnyReadyCurrentProjectionScopeCommand(conn);
            return Convert.ToBoolean(cmd.ExecuteScalar());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return false;
        }
    }

    private async Task<bool>
        HasAnyReadyCurrentProjectionScopeAsync(
            NpgsqlConnection conn,
            CancellationToken ct)
    {
        if (MustBypassCurrentProjection)
            return false;

        try
        {
            await using var cmd =
                CreateAnyReadyCurrentProjectionScopeCommand(conn);
            return Convert.ToBoolean(
                await cmd.ExecuteScalarAsync(ct));
        }
        catch (PostgresException ex)
            when (ex.SqlState ==
                  PostgresErrorCodes.UndefinedTable)
        {
            return false;
        }
    }

    private bool HasAnyMatchingReadyCurrentProjectionScope(
        NpgsqlConnection conn,
        string? songId = null)
    {
        if (MustBypassCurrentProjection)
            return false;

        try
        {
            using var cmd =
                CreateAnyMatchingReadyCurrentProjectionScopeCommand(
                    conn,
                    songId);
            return Convert.ToBoolean(cmd.ExecuteScalar());
        }
        catch (PostgresException ex)
            when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return false;
        }
    }

    private async Task<bool>
        HasAnyMatchingReadyCurrentProjectionScopeAsync(
            NpgsqlConnection conn,
            string? songId,
            CancellationToken ct)
    {
        if (MustBypassCurrentProjection)
            return false;

        try
        {
            await using var cmd =
                CreateAnyMatchingReadyCurrentProjectionScopeCommand(
                    conn,
                    songId);
            return Convert.ToBoolean(
                await cmd.ExecuteScalarAsync(ct));
        }
        catch (PostgresException ex)
            when (ex.SqlState ==
                  PostgresErrorCodes.UndefinedTable)
        {
            return false;
        }
    }

    private NpgsqlCommand
        CreateAnyMatchingReadyCurrentProjectionScopeCommand(
            NpgsqlConnection conn,
            string? songId)
    {
        var cmd = conn.CreateCommand();
        var projectionGenerationGuard = UsePublishedScopeSourcesForRead
            ? $"""
                AND (
                    scope.row_count = 0
                    OR EXISTS (
                        SELECT 1
                        FROM {SoloCurrentProjectionTable} projection
                        WHERE projection.song_id = scope.song_id
                          AND projection.instrument = scope.instrument
                          AND projection.projection_generation =
                                scope.projection_generation
                    )
                )
                """
            : string.Empty;
        cmd.CommandText = $"""
            WITH {BuildProjectionSourceCtes(
                filterSong: songId is not null)}
            SELECT EXISTS (
                SELECT 1
                FROM selected_sources source
                JOIN {SoloCurrentProjectionScopeTable} scope
                  ON scope.song_id = source.song_id
                 AND scope.instrument = @instrument
                 AND scope.status = 'ready'
                 AND scope.source_snapshot_id IS NOT DISTINCT FROM
                        source.source_snapshot_id
                {projectionGenerationGuard}
            )
            """;
        cmd.Parameters.AddWithValue("instrument", Instrument);
        if (songId is not null)
            cmd.Parameters.AddWithValue("songId", songId);
        return cmd;
    }

    private NpgsqlCommand
        CreateAnyReadyCurrentProjectionScopeCommand(
            NpgsqlConnection conn)
    {
        var cmd = conn.CreateCommand();
        var projectionGenerationGuard = UsePublishedScopeSourcesForRead
            ? $"""
                OR (
                    scope.row_count > 0
                    AND NOT EXISTS (
                        SELECT 1
                        FROM {SoloCurrentProjectionTable} projection
                        WHERE projection.song_id = scope.song_id
                          AND projection.instrument = scope.instrument
                          AND projection.projection_generation =
                                scope.projection_generation
                    )
                )
                """
            : string.Empty;
        cmd.CommandText = $"""
            WITH {BuildProjectionSourceCtes(filterSong: false)}
            SELECT EXISTS (
                SELECT 1
                FROM selected_sources
            )
            AND NOT EXISTS (
                SELECT 1
                FROM selected_sources source
                LEFT JOIN {SoloCurrentProjectionScopeTable} scope
                  ON scope.song_id = source.song_id
                 AND scope.instrument = @instrument
                WHERE (
                      scope.song_id IS NULL
                      OR scope.status <> 'ready'
                      OR scope.source_snapshot_id IS DISTINCT FROM
                            source.source_snapshot_id
                      {projectionGenerationGuard}
                  )
            )
            """;
        cmd.Parameters.AddWithValue("instrument", Instrument);
        return cmd;
    }

    private bool AllRequestedScopesReady(NpgsqlConnection conn, IReadOnlyCollection<string> songIds)
    {
        if (MustBypassCurrentProjection)
            return false;

        var distinctSongIds = songIds
            .Where(static songId => !string.IsNullOrWhiteSpace(songId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (distinctSongIds.Length == 0)
            return false;

        try
        {
            using var cmd = conn.CreateCommand();
            var projectionGenerationGuard = UsePublishedScopeSourcesForRead
                ? $"""
                    AND (
                        scope.row_count = 0
                        OR EXISTS (
                            SELECT 1
                            FROM {SoloCurrentProjectionTable} projection
                            WHERE projection.song_id = scope.song_id
                              AND projection.instrument = scope.instrument
                              AND projection.projection_generation = scope.projection_generation
                        )
                    )
                    """
                : string.Empty;
            cmd.CommandText = $"""
                        WITH requested AS (
                                        SELECT unnest(@songIds::text[]) AS song_id
                        ), {BuildProjectionSourceCtes(filterSong: false)}
                                SELECT COUNT(*)
                                FROM requested
                                JOIN selected_sources source
                                    ON source.song_id = requested.song_id
                                JOIN {SoloCurrentProjectionScopeTable} scope
                                    ON scope.song_id = requested.song_id
                                 AND scope.instrument = @instrument
                                WHERE scope.status = 'ready'
                                    AND source.source_kind IN ('snapshot', 'empty')
                                    AND scope.source_snapshot_id IS NOT DISTINCT FROM source.source_snapshot_id
                                    {projectionGenerationGuard}
                """;
            cmd.Parameters.AddWithValue("instrument", Instrument);
            cmd.Parameters.AddWithValue("songIds", distinctSongIds);
            return Convert.ToInt32(cmd.ExecuteScalar()) == distinctSongIds.Length;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return false;
        }
    }

    private void UpsertAccountRankingStats(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        int rankedAccountCount,
        DateTime computedAt)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            $"INSERT INTO {AccountRankingStatsTable} (instrument, ranked_account_count, computed_at) " +
            "VALUES (@instrument, @rankedAccountCount, @computedAt) " +
            "ON CONFLICT (instrument) DO UPDATE SET " +
            "ranked_account_count = EXCLUDED.ranked_account_count, " +
            "computed_at = EXCLUDED.computed_at";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("rankedAccountCount", rankedAccountCount);
        cmd.Parameters.AddWithValue("computedAt", computedAt);
        cmd.ExecuteNonQuery();
    }

    private void UpsertRankHistorySnapshotStats(NpgsqlConnection conn, NpgsqlTransaction tx, DateOnly snapshotDate)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $@"
            INSERT INTO {RankHistorySnapshotStatsTable} (
                instrument, snapshot_date, snapshot_taken_at, total_charted_songs, ranked_account_count)
            SELECT
                @instrument,
                @snapshotDate,
                COALESCE(MAX(ars.computed_at), MAX(ar.computed_at)) AS snapshot_taken_at,
                MAX(ar.total_charted_songs) AS total_charted_songs,
                COALESCE(MAX(ars.ranked_account_count), COUNT(ar.account_id)::INTEGER) AS ranked_account_count
            FROM account_rankings ar
            LEFT JOIN {AccountRankingStatsTable} ars ON ars.instrument = ar.instrument
            WHERE ar.instrument = @instrument
            HAVING COUNT(ar.account_id) > 0
            ON CONFLICT (instrument, snapshot_date) DO UPDATE SET
                snapshot_taken_at = EXCLUDED.snapshot_taken_at,
                total_charted_songs = EXCLUDED.total_charted_songs,
                ranked_account_count = EXCLUDED.ranked_account_count";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("snapshotDate", snapshotDate);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Maps a rank method name to the corresponding SQL column in <c>account_rankings</c>.
    /// Uses a whitelist to prevent SQL injection.
    /// </summary>
    internal static string MapRankColumn(string rankBy) => rankBy.ToLowerInvariant() switch
    {
        "totalscore" => "TotalScoreRank",
        "adjusted" => "AdjustedSkillRank",
        "weighted" => "WeightedRank",
        "fcrate" => "FcRateRank",
        "maxscore" => "MaxScorePercentRank",
        _ => "TotalScoreRank",
    };

    /// <summary>
    /// Extracts the rank value from an <see cref="AccountRankingDto"/> for the given metric,
    /// matching the column used by <see cref="MapRankColumn"/>.
    /// </summary>
    internal static int GetRankValue(AccountRankingDto dto, string rankBy) => rankBy.ToLowerInvariant() switch
    {
        "totalscore" => dto.TotalScoreRank,
        "adjusted" => dto.AdjustedSkillRank,
        "weighted" => dto.WeightedRank,
        "fcrate" => dto.FcRateRank,
        "maxscore" => dto.MaxScorePercentRank,
        _ => dto.TotalScoreRank,
    };

    // ── Leaderboard entries ──────────────────────────────────────────

    public int UpsertEntries(string songId, IReadOnlyList<LeaderboardEntry> entries)
    {
        if (entries.Count == 0) return 0;
        if (ShouldWriteOverlayOnly(entries))
            return UpsertOverlayEntriesOnly(songId, entries);

        return entries.Count > BulkThreshold
            ? UpsertEntriesBulk(songId, entries)
            : UpsertEntriesLoop(songId, entries);
    }

    /// <summary>
    /// Upsert entries using an externally managed connection and transaction.
    /// Used by the pipelined writer to batch multiple songs into one PG transaction,
    /// amortizing commit overhead.
    /// </summary>
    public int UpsertEntries(string songId, IReadOnlyList<LeaderboardEntry> entries,
                             NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        if (entries.Count == 0) return 0;
        if (ShouldWriteOverlayOnly(entries))
            return UpsertOverlayEntriesOnly(songId, entries, conn, tx);

        return entries.Count > BulkThreshold
            ? UpsertEntriesBulk(songId, entries, conn, tx)
            : UpsertEntriesLoop(songId, entries, conn, tx);
    }

    private int UpsertOverlayEntriesOnly(string songId, IReadOnlyList<LeaderboardEntry> entries)
    {
        using var conn = _ds.OpenConnection();
        using var tx = conn.BeginTransaction();
        var affected = UpsertOverlayEntriesOnly(songId, entries, conn, tx);
        tx.Commit();
        return affected;
    }

    private bool ShouldWriteOverlayOnly(IReadOnlyList<LeaderboardEntry> entries)
    {
        if (WriteLegacyLiveLeaderboardSupplementalRows
            || entries.Any(static entry => IsScrapeSource(entry.Source)))
        {
            return false;
        }

        var unsupportedSource = entries
            .Select(static entry => entry.Source)
            .FirstOrDefault(static source => !TryGetOverlayMetadata(source, out _, out _));
        if (unsupportedSource is not null)
        {
            throw new InvalidOperationException(
                $"Cannot disable legacy supplemental writes for unsupported source '{unsupportedSource}'.");
        }

        return true;
    }

    private int UpsertOverlayEntriesOnly(
        string songId,
        IReadOnlyList<LeaderboardEntry> entries,
        NpgsqlConnection conn,
        NpgsqlTransaction tx)
    {
        var now = DateTime.UtcNow;
        var affected = SyncOverlayEntries(songId, entries, now, conn, tx);
        SyncBandContextEntries(songId, entries, now, conn, tx);
        var maxObservedSeason = GetMaxObservedSeason(entries);
        if (maxObservedSeason.HasValue)
            UpsertInstrumentScrapeState(conn, tx, maxObservedSeason.Value);
        return affected;
    }

    /// <summary>
    /// COPY binary into an unlogged temp table, then INSERT … SELECT … ON CONFLICT
    /// to merge into the real table in a single statement. 10-50x faster than the
    /// loop path for large batches.
    /// </summary>
    private int UpsertEntriesBulk(string songId, IReadOnlyList<LeaderboardEntry> entries)
    {
        var now = DateTime.UtcNow;
        using var conn = _ds.OpenConnection();
        using var tx = conn.BeginTransaction();

        // Disable synchronous WAL flush for this transaction — scrape data is
        // re-scrape-able so we trade crash-safety for ~5-10x commit throughput.
        using (var sc = conn.CreateCommand()) { sc.Transaction = tx; sc.CommandText = "SET LOCAL synchronous_commit = off"; sc.ExecuteNonQuery(); }

        // 1. Create unlogged temp table (dropped at transaction end)
        using (var c = conn.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText =
                "CREATE TEMP TABLE _le_staging (" +
                "song_id TEXT, instrument TEXT, account_id TEXT, score INTEGER, accuracy INTEGER, " +
                "is_full_combo BOOLEAN, stars INTEGER, season INTEGER, difficulty INTEGER, " +
                "percentile DOUBLE PRECISION, rank INTEGER, end_time TEXT, api_rank INTEGER, " +
                "source TEXT, band_members_json JSONB, band_score INTEGER, base_score INTEGER, " +
                "instrument_bonus INTEGER, overdrive_bonus INTEGER, instrument_combo TEXT, ts TIMESTAMPTZ" +
                ") ON COMMIT DROP";
            c.ExecuteNonQuery();
        }

        // 2. COPY binary into staging
        using (var writer = conn.BeginBinaryImport(
            "COPY _le_staging (song_id, instrument, account_id, score, accuracy, is_full_combo, " +
            "stars, season, difficulty, percentile, rank, end_time, api_rank, source, " +
            "band_members_json, band_score, base_score, instrument_bonus, overdrive_bonus, instrument_combo, ts) FROM STDIN (FORMAT BINARY)"))
        {
            foreach (var e in entries)
            {
                writer.StartRow();
                writer.Write(songId, NpgsqlDbType.Text);
                writer.Write(Instrument, NpgsqlDbType.Text);
                writer.Write(e.AccountId, NpgsqlDbType.Text);
                writer.Write(e.Score, NpgsqlDbType.Integer);
                writer.Write(e.Accuracy, NpgsqlDbType.Integer);
                writer.Write(e.IsFullCombo, NpgsqlDbType.Boolean);
                writer.Write(e.Stars, NpgsqlDbType.Integer);
                writer.Write(e.Season, NpgsqlDbType.Integer);
                writer.Write(e.Difficulty, NpgsqlDbType.Integer);
                writer.Write(e.Percentile, NpgsqlDbType.Double);
                writer.Write(e.Rank, NpgsqlDbType.Integer);
                if (e.EndTime is not null) writer.Write(e.EndTime, NpgsqlDbType.Text);
                else writer.WriteNull();
                if (e.ApiRank > 0) writer.Write(e.ApiRank, NpgsqlDbType.Integer);
                else writer.WriteNull();
                writer.Write(e.Source ?? "scrape", NpgsqlDbType.Text);
                var bandJson = SerializeBandMembers(e);
                if (bandJson is not null) writer.Write(bandJson, NpgsqlDbType.Jsonb);
                else writer.WriteNull();
                if (e.BandScore.HasValue) writer.Write(e.BandScore.Value, NpgsqlDbType.Integer);
                else writer.WriteNull();
                if (e.BaseScore.HasValue) writer.Write(e.BaseScore.Value, NpgsqlDbType.Integer);
                else writer.WriteNull();
                if (e.InstrumentBonus.HasValue) writer.Write(e.InstrumentBonus.Value, NpgsqlDbType.Integer);
                else writer.WriteNull();
                if (e.OverdriveBonus.HasValue) writer.Write(e.OverdriveBonus.Value, NpgsqlDbType.Integer);
                else writer.WriteNull();
                if (e.InstrumentCombo is not null) writer.Write(e.InstrumentCombo, NpgsqlDbType.Text);
                else writer.WriteNull();
                writer.Write(now, NpgsqlDbType.TimestampTz);
            }
            writer.Complete();
        }

        // 3. Merge from staging into real table
        int affected;
        using (var c = conn.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText =
                "INSERT INTO leaderboard_entries (song_id, instrument, account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, rank, end_time, api_rank, source, band_members_json, band_score, base_score, instrument_bonus, overdrive_bonus, instrument_combo, first_seen_at, last_updated_at) " +
                "SELECT DISTINCT ON (song_id, instrument, account_id) song_id, instrument, account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, rank, end_time, api_rank, source, band_members_json, band_score, base_score, instrument_bonus, overdrive_bonus, instrument_combo, ts, ts FROM _le_staging " +
                "ORDER BY song_id, instrument, account_id, score DESC " +
                "ON CONFLICT(song_id, instrument, account_id) DO UPDATE SET " +
                "score = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.score ELSE leaderboard_entries.score END, " +
                "accuracy = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.accuracy ELSE leaderboard_entries.accuracy END, " +
                "is_full_combo = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.is_full_combo ELSE leaderboard_entries.is_full_combo END, " +
                "stars = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.stars ELSE leaderboard_entries.stars END, " +
                "season = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.season ELSE leaderboard_entries.season END, " +
                "difficulty = CASE WHEN EXCLUDED.difficulty >= 0 AND leaderboard_entries.difficulty < 0 THEN EXCLUDED.difficulty WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.difficulty ELSE leaderboard_entries.difficulty END, " +
                "percentile = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.percentile WHEN EXCLUDED.percentile > 0 AND leaderboard_entries.percentile <= 0 THEN EXCLUDED.percentile ELSE leaderboard_entries.percentile END, " +
                "rank = CASE WHEN EXCLUDED.rank > 0 THEN EXCLUDED.rank ELSE leaderboard_entries.rank END, " +
                "api_rank = CASE WHEN EXCLUDED.api_rank > 0 THEN EXCLUDED.api_rank ELSE leaderboard_entries.api_rank END, " +
                "source = CASE WHEN leaderboard_entries.source = 'scrape' THEN 'scrape' WHEN EXCLUDED.source = 'scrape' THEN 'scrape' WHEN leaderboard_entries.source = 'backfill' THEN 'backfill' WHEN EXCLUDED.source = 'backfill' THEN 'backfill' ELSE EXCLUDED.source END, " +
                "end_time = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.end_time ELSE leaderboard_entries.end_time END, " +
                "band_members_json = COALESCE(EXCLUDED.band_members_json, leaderboard_entries.band_members_json), " +
                "band_score = COALESCE(EXCLUDED.band_score, leaderboard_entries.band_score), " +
                "base_score = COALESCE(EXCLUDED.base_score, leaderboard_entries.base_score), " +
                "instrument_bonus = COALESCE(EXCLUDED.instrument_bonus, leaderboard_entries.instrument_bonus), " +
                "overdrive_bonus = COALESCE(EXCLUDED.overdrive_bonus, leaderboard_entries.overdrive_bonus), " +
                "instrument_combo = COALESCE(EXCLUDED.instrument_combo, leaderboard_entries.instrument_combo), " +
                "last_updated_at = EXCLUDED.last_updated_at" +
                LeaderboardEntryConflictUpdateWhere;
            affected = c.ExecuteNonQuery();
        }

        var maxObservedSeason = GetMaxObservedSeason(entries);
        if (maxObservedSeason.HasValue)
            UpsertInstrumentScrapeState(conn, tx, maxObservedSeason.Value);

        SyncOverlayEntries(songId, entries, now, conn, tx);
        SyncBandContextEntries(songId, entries, now, conn, tx);

        tx.Commit();
        return affected;
    }

    /// <summary>Bulk upsert using an externally managed connection/transaction (for batched commits).</summary>
    private int UpsertEntriesBulk(string songId, IReadOnlyList<LeaderboardEntry> entries,
                                   NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        var now = DateTime.UtcNow;

        // Drop any leftover staging table from a previous song in this batch,
        // then recreate. Cannot use ON COMMIT DROP here because the transaction
        // spans multiple songs.
        using (var c = conn.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = "DROP TABLE IF EXISTS _le_staging";
            c.ExecuteNonQuery();
        }
        using (var c = conn.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText =
                "CREATE TEMP TABLE _le_staging (" +
                "song_id TEXT, instrument TEXT, account_id TEXT, score INTEGER, accuracy INTEGER, " +
                "is_full_combo BOOLEAN, stars INTEGER, season INTEGER, difficulty INTEGER, " +
                "percentile DOUBLE PRECISION, rank INTEGER, end_time TEXT, api_rank INTEGER, " +
                "source TEXT, band_members_json JSONB, band_score INTEGER, base_score INTEGER, " +
                "instrument_bonus INTEGER, overdrive_bonus INTEGER, instrument_combo TEXT, ts TIMESTAMPTZ" +
                ")";
            c.ExecuteNonQuery();
        }

        using (var writer = conn.BeginBinaryImport(
            "COPY _le_staging (song_id, instrument, account_id, score, accuracy, is_full_combo, " +
            "stars, season, difficulty, percentile, rank, end_time, api_rank, source, " +
            "band_members_json, band_score, base_score, instrument_bonus, overdrive_bonus, instrument_combo, ts) FROM STDIN (FORMAT BINARY)"))
        {
            foreach (var e in entries)
            {
                writer.StartRow();
                writer.Write(songId, NpgsqlDbType.Text);
                writer.Write(Instrument, NpgsqlDbType.Text);
                writer.Write(e.AccountId, NpgsqlDbType.Text);
                writer.Write(e.Score, NpgsqlDbType.Integer);
                writer.Write(e.Accuracy, NpgsqlDbType.Integer);
                writer.Write(e.IsFullCombo, NpgsqlDbType.Boolean);
                writer.Write(e.Stars, NpgsqlDbType.Integer);
                writer.Write(e.Season, NpgsqlDbType.Integer);
                writer.Write(e.Difficulty, NpgsqlDbType.Integer);
                writer.Write(e.Percentile, NpgsqlDbType.Double);
                writer.Write(e.Rank, NpgsqlDbType.Integer);
                if (e.EndTime is not null) writer.Write(e.EndTime, NpgsqlDbType.Text);
                else writer.WriteNull();
                if (e.ApiRank > 0) writer.Write(e.ApiRank, NpgsqlDbType.Integer);
                else writer.WriteNull();
                writer.Write(e.Source ?? "scrape", NpgsqlDbType.Text);
                var bandJson = SerializeBandMembers(e);
                if (bandJson is not null) writer.Write(bandJson, NpgsqlDbType.Jsonb);
                else writer.WriteNull();
                if (e.BandScore.HasValue) writer.Write(e.BandScore.Value, NpgsqlDbType.Integer);
                else writer.WriteNull();
                if (e.BaseScore.HasValue) writer.Write(e.BaseScore.Value, NpgsqlDbType.Integer);
                else writer.WriteNull();
                if (e.InstrumentBonus.HasValue) writer.Write(e.InstrumentBonus.Value, NpgsqlDbType.Integer);
                else writer.WriteNull();
                if (e.OverdriveBonus.HasValue) writer.Write(e.OverdriveBonus.Value, NpgsqlDbType.Integer);
                else writer.WriteNull();
                if (e.InstrumentCombo is not null) writer.Write(e.InstrumentCombo, NpgsqlDbType.Text);
                else writer.WriteNull();
                writer.Write(now, NpgsqlDbType.TimestampTz);
            }
            writer.Complete();
        }

        int affected;
        using (var c = conn.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText =
                "INSERT INTO leaderboard_entries (song_id, instrument, account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, rank, end_time, api_rank, source, band_members_json, band_score, base_score, instrument_bonus, overdrive_bonus, instrument_combo, first_seen_at, last_updated_at) " +
                "SELECT DISTINCT ON (song_id, instrument, account_id) song_id, instrument, account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, rank, end_time, api_rank, source, band_members_json, band_score, base_score, instrument_bonus, overdrive_bonus, instrument_combo, ts, ts FROM _le_staging " +
                "ORDER BY song_id, instrument, account_id, score DESC " +
                "ON CONFLICT(song_id, instrument, account_id) DO UPDATE SET " +
                "score = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.score ELSE leaderboard_entries.score END, " +
                "accuracy = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.accuracy ELSE leaderboard_entries.accuracy END, " +
                "is_full_combo = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.is_full_combo ELSE leaderboard_entries.is_full_combo END, " +
                "stars = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.stars ELSE leaderboard_entries.stars END, " +
                "season = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.season ELSE leaderboard_entries.season END, " +
                "difficulty = CASE WHEN EXCLUDED.difficulty >= 0 AND leaderboard_entries.difficulty < 0 THEN EXCLUDED.difficulty WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.difficulty ELSE leaderboard_entries.difficulty END, " +
                "percentile = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.percentile WHEN EXCLUDED.percentile > 0 AND leaderboard_entries.percentile <= 0 THEN EXCLUDED.percentile ELSE leaderboard_entries.percentile END, " +
                "rank = CASE WHEN EXCLUDED.rank > 0 THEN EXCLUDED.rank ELSE leaderboard_entries.rank END, " +
                "api_rank = CASE WHEN EXCLUDED.api_rank > 0 THEN EXCLUDED.api_rank ELSE leaderboard_entries.api_rank END, " +
                "source = CASE WHEN leaderboard_entries.source = 'scrape' THEN 'scrape' WHEN EXCLUDED.source = 'scrape' THEN 'scrape' WHEN leaderboard_entries.source = 'backfill' THEN 'backfill' WHEN EXCLUDED.source = 'backfill' THEN 'backfill' ELSE EXCLUDED.source END, " +
                "end_time = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.end_time ELSE leaderboard_entries.end_time END, " +
                "band_members_json = COALESCE(EXCLUDED.band_members_json, leaderboard_entries.band_members_json), " +
                "band_score = COALESCE(EXCLUDED.band_score, leaderboard_entries.band_score), " +
                "base_score = COALESCE(EXCLUDED.base_score, leaderboard_entries.base_score), " +
                "instrument_bonus = COALESCE(EXCLUDED.instrument_bonus, leaderboard_entries.instrument_bonus), " +
                "overdrive_bonus = COALESCE(EXCLUDED.overdrive_bonus, leaderboard_entries.overdrive_bonus), " +
                "instrument_combo = COALESCE(EXCLUDED.instrument_combo, leaderboard_entries.instrument_combo), " +
                "last_updated_at = EXCLUDED.last_updated_at" +
                LeaderboardEntryConflictUpdateWhere;
            affected = c.ExecuteNonQuery();
        }

        // Clean up staging table for the next song in this batch
        using (var c = conn.CreateCommand()) { c.Transaction = tx; c.CommandText = "DROP TABLE IF EXISTS _le_staging"; c.ExecuteNonQuery(); }

        var maxObservedSeason = GetMaxObservedSeason(entries);
        if (maxObservedSeason.HasValue)
            UpsertInstrumentScrapeState(conn, tx, maxObservedSeason.Value);

        SyncOverlayEntries(songId, entries, now, conn, tx);
        SyncBandContextEntries(songId, entries, now, conn, tx);

        return affected;
    }

    /// <summary>Loop upsert using an externally managed connection/transaction (for batched commits).</summary>
    private int UpsertEntriesLoop(string songId, IReadOnlyList<LeaderboardEntry> entries,
                                   NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        var now = DateTime.UtcNow;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO leaderboard_entries (song_id, instrument, account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, rank, end_time, api_rank, source, band_members_json, band_score, base_score, instrument_bonus, overdrive_bonus, instrument_combo, first_seen_at, last_updated_at) " +
            "VALUES (@songId, @instrument, @accountId, @score, @accuracy, @fc, @stars, @season, @difficulty, @pct, @rank, @endTime, @apiRank, @source, @bandJson, @bandScore, @baseScore, @instrBonus, @odBonus, @instrCombo, @now, @now) " +
            "ON CONFLICT(song_id, instrument, account_id) DO UPDATE SET " +
            "score = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.score ELSE leaderboard_entries.score END, " +
            "accuracy = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.accuracy ELSE leaderboard_entries.accuracy END, " +
            "is_full_combo = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.is_full_combo ELSE leaderboard_entries.is_full_combo END, " +
            "stars = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.stars ELSE leaderboard_entries.stars END, " +
            "season = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.season ELSE leaderboard_entries.season END, " +
            "difficulty = CASE WHEN EXCLUDED.difficulty >= 0 AND leaderboard_entries.difficulty < 0 THEN EXCLUDED.difficulty WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.difficulty ELSE leaderboard_entries.difficulty END, " +
            "percentile = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.percentile WHEN EXCLUDED.percentile > 0 AND leaderboard_entries.percentile <= 0 THEN EXCLUDED.percentile ELSE leaderboard_entries.percentile END, " +
            "rank = CASE WHEN EXCLUDED.rank > 0 THEN EXCLUDED.rank ELSE leaderboard_entries.rank END, " +
            "api_rank = CASE WHEN EXCLUDED.api_rank > 0 THEN EXCLUDED.api_rank ELSE leaderboard_entries.api_rank END, " +
            "source = CASE WHEN leaderboard_entries.source = 'scrape' THEN 'scrape' WHEN EXCLUDED.source = 'scrape' THEN 'scrape' WHEN leaderboard_entries.source = 'backfill' THEN 'backfill' WHEN EXCLUDED.source = 'backfill' THEN 'backfill' ELSE EXCLUDED.source END, " +
            "end_time = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.end_time ELSE leaderboard_entries.end_time END, " +
            "band_members_json = COALESCE(EXCLUDED.band_members_json, leaderboard_entries.band_members_json), " +
            "band_score = COALESCE(EXCLUDED.band_score, leaderboard_entries.band_score), " +
            "base_score = COALESCE(EXCLUDED.base_score, leaderboard_entries.base_score), " +
            "instrument_bonus = COALESCE(EXCLUDED.instrument_bonus, leaderboard_entries.instrument_bonus), " +
            "overdrive_bonus = COALESCE(EXCLUDED.overdrive_bonus, leaderboard_entries.overdrive_bonus), " +
            "instrument_combo = COALESCE(EXCLUDED.instrument_combo, leaderboard_entries.instrument_combo), " +
            "last_updated_at = EXCLUDED.last_updated_at" +
            LeaderboardEntryConflictUpdateWhere;
        var pSongId = cmd.Parameters.Add("songId", NpgsqlTypes.NpgsqlDbType.Text);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var pAccountId = cmd.Parameters.Add("accountId", NpgsqlTypes.NpgsqlDbType.Text);
        var pScore = cmd.Parameters.Add("score", NpgsqlTypes.NpgsqlDbType.Integer);
        var pAccuracy = cmd.Parameters.Add("accuracy", NpgsqlTypes.NpgsqlDbType.Integer);
        var pFc = cmd.Parameters.Add("fc", NpgsqlTypes.NpgsqlDbType.Boolean);
        var pStars = cmd.Parameters.Add("stars", NpgsqlTypes.NpgsqlDbType.Integer);
        var pSeason = cmd.Parameters.Add("season", NpgsqlTypes.NpgsqlDbType.Integer);
        var pDifficulty = cmd.Parameters.Add("difficulty", NpgsqlTypes.NpgsqlDbType.Integer);
        var pPct = cmd.Parameters.Add("pct", NpgsqlTypes.NpgsqlDbType.Double);
        var pRank = cmd.Parameters.Add("rank", NpgsqlTypes.NpgsqlDbType.Integer);
        var pEndTime = cmd.Parameters.Add("endTime", NpgsqlTypes.NpgsqlDbType.Text);
        var pApiRank = cmd.Parameters.Add("apiRank", NpgsqlTypes.NpgsqlDbType.Integer);
        var pSource = cmd.Parameters.Add("source", NpgsqlTypes.NpgsqlDbType.Text);
        var pBandJson = cmd.Parameters.Add("bandJson", NpgsqlTypes.NpgsqlDbType.Jsonb);
        var pBandScore = cmd.Parameters.Add("bandScore", NpgsqlTypes.NpgsqlDbType.Integer);
        var pBaseScore = cmd.Parameters.Add("baseScore", NpgsqlTypes.NpgsqlDbType.Integer);
        var pInstrBonus = cmd.Parameters.Add("instrBonus", NpgsqlTypes.NpgsqlDbType.Integer);
        var pOdBonus = cmd.Parameters.Add("odBonus", NpgsqlTypes.NpgsqlDbType.Integer);
        var pInstrCombo = cmd.Parameters.Add("instrCombo", NpgsqlTypes.NpgsqlDbType.Text);
        var pNow = cmd.Parameters.Add("now", NpgsqlTypes.NpgsqlDbType.TimestampTz);
        cmd.Prepare();
        int affected = 0;
        foreach (var entry in entries)
        {
            pSongId.Value = songId; pAccountId.Value = entry.AccountId; pScore.Value = entry.Score;
            pAccuracy.Value = entry.Accuracy; pFc.Value = entry.IsFullCombo;
            pStars.Value = entry.Stars; pSeason.Value = entry.Season; pDifficulty.Value = entry.Difficulty;
            pPct.Value = entry.Percentile; pRank.Value = entry.Rank;
            pEndTime.Value = (object?)entry.EndTime ?? DBNull.Value;
            pApiRank.Value = entry.ApiRank > 0 ? entry.ApiRank : DBNull.Value;
            pSource.Value = entry.Source ?? "scrape"; pNow.Value = now;
            var bandJson = SerializeBandMembers(entry);
            pBandJson.Value = (object?)bandJson ?? DBNull.Value;
            pBandScore.Value = entry.BandScore.HasValue ? entry.BandScore.Value : DBNull.Value;
            pBaseScore.Value = entry.BaseScore.HasValue ? entry.BaseScore.Value : DBNull.Value;
            pInstrBonus.Value = entry.InstrumentBonus.HasValue ? entry.InstrumentBonus.Value : DBNull.Value;
            pOdBonus.Value = entry.OverdriveBonus.HasValue ? entry.OverdriveBonus.Value : DBNull.Value;
            pInstrCombo.Value = (object?)entry.InstrumentCombo ?? DBNull.Value;
            affected += cmd.ExecuteNonQuery();
        }

        var maxObservedSeason = GetMaxObservedSeason(entries);
        if (maxObservedSeason.HasValue)
            UpsertInstrumentScrapeState(conn, tx, maxObservedSeason.Value);

        SyncOverlayEntries(songId, entries, now, conn, tx);
        SyncBandContextEntries(songId, entries, now, conn, tx);

        return affected;
    }

    /// <summary>Prepared-statement loop for small batches (&le; <see cref="BulkThreshold"/>).</summary>
    private int UpsertEntriesLoop(string songId, IReadOnlyList<LeaderboardEntry> entries)
    {
        var now = DateTime.UtcNow;
        using var conn = _ds.OpenConnection();
        using var tx = conn.BeginTransaction();

        // Disable synchronous WAL flush — same rationale as UpsertEntriesBulk.
        using (var sc = conn.CreateCommand()) { sc.Transaction = tx; sc.CommandText = "SET LOCAL synchronous_commit = off"; sc.ExecuteNonQuery(); }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO leaderboard_entries (song_id, instrument, account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, rank, end_time, api_rank, source, band_members_json, band_score, base_score, instrument_bonus, overdrive_bonus, instrument_combo, first_seen_at, last_updated_at) " +
            "VALUES (@songId, @instrument, @accountId, @score, @accuracy, @fc, @stars, @season, @difficulty, @pct, @rank, @endTime, @apiRank, @source, @bandJson, @bandScore, @baseScore, @instrBonus, @odBonus, @instrCombo, @now, @now) " +
            "ON CONFLICT(song_id, instrument, account_id) DO UPDATE SET " +
            "score = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.score ELSE leaderboard_entries.score END, " +
            "accuracy = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.accuracy ELSE leaderboard_entries.accuracy END, " +
            "is_full_combo = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.is_full_combo ELSE leaderboard_entries.is_full_combo END, " +
            "stars = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.stars ELSE leaderboard_entries.stars END, " +
            "season = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.season ELSE leaderboard_entries.season END, " +
            "difficulty = CASE WHEN EXCLUDED.difficulty >= 0 AND leaderboard_entries.difficulty < 0 THEN EXCLUDED.difficulty WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.difficulty ELSE leaderboard_entries.difficulty END, " +
            "percentile = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.percentile WHEN EXCLUDED.percentile > 0 AND leaderboard_entries.percentile <= 0 THEN EXCLUDED.percentile ELSE leaderboard_entries.percentile END, " +
            "rank = CASE WHEN EXCLUDED.rank > 0 THEN EXCLUDED.rank ELSE leaderboard_entries.rank END, " +
            "api_rank = CASE WHEN EXCLUDED.api_rank > 0 THEN EXCLUDED.api_rank ELSE leaderboard_entries.api_rank END, " +
            "source = CASE WHEN leaderboard_entries.source = 'scrape' THEN 'scrape' WHEN EXCLUDED.source = 'scrape' THEN 'scrape' WHEN leaderboard_entries.source = 'backfill' THEN 'backfill' WHEN EXCLUDED.source = 'backfill' THEN 'backfill' ELSE EXCLUDED.source END, " +
            "end_time = CASE WHEN EXCLUDED.score != leaderboard_entries.score THEN EXCLUDED.end_time ELSE leaderboard_entries.end_time END, " +
            "band_members_json = COALESCE(EXCLUDED.band_members_json, leaderboard_entries.band_members_json), " +
            "band_score = COALESCE(EXCLUDED.band_score, leaderboard_entries.band_score), " +
            "base_score = COALESCE(EXCLUDED.base_score, leaderboard_entries.base_score), " +
            "instrument_bonus = COALESCE(EXCLUDED.instrument_bonus, leaderboard_entries.instrument_bonus), " +
            "overdrive_bonus = COALESCE(EXCLUDED.overdrive_bonus, leaderboard_entries.overdrive_bonus), " +
            "instrument_combo = COALESCE(EXCLUDED.instrument_combo, leaderboard_entries.instrument_combo), " +
            "last_updated_at = EXCLUDED.last_updated_at" +
            LeaderboardEntryConflictUpdateWhere;
        var pSongId = cmd.Parameters.Add("songId", NpgsqlTypes.NpgsqlDbType.Text);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var pAccountId = cmd.Parameters.Add("accountId", NpgsqlTypes.NpgsqlDbType.Text);
        var pScore = cmd.Parameters.Add("score", NpgsqlTypes.NpgsqlDbType.Integer);
        var pAccuracy = cmd.Parameters.Add("accuracy", NpgsqlTypes.NpgsqlDbType.Integer);
        var pFc = cmd.Parameters.Add("fc", NpgsqlTypes.NpgsqlDbType.Boolean);
        var pStars = cmd.Parameters.Add("stars", NpgsqlTypes.NpgsqlDbType.Integer);
        var pSeason = cmd.Parameters.Add("season", NpgsqlTypes.NpgsqlDbType.Integer);
        var pDifficulty = cmd.Parameters.Add("difficulty", NpgsqlTypes.NpgsqlDbType.Integer);
        var pPct = cmd.Parameters.Add("pct", NpgsqlTypes.NpgsqlDbType.Double);
        var pRank = cmd.Parameters.Add("rank", NpgsqlTypes.NpgsqlDbType.Integer);
        var pEndTime = cmd.Parameters.Add("endTime", NpgsqlTypes.NpgsqlDbType.Text);
        var pApiRank = cmd.Parameters.Add("apiRank", NpgsqlTypes.NpgsqlDbType.Integer);
        var pSource = cmd.Parameters.Add("source", NpgsqlTypes.NpgsqlDbType.Text);
        var pBandJson = cmd.Parameters.Add("bandJson", NpgsqlTypes.NpgsqlDbType.Jsonb);
        var pBandScore = cmd.Parameters.Add("bandScore", NpgsqlTypes.NpgsqlDbType.Integer);
        var pBaseScore = cmd.Parameters.Add("baseScore", NpgsqlTypes.NpgsqlDbType.Integer);
        var pInstrBonus = cmd.Parameters.Add("instrBonus", NpgsqlTypes.NpgsqlDbType.Integer);
        var pOdBonus = cmd.Parameters.Add("odBonus", NpgsqlTypes.NpgsqlDbType.Integer);
        var pInstrCombo = cmd.Parameters.Add("instrCombo", NpgsqlTypes.NpgsqlDbType.Text);
        var pNow = cmd.Parameters.Add("now", NpgsqlTypes.NpgsqlDbType.TimestampTz);
        cmd.Prepare();
        int affected = 0;
        foreach (var entry in entries)
        {
            pSongId.Value = songId; pAccountId.Value = entry.AccountId; pScore.Value = entry.Score;
            pAccuracy.Value = entry.Accuracy; pFc.Value = entry.IsFullCombo;
            pStars.Value = entry.Stars; pSeason.Value = entry.Season; pDifficulty.Value = entry.Difficulty;
            pPct.Value = entry.Percentile; pRank.Value = entry.Rank;
            pEndTime.Value = (object?)entry.EndTime ?? DBNull.Value;
            pApiRank.Value = entry.ApiRank > 0 ? entry.ApiRank : DBNull.Value;
            pSource.Value = entry.Source ?? "scrape"; pNow.Value = now;
            var bandJson = SerializeBandMembers(entry);
            pBandJson.Value = (object?)bandJson ?? DBNull.Value;
            pBandScore.Value = entry.BandScore.HasValue ? entry.BandScore.Value : DBNull.Value;
            pBaseScore.Value = entry.BaseScore.HasValue ? entry.BaseScore.Value : DBNull.Value;
            pInstrBonus.Value = entry.InstrumentBonus.HasValue ? entry.InstrumentBonus.Value : DBNull.Value;
            pOdBonus.Value = entry.OverdriveBonus.HasValue ? entry.OverdriveBonus.Value : DBNull.Value;
            pInstrCombo.Value = (object?)entry.InstrumentCombo ?? DBNull.Value;
            affected += cmd.ExecuteNonQuery();
        }

        var maxObservedSeason = GetMaxObservedSeason(entries);
        if (maxObservedSeason.HasValue)
            UpsertInstrumentScrapeState(conn, tx, maxObservedSeason.Value);

        SyncOverlayEntries(songId, entries, now, conn, tx);
        SyncBandContextEntries(songId, entries, now, conn, tx);

        tx.Commit();
        return affected;
    }

    public LeaderboardEntry? GetEntry(string songId, string accountId)
    {
        if (UseSnapshotOverlayWorkerReaders)
        {
            using var currentConn = _ds.OpenConnection();
            using var currentCmd = currentConn.CreateCommand();
            currentCmd.CommandText = $"""
                SELECT song_id, account_id, score, accuracy, is_full_combo, stars, season,
                       difficulty, percentile, end_time, rank, api_rank, source
                FROM ({BuildCurrentStateRawEntryRowsSql(filterSong: true, filterAccounts: true)}) current_rows
                WHERE account_id = @accountId
                """;
            currentCmd.Parameters.AddWithValue("songId", songId);
            currentCmd.Parameters.AddWithValue("instrument", Instrument);
            currentCmd.Parameters.AddWithValue("accountId", accountId);
            currentCmd.Parameters.AddWithValue("accountIds", new[] { accountId });
            using var currentReader = currentCmd.ExecuteReader();
            return currentReader.Read() ? ReadCurrentStateEntry(currentReader) : null;
        }

        using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time, rank, api_rank, source FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument AND account_id = @accountId";
        cmd.Parameters.AddWithValue("songId", songId); cmd.Parameters.AddWithValue("instrument", Instrument); cmd.Parameters.AddWithValue("accountId", accountId);
        using var r = cmd.ExecuteReader(); if (!r.Read()) return null;
        return new LeaderboardEntry { AccountId = accountId, Score = r.GetInt32(0), Accuracy = r.IsDBNull(1) ? 0 : r.GetInt32(1), IsFullCombo = !r.IsDBNull(2) && r.GetBoolean(2), Stars = r.IsDBNull(3) ? 0 : r.GetInt32(3), Season = r.IsDBNull(4) ? 0 : r.GetInt32(4), Difficulty = r.IsDBNull(5) ? 0 : r.GetInt32(5), Percentile = r.IsDBNull(6) ? 0 : r.GetDouble(6), EndTime = r.IsDBNull(7) ? null : r.GetString(7), Rank = r.IsDBNull(8) ? 0 : r.GetInt32(8), ApiRank = r.IsDBNull(9) ? 0 : r.GetInt32(9), Source = r.IsDBNull(10) ? "scrape" : r.GetString(10) };
    }

    public Dictionary<string, LeaderboardEntry> GetEntriesForAccounts(string songId, IReadOnlyCollection<string> accountIds)
    {
        if (accountIds.Count == 0) return new();
        if (UseSnapshotOverlayWorkerReaders)
        {
            using var currentConn = _ds.OpenConnection();
            using var currentCmd = currentConn.CreateCommand();
            currentCmd.CommandText = $"""
                SELECT song_id, account_id, score, accuracy, is_full_combo, stars, season,
                       difficulty, percentile, end_time, rank, api_rank, source
                FROM ({BuildCurrentStateRawEntryRowsSql(filterSong: true, filterAccounts: true)}) current_rows
                WHERE account_id = ANY(@accountIds)
                """;
            currentCmd.Parameters.AddWithValue("songId", songId);
            currentCmd.Parameters.AddWithValue("instrument", Instrument);
            currentCmd.Parameters.AddWithValue("accountIds", accountIds.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
            var currentEntries = new Dictionary<string, LeaderboardEntry>(StringComparer.OrdinalIgnoreCase);
            using var currentReader = currentCmd.ExecuteReader();
            while (currentReader.Read())
                currentEntries[currentReader.GetString(1)] = ReadCurrentStateEntry(currentReader);
            return currentEntries;
        }

        using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand();
        var pNames = new string[accountIds.Count]; int i = 0;
        foreach (var id in accountIds) { pNames[i] = $"@a{i}"; cmd.Parameters.AddWithValue($"a{i}", id); i++; }
        cmd.CommandText = $"SELECT account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time, rank, api_rank, source FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument AND account_id IN ({string.Join(",", pNames)})";
        cmd.Parameters.AddWithValue("songId", songId); cmd.Parameters.AddWithValue("instrument", Instrument);
        var dict = new Dictionary<string, LeaderboardEntry>(StringComparer.OrdinalIgnoreCase);
        using var r = cmd.ExecuteReader();
        while (r.Read()) dict[r.GetString(0)] = new LeaderboardEntry { AccountId = r.GetString(0), Score = r.GetInt32(1), Accuracy = r.IsDBNull(2) ? 0 : r.GetInt32(2), IsFullCombo = !r.IsDBNull(3) && r.GetBoolean(3), Stars = r.IsDBNull(4) ? 0 : r.GetInt32(4), Season = r.IsDBNull(5) ? 0 : r.GetInt32(5), Difficulty = r.IsDBNull(6) ? 0 : r.GetInt32(6), Percentile = r.IsDBNull(7) ? 0 : r.GetDouble(7), EndTime = r.IsDBNull(8) ? null : r.GetString(8), Rank = r.IsDBNull(9) ? 0 : r.GetInt32(9), ApiRank = r.IsDBNull(10) ? 0 : r.GetInt32(10), Source = r.IsDBNull(11) ? "scrape" : r.GetString(11) };
        return dict;
    }

    /// <summary>
    /// Get all entries across all songs for the given accounts on this instrument.
    /// Keyed by (songId, accountId).
    /// </summary>
    public Dictionary<(string SongId, string AccountId), LeaderboardEntry> GetAllEntriesForAccounts(IReadOnlyCollection<string> accountIds)
    {
        if (accountIds.Count == 0) return new();
        if (UseSnapshotOverlayWorkerReaders)
        {
            using var currentConn = _ds.OpenConnection();
            using var currentCmd = currentConn.CreateCommand();
            currentCmd.CommandText = $"""
                SELECT song_id, account_id, score, accuracy, is_full_combo, stars, season,
                       difficulty, percentile, end_time, rank, api_rank, source
                FROM ({BuildCurrentStateRawEntryRowsSql(filterSong: false, filterAccounts: true)}) current_rows
                WHERE account_id = ANY(@accountIds)
                """;
            currentCmd.Parameters.AddWithValue("instrument", Instrument);
            currentCmd.Parameters.AddWithValue("accountIds", accountIds.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
            var currentEntries = new Dictionary<(string, string), LeaderboardEntry>();
            using var currentReader = currentCmd.ExecuteReader();
            while (currentReader.Read())
            {
                currentEntries[(currentReader.GetString(0), currentReader.GetString(1))] =
                    ReadCurrentStateEntry(currentReader);
            }
            return currentEntries;
        }

        using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand();
        var pNames = new string[accountIds.Count]; int i = 0;
        foreach (var id in accountIds) { pNames[i] = $"@a{i}"; cmd.Parameters.AddWithValue($"a{i}", id); i++; }
        cmd.CommandText = $"SELECT song_id, account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time, rank, api_rank, source FROM leaderboard_entries WHERE instrument = @instrument AND account_id IN ({string.Join(",", pNames)})";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var dict = new Dictionary<(string, string), LeaderboardEntry>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) dict[(r.GetString(0), r.GetString(1))] = new LeaderboardEntry { AccountId = r.GetString(1), Score = r.GetInt32(2), Accuracy = r.IsDBNull(3) ? 0 : r.GetInt32(3), IsFullCombo = !r.IsDBNull(4) && r.GetBoolean(4), Stars = r.IsDBNull(5) ? 0 : r.GetInt32(5), Season = r.IsDBNull(6) ? 0 : r.GetInt32(6), Difficulty = r.IsDBNull(7) ? 0 : r.GetInt32(7), Percentile = r.IsDBNull(8) ? 0 : r.GetDouble(8), EndTime = r.IsDBNull(9) ? null : r.GetString(9), Rank = r.IsDBNull(10) ? 0 : r.GetInt32(10), ApiRank = r.IsDBNull(11) ? 0 : r.GetInt32(11), Source = r.IsDBNull(12) ? "scrape" : r.GetString(12) };
        return dict;
    }

    public int? GetMinSeason(string songId)
    {
        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = UseSnapshotOverlayWorkerReaders
            ? $"SELECT MIN(season) FROM ({BuildCurrentStateRawEntryRowsSql(filterSong: true)}) current_rows WHERE season > 0"
            : "SELECT MIN(season) FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument AND season > 0";
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var result = cmd.ExecuteScalar();
        return result is DBNull or null ? null : Convert.ToInt32(result);
    }

    public int? GetMaxSeason()
    {
        using var conn = _ds.OpenConnection();

        var cached = GetCachedMaxSeason(conn);
        if (cached.HasValue)
            return cached.Value;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = UseSnapshotOverlayWorkerReaders
            ? $"SELECT MAX(season) FROM ({BuildCurrentStateRawEntryRowsSql(filterSong: false)}) current_rows WHERE season > 0"
            : "SELECT MAX(season) FROM leaderboard_entries WHERE instrument = @instrument AND season > 0";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var result = cmd.ExecuteScalar();
        if (result is DBNull or null)
            return null;

        var maxSeason = Convert.ToInt32(result);
        UpsertInstrumentScrapeState(conn, tx: null, maxSeason);
        return maxSeason;
    }
    public long GetTotalEntryCount()
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStateAllSongCounts().Values.Sum(static count => (long)count);

        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM leaderboard_entries WHERE instrument = @instrument";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        return (long)cmd.ExecuteScalar()!;
    }

    public string? GetAnySongId()
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStateAllSongCounts().Keys.FirstOrDefault();

        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT song_id FROM leaderboard_entries WHERE instrument = @instrument LIMIT 1";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var result = cmd.ExecuteScalar();
        return result is DBNull or null ? null : (string)result;
    }

    // ── Leaderboard reads ────────────────────────────────────────────

    public List<LeaderboardEntryDto> GetLeaderboard(string songId, int? top = null, int offset = 0)
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStateLeaderboard(songId, top, offset);

        using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand();
        var limit = top.HasValue ? $"LIMIT {top.Value} OFFSET {offset}" : "";
        cmd.CommandText = $"SELECT account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time, ROW_NUMBER() OVER (ORDER BY {SoloLeaderboardOrderingSql.OrderBy()}) AS rank, 0, api_rank, source FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument ORDER BY {SoloLeaderboardOrderingSql.OrderBy()} {limit}";
        cmd.Parameters.AddWithValue("songId", songId); cmd.Parameters.AddWithValue("instrument", Instrument);
        var list = new List<LeaderboardEntryDto>(); using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(ReadEntryDto(r));
        return list;
    }

    public int GetLeaderboardCount(string songId)
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStateLeaderboardWithCount(songId).TotalCount;

        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument";
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public Dictionary<string, int> GetAllSongCounts()
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStateAllSongCounts();

        using var conn = _ds.OpenConnection();
        var counts = GetSongCountsFromSongStats(conn);
        return counts.Count > 0 ? counts : GetSongCountsFromLeaderboardEntries(conn);
    }

    public Dictionary<string, int> GetCurrentStateAllSongCounts()
    {
        using var conn = _ds.OpenConnection();
        var projectedCounts = TryGetCurrentProjectionSongCounts(conn);
        if (projectedCounts is not null)
            return projectedCounts;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = BuildCurrentStateAllSongCountsSql();
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            counts[reader.GetString(0)] = reader.GetInt32(1);
        return counts;
    }

    public (List<LeaderboardEntryDto> Entries, int TotalCount) GetLeaderboardWithCount(string songId, int? top = null, int offset = 0, int? maxScore = null)
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStateLeaderboardWithCount(songId, top, offset, maxScore);

        using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand();
        var scoreFilter = maxScore.HasValue ? $"AND score <= {maxScore.Value}" : "";
        var limit = top.HasValue ? $"LIMIT {top.Value} OFFSET {offset}" : "";
        cmd.CommandText = $"SELECT account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time, ROW_NUMBER() OVER (ORDER BY {SoloLeaderboardOrderingSql.OrderBy()}) AS rank, COUNT(*) OVER () AS total_count, api_rank, source FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument {scoreFilter} ORDER BY {SoloLeaderboardOrderingSql.OrderBy()} {limit}";
        cmd.Parameters.AddWithValue("songId", songId); cmd.Parameters.AddWithValue("instrument", Instrument);
        var list = new List<LeaderboardEntryDto>(); int total = 0;
        using var r = cmd.ExecuteReader();
        while (r.Read()) { list.Add(ReadEntryDto(r)); if (total == 0) total = r.GetInt32(10); }
        return (list, total);
    }

    public List<LeaderboardEntryDto> GetCurrentStateLeaderboard(string songId, int? top = null, int offset = 0)
    {
        var (entries, _) = GetCurrentStateLeaderboardCore(songId, top, offset, maxScore: null, includeTotalCount: false);
        return entries;
    }

    public (List<LeaderboardEntryDto> Entries, int TotalCount) GetCurrentStateLeaderboardWithCount(string songId, int? top = null, int offset = 0, int? maxScore = null) =>
        GetCurrentStateLeaderboardCore(songId, top, offset, maxScore, includeTotalCount: true);

    public List<(string AccountId, int Rank, int Score)> GetNeighborhood(string songId, int centerRank, int rankRadius, string excludeAccountId)
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStateNeighborhood(songId, centerRank, rankRadius, excludeAccountId);

        using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT account_id, rank, score FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument AND rank BETWEEN @lo AND @hi AND account_id != @exclude ORDER BY rank ASC, account_id ASC";
        cmd.CommandTimeout = 0;
        cmd.Parameters.AddWithValue("songId", songId); cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("lo", Math.Max(1, centerRank - rankRadius)); cmd.Parameters.AddWithValue("hi", centerRank + rankRadius); cmd.Parameters.AddWithValue("exclude", excludeAccountId);
        var list = new List<(string, int, int)>(); using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(0), r.GetInt32(1), r.GetInt32(2)));
        return list;
    }

    public List<(string AccountId, int Rank, int Score)> GetCurrentStateNeighborhood(string songId, int centerRank, int rankRadius, string excludeAccountId)
    {
        using var conn = _ds.OpenConnection();
        var projected = TryGetProjectedCurrentStateNeighborhood(conn, songId, centerRank, rankRadius, excludeAccountId);
        if (projected is not null)
            return projected;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = BuildCurrentStateNeighborhoodSql();
        cmd.CommandTimeout = 0;
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("lo", Math.Max(1, centerRank - rankRadius));
        cmd.Parameters.AddWithValue("hi", centerRank + rankRadius);
        cmd.Parameters.AddWithValue("exclude", excludeAccountId);
        var list = new List<(string, int, int)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add((reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2)));
        return list;
    }

    private List<(string AccountId, int Rank, int Score)>? TryGetProjectedCurrentStateNeighborhood(
        NpgsqlConnection conn,
        string songId,
        int centerRank,
        int rankRadius,
        string excludeAccountId)
    {
        var rowCount = TryGetReadyCurrentProjectionRowCount(conn, songId);
        if (!rowCount.HasValue)
            return null;
        if (rowCount.Value == 0)
            return [];

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            WITH {BuildProjectionSourceCtes(filterSong: true)}
            SELECT account_id, rank, score
            FROM {SoloCurrentProjectionTable} projection
            JOIN {SoloCurrentProjectionScopeTable} scope
              ON scope.song_id = projection.song_id
             AND scope.instrument = projection.instrument
             AND scope.projection_generation = projection.projection_generation
             AND scope.status = 'ready'
            JOIN selected_sources source
              ON source.song_id = scope.song_id
             AND source.source_kind IN ('snapshot', 'empty')
             AND scope.source_snapshot_id IS NOT DISTINCT FROM source.source_snapshot_id
            WHERE projection.song_id = @songId
              AND projection.instrument = @instrument
              AND projection.rank BETWEEN @lo AND @hi
              AND projection.account_id != @exclude
            ORDER BY rank, account_id ASC
            """;
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("lo", Math.Max(1, centerRank - rankRadius));
        cmd.Parameters.AddWithValue("hi", centerRank + rankRadius);
        cmd.Parameters.AddWithValue("exclude", excludeAccountId);
        var list = new List<(string AccountId, int Rank, int Score)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add((reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2)));
        reader.Close();
        if (list.Count == 0 && TryGetReadyCurrentProjectionRowCount(conn, songId) is null)
            return null;
        return list;
    }

    public List<string> GetAccountsInRankRange(string songId, int minRank, int maxRank)
    {
        if (minRank > maxRank)
            (minRank, maxRank) = (maxRank, minRank);

        if (UseSnapshotOverlayWorkerReaders)
        {
            using var currentConn = _ds.OpenConnection();
            using var currentCmd = currentConn.CreateCommand();
            currentCmd.CommandText = $"""
                SELECT account_id
                FROM ({BuildCurrentStateLeaderboardSql(includeTotalCount: false, hasMaxScore: false, limitClause: string.Empty)}) current_rows
                WHERE rank BETWEEN @lo AND @hi
                ORDER BY rank, account_id
                """;
            currentCmd.Parameters.AddWithValue("songId", songId);
            currentCmd.Parameters.AddWithValue("instrument", Instrument);
            currentCmd.Parameters.AddWithValue("lo", Math.Max(1, minRank));
            currentCmd.Parameters.AddWithValue("hi", Math.Max(1, maxRank));
            var currentAccounts = new List<string>();
            using var currentReader = currentCmd.ExecuteReader();
            while (currentReader.Read())
                currentAccounts.Add(currentReader.GetString(0));
            return currentAccounts;
        }

        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT account_id FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument AND rank BETWEEN @lo AND @hi ORDER BY rank ASC, account_id ASC";
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("lo", Math.Max(1, minRank));
        cmd.Parameters.AddWithValue("hi", Math.Max(1, maxRank));
        var list = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(reader.GetString(0));
        return list;
    }

    // ── Player queries ───────────────────────────────────────────────

    public HashSet<string> GetSongIdsForAccount(string accountId)
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStateSongIdsForAccount(accountId);

        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT song_id FROM leaderboard_entries WHERE account_id = @accountId AND instrument = @instrument";
        cmd.Parameters.AddWithValue("accountId", accountId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            set.Add(reader.GetString(0));
        return set;
    }

    public HashSet<string> GetCurrentStateSongIdsForAccount(string accountId)
    {
        using var conn = _ds.OpenConnection();
        var useProjection =
            HasAnyMatchingReadyCurrentProjectionScope(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            BuildCurrentStateSongIdsForAccountSql(useProjection);
        cmd.Parameters.AddWithValue("accountId", accountId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            set.Add(reader.GetString(0));
        return set;
    }

    public List<PlayerScoreDto> GetPlayerScoresForSongs(string accountId, IReadOnlyCollection<string> songIds)
    {
        if (songIds.Count == 0) return new();
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStatePlayerScoresForSongs(accountId, songIds);

        using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand();
        var pNames = new string[songIds.Count]; int i = 0;
        foreach (var sid in songIds) { pNames[i] = $"@s{i}"; cmd.Parameters.AddWithValue($"s{i}", sid); i++; }
        cmd.CommandText = $"SELECT song_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time, rank, api_rank FROM leaderboard_entries WHERE account_id = @accountId AND instrument = @instrument AND song_id IN ({string.Join(",", pNames)}) ORDER BY song_id";
        cmd.CommandTimeout = 0;
        cmd.Parameters.AddWithValue("accountId", accountId); cmd.Parameters.AddWithValue("instrument", Instrument);
        var list = new List<PlayerScoreDto>(); using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(ReadPlayerScore(r));
        return list;
    }

    public List<PlayerScoreDto> GetCurrentStatePlayerScoresForSongs(string accountId, IReadOnlyCollection<string> songIds)
    {
        if (songIds.Count == 0)
            return new();

        using var conn = _ds.OpenConnection();
        var distinctSongIds = songIds
            .Where(static songId => !string.IsNullOrWhiteSpace(songId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (distinctSongIds.Length == 0)
            return new();
        var useProjection =
            HasAnyMatchingReadyCurrentProjectionScope(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            BuildCurrentStatePlayerScoresForSongsSql(useProjection);
        cmd.CommandTimeout = 0;
        cmd.Parameters.AddWithValue("accountId", accountId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("songIds", distinctSongIds);
        var list = new List<PlayerScoreDto>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(ReadPlayerScore(reader));
        return list;
    }

    public List<PlayerScoreDto> GetPlayerScores(string accountId, string? songId = null)
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStatePlayerScores(accountId, songId);

        using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand();
        var filter = songId is not null ? "AND song_id = @songId" : "";
        cmd.CommandText = $"SELECT song_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time, rank, api_rank FROM leaderboard_entries WHERE account_id = @accountId AND instrument = @instrument {filter} ORDER BY song_id";
        cmd.CommandTimeout = 0;
        cmd.Parameters.AddWithValue("accountId", accountId); cmd.Parameters.AddWithValue("instrument", Instrument);
        if (songId is not null) cmd.Parameters.AddWithValue("songId", songId);
        var list = new List<PlayerScoreDto>(); using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(ReadPlayerScore(r));
        return list;
    }

    public List<PlayerScoreDto> GetCurrentStatePlayerScores(string accountId, string? songId = null)
    {
        using var conn = _ds.OpenConnection();
        var useProjection =
            HasAnyMatchingReadyCurrentProjectionScope(conn, songId);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = BuildCurrentStatePlayerScoresSql(
            hasSongIdFilter: songId is not null,
            useProjection: useProjection);
        cmd.CommandTimeout = 0;
        cmd.Parameters.AddWithValue("accountId", accountId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        if (songId is not null)
            cmd.Parameters.AddWithValue("songId", songId);
        var list = new List<PlayerScoreDto>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(ReadPlayerScore(reader));
        return list;
    }

    public Dictionary<string, List<PlayerScoreDto>> GetCurrentStatePlayerScoresForAccounts(
        IReadOnlyCollection<string> accountIds,
        string? songId = null,
        bool includeBlankAccountIds = false)
        => GetCurrentStatePlayerScoresForAccountsAsync(
                accountIds,
                songId,
                includeBlankAccountIds,
                CancellationToken.None)
            .GetAwaiter()
            .GetResult();

    public async Task<Dictionary<string, List<PlayerScoreDto>>>
        GetCurrentStatePlayerScoresForAccountsAsync(
            IReadOnlyCollection<string> accountIds,
            string? songId = null,
            bool includeBlankAccountIds = false,
            CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var normalizedAccountIds = accountIds
            .Where(accountId =>
                accountId is not null
                && (includeBlankAccountIds
                    || !string.IsNullOrWhiteSpace(
                        accountId)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalizedAccountIds.Length == 0)
            return new Dictionary<string, List<PlayerScoreDto>>(StringComparer.OrdinalIgnoreCase);

        await using var conn = await _ds.OpenConnectionAsync(ct);
        var useProjection =
            await HasAnyMatchingReadyCurrentProjectionScopeAsync(
                conn,
                songId,
                ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = BuildCurrentStatePlayerScoresSql(
            hasSongIdFilter: songId is not null,
            includeAccountId: true,
            useProjection: useProjection);
        cmd.CommandTimeout = 0;
        cmd.Parameters.AddWithValue("accountIds", normalizedAccountIds);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        if (songId is not null)
            cmd.Parameters.AddWithValue("songId", songId);

        var profiles = new Dictionary<string, List<PlayerScoreDto>>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var accountId = reader.GetString(0);
            if (!profiles.TryGetValue(accountId, out var scores))
            {
                scores = [];
                profiles[accountId] = scores;
            }

            scores.Add(new PlayerScoreDto
            {
                SongId = reader.GetString(1),
                Instrument = Instrument,
                Score = reader.GetInt32(2),
                Accuracy = reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                IsFullCombo = !reader.IsDBNull(4) && reader.GetBoolean(4),
                Stars = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                Season = reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                Difficulty = reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
                Percentile = reader.IsDBNull(8) ? 0 : reader.GetDouble(8),
                EndTime = reader.IsDBNull(9) ? null : reader.GetString(9),
                Rank = reader.IsDBNull(10) ? 0 : reader.GetInt32(10),
                ApiRank = reader.IsDBNull(11) ? 0 : reader.GetInt32(11),
            });
        }

        return profiles;
    }
    public Dictionary<string, int> GetPlayerRankings(string accountId, string? songId = null)
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStatePlayerRankings(accountId, songId);

        using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand();
        var songFilter = songId is not null ? "AND song_id = @songId" : "";
        cmd.CommandText = $"WITH player_songs AS (SELECT song_id FROM leaderboard_entries WHERE account_id = @accountId AND instrument = @instrument {songFilter}), ranked AS (SELECT le.account_id, le.song_id, ROW_NUMBER() OVER (PARTITION BY le.song_id ORDER BY {SoloLeaderboardOrderingSql.OrderBy("le")}) AS rank FROM leaderboard_entries le WHERE le.instrument = @instrument AND le.song_id IN (SELECT song_id FROM player_songs)) SELECT song_id, rank FROM ranked WHERE account_id = @accountId";
        cmd.Parameters.AddWithValue("accountId", accountId); cmd.Parameters.AddWithValue("instrument", Instrument);
        if (songId is not null) cmd.Parameters.AddWithValue("songId", songId);
        var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var r = cmd.ExecuteReader(); while (r.Read()) dict[r.GetString(0)] = (int)r.GetInt64(1);
        return dict;
    }

    public Dictionary<string, int> GetCurrentStatePlayerRankings(string accountId, string? songId = null)
    {
        var rankings =
            new Dictionary<string, int>(
                StringComparer.OrdinalIgnoreCase);
        foreach (var score in
                 GetCurrentStatePlayerScores(accountId, songId))
            rankings[score.SongId] = score.Rank;
        return rankings;
    }

    private static void AddMaxThresholdParameters(
        NpgsqlCommand command,
        IReadOnlyDictionary<string, int> maxScores)
    {
        var ordered = maxScores
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .ToArray();
        command.Parameters.Add(
                "thresholdSongIds",
                NpgsqlDbType.Array | NpgsqlDbType.Text)
            .Value = ordered.Select(static pair => pair.Key).ToArray();
        command.Parameters.Add(
                "thresholdMaxScores",
                NpgsqlDbType.Array | NpgsqlDbType.Integer)
            .Value = ordered.Select(static pair => pair.Value).ToArray();
    }

    public Dictionary<string, int> GetPlayerRankingsFiltered(string accountId, Dictionary<string, int> maxScores, string? songId = null)
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStatePlayerRankingsFiltered(accountId, maxScores, songId);

        if (maxScores.Count == 0) return GetPlayerRankings(accountId, songId);
        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        var songFilter = songId is not null ? "AND song_id = @songId" : "";
        cmd.CommandText = $"""
            WITH {MaxThresholdsCte},
            player_songs AS (
                SELECT song_id
                FROM leaderboard_entries
                WHERE account_id = @accountId
                  AND instrument = @instrument
                  {songFilter}
            ),
            ranked AS (
                SELECT le.account_id,
                       le.song_id,
                       ROW_NUMBER() OVER (
                           PARTITION BY le.song_id
                           ORDER BY {SoloLeaderboardOrderingSql.OrderBy("le")}) AS rank
                FROM leaderboard_entries le
                LEFT JOIN max_thresholds mt ON mt.song_id = le.song_id
                WHERE le.instrument = @instrument
                  AND le.song_id IN (SELECT song_id FROM player_songs)
                  AND le.score <= COALESCE(mt.max_score, le.score + 1)
            )
            SELECT song_id, rank
            FROM ranked
            WHERE account_id = @accountId
            """;
        AddMaxThresholdParameters(cmd, maxScores);
        cmd.Parameters.AddWithValue("accountId", accountId); cmd.Parameters.AddWithValue("instrument", Instrument);
        if (songId is not null) cmd.Parameters.AddWithValue("songId", songId);
        var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var r = cmd.ExecuteReader(); while (r.Read()) dict[r.GetString(0)] = (int)r.GetInt64(1);
        return dict;
    }

    public Dictionary<string, int> GetCurrentStatePlayerRankingsFiltered(string accountId, Dictionary<string, int> maxScores, string? songId = null)
    {
        if (maxScores.Count == 0) return GetCurrentStatePlayerRankings(accountId, songId);
        using var conn = _ds.OpenConnection();
        var useProjection =
            HasAnyMatchingReadyCurrentProjectionScope(conn, songId);
        var dict = useProjection
            ? GetProjectedCurrentStatePlayerRankingsFiltered(
                conn,
                accountId,
                maxScores,
                songId)
            : new Dictionary<string, int>(
                StringComparer.OrdinalIgnoreCase);

        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            BuildCurrentStatePlayerRankingsFallbackSql(
                hasSongIdFilter: songId is not null,
                useProjection);
        AddMaxThresholdParameters(cmd, maxScores);
        cmd.Parameters.AddWithValue("accountId", accountId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        if (songId is not null)
            cmd.Parameters.AddWithValue("songId", songId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            dict[reader.GetString(0)] = (int)reader.GetInt64(1);
        return dict;
    }

    private Dictionary<string, int> GetProjectedCurrentStatePlayerRankingsFiltered(
        NpgsqlConnection conn,
        string accountId,
        Dictionary<string, int> maxScores,
        string? songId)
    {
        using var cmd = conn.CreateCommand();
        var songFilter = songId is not null ? "AND projection.song_id = @songId" : string.Empty;
        cmd.CommandText = UseStoredProjectionRanksForFilteredReads
            ? $"""
                WITH {MaxThresholdsCte},
                {BuildProjectionSourceCtes(filterSong: false)},
                player_rows AS (
                    SELECT projection.song_id,
                           projection.account_id,
                           projection.rank,
                           projection.score,
                           projection.end_time,
                           projection.first_seen_at,
                           projection.projection_generation,
                           mt.max_score AS threshold_max_score,
                           COALESCE(mt.max_score, projection.score + 1) AS max_score
                    FROM {SoloCurrentProjectionTable} projection
                    JOIN {SoloCurrentProjectionScopeTable} scope
                      ON scope.song_id = projection.song_id
                     AND scope.instrument = projection.instrument
                     AND scope.projection_generation = projection.projection_generation
                     AND scope.status = 'ready'
                     AND scope.row_count > 0
                    JOIN selected_sources source
                      ON source.song_id = scope.song_id
                     AND scope.source_snapshot_id IS NOT DISTINCT FROM source.source_snapshot_id
                    LEFT JOIN max_thresholds mt ON mt.song_id = projection.song_id
                    WHERE projection.account_id = @accountId
                      AND projection.instrument = @instrument
                      {songFilter}
                ),
                invalid_counts AS (
                    SELECT player.song_id, COUNT(*)::BIGINT AS removed_above
                    FROM player_rows player
                    JOIN {SoloCurrentProjectionTable} candidate
                      ON candidate.song_id = player.song_id
                     AND candidate.instrument = @instrument
                     AND candidate.projection_generation = player.projection_generation
                    WHERE player.threshold_max_score IS NOT NULL
                      AND candidate.score > player.threshold_max_score
                      AND candidate.rank < player.rank
                    GROUP BY player.song_id
                )
                SELECT player.song_id,
                       player.rank - COALESCE(invalid.removed_above, 0) AS rank
                FROM player_rows player
                LEFT JOIN invalid_counts invalid ON invalid.song_id = player.song_id
                WHERE player.score <= player.max_score
                """
            : $"""
                WITH {MaxThresholdsCte},
                {BuildProjectionSourceCtes(filterSong: false)},
                player_songs AS (
                    SELECT projection.song_id
                    FROM {SoloCurrentProjectionTable} projection
                    JOIN {SoloCurrentProjectionScopeTable} scope
                      ON scope.song_id = projection.song_id
                     AND scope.instrument = projection.instrument
                     AND scope.projection_generation = projection.projection_generation
                     AND scope.status = 'ready'
                     AND scope.row_count > 0
                    JOIN selected_sources source
                      ON source.song_id = scope.song_id
                     AND scope.source_snapshot_id IS NOT DISTINCT FROM source.source_snapshot_id
                    WHERE projection.account_id = @accountId
                      AND projection.instrument = @instrument
                      {songFilter}
                ),
                ranked AS (
                    SELECT projection.account_id, projection.song_id,
                           ROW_NUMBER() OVER (
                               PARTITION BY projection.song_id
                               ORDER BY {SoloLeaderboardOrderingSql.OrderBy("projection")}) AS rank
                    FROM {SoloCurrentProjectionTable} projection
                    JOIN {SoloCurrentProjectionScopeTable} scope
                      ON scope.song_id = projection.song_id
                     AND scope.instrument = projection.instrument
                     AND scope.projection_generation = projection.projection_generation
                     AND scope.status = 'ready'
                     AND scope.row_count > 0
                    JOIN selected_sources source
                      ON source.song_id = scope.song_id
                     AND scope.source_snapshot_id IS NOT DISTINCT FROM source.source_snapshot_id
                    LEFT JOIN max_thresholds mt ON mt.song_id = projection.song_id
                    WHERE projection.instrument = @instrument
                      AND projection.song_id IN (SELECT song_id FROM player_songs)
                      AND projection.score <= COALESCE(mt.max_score, projection.score + 1)
                )
                SELECT song_id, rank
                FROM ranked
                WHERE account_id = @accountId
                """;
        AddMaxThresholdParameters(cmd, maxScores);
        cmd.Parameters.AddWithValue("accountId", accountId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        if (songId is not null)
            cmd.Parameters.AddWithValue("songId", songId);
        var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            dict[reader.GetString(0)] = (int)reader.GetInt64(1);
        return dict;
    }

    public int GetRankForScore(string songId, int score, int? maxScore = null)
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStateRankForScore(songId, score, maxScore);

        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        var scoreFilter = maxScore.HasValue ? $"AND score <= {maxScore.Value}" : "";
        cmd.CommandText = $"SELECT COUNT(*) + 1 FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument AND score > @score {scoreFilter}";
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("score", score);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
    public int GetCurrentStateRankForScore(string songId, int score, int? maxScore = null)
    {
        using var conn = _ds.OpenConnection();
        if (!MustBypassCurrentProjection)
        {
            using var projectedCmd = conn.CreateCommand();
            var projectedScoreFilter = maxScore.HasValue ? "AND score <= @maxScore" : string.Empty;
            projectedCmd.CommandText = $"""
                WITH {BuildProjectionSourceCtes(filterSong: true)},
                ready_scope AS (
                    SELECT scope.song_id, scope.instrument, scope.projection_generation
                    FROM {SoloCurrentProjectionScopeTable} scope
                    JOIN selected_sources source
                      ON source.song_id = scope.song_id
                     AND source.source_kind IN ('snapshot', 'empty')
                     AND scope.source_snapshot_id IS NOT DISTINCT FROM source.source_snapshot_id
                    WHERE scope.song_id = @songId
                      AND scope.instrument = @instrument
                      AND scope.status = 'ready'
                )
                SELECT CASE
                    WHEN EXISTS (SELECT 1 FROM ready_scope)
                    THEN (
                        SELECT COUNT(*) + 1
                        FROM {SoloCurrentProjectionTable} projection
                        JOIN ready_scope scope
                          ON scope.song_id = projection.song_id
                         AND scope.instrument = projection.instrument
                         AND scope.projection_generation = projection.projection_generation
                        WHERE projection.score > @score
                          {projectedScoreFilter}
                    )
                    ELSE NULL
                END
                """;
            projectedCmd.Parameters.AddWithValue("songId", songId);
            projectedCmd.Parameters.AddWithValue("instrument", Instrument);
            projectedCmd.Parameters.AddWithValue("score", score);
            if (maxScore.HasValue)
                projectedCmd.Parameters.AddWithValue("maxScore", maxScore.Value);
            var projected = projectedCmd.ExecuteScalar();
            if (projected is not null and not DBNull)
                return Convert.ToInt32(projected);
        }

        using var cmd = conn.CreateCommand();
        var scoreFilter = maxScore.HasValue ? "AND score <= @maxScore" : string.Empty;
        cmd.CommandText = $"""
            WITH current_rows AS (
                {BuildCurrentStateResolvedEntriesSql()}
            )
            SELECT COUNT(*) + 1
            FROM current_rows
            WHERE song_id = @songId
              AND score > @score
              {scoreFilter}
            """;
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("score", score);
        if (maxScore.HasValue)
            cmd.Parameters.AddWithValue("maxScore", maxScore.Value);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public (int TotalCount, int? MaxScore, int? MinScrapeScore) GetCurrentStateRankOffsetCoverage(string songId)
    {
        using var conn = _ds.OpenConnection();
        if (!MustBypassCurrentProjection)
        {
            using var projectedCmd = conn.CreateCommand();
            projectedCmd.CommandText = $"""
                WITH {BuildProjectionSourceCtes(filterSong: true)},
                ready_scope AS (
                    SELECT scope.song_id, scope.instrument, scope.projection_generation, scope.row_count
                    FROM {SoloCurrentProjectionScopeTable} scope
                    JOIN selected_sources source
                      ON source.song_id = scope.song_id
                     AND source.source_kind IN ('snapshot', 'empty')
                     AND scope.source_snapshot_id IS NOT DISTINCT FROM source.source_snapshot_id
                    WHERE scope.song_id = @songId
                      AND scope.instrument = @instrument
                      AND scope.status = 'ready'
                )
                SELECT LEAST(scope.row_count, @maxInt)::INT,
                       MAX(projection.score)::INT,
                       MIN(projection.score) FILTER (WHERE projection.source = 'scrape')::INT
                FROM ready_scope scope
                LEFT JOIN {SoloCurrentProjectionTable} projection
                  ON projection.song_id = scope.song_id
                 AND projection.instrument = scope.instrument
                 AND projection.projection_generation = scope.projection_generation
                GROUP BY scope.row_count
                """;
            projectedCmd.Parameters.AddWithValue("songId", songId);
            projectedCmd.Parameters.AddWithValue("instrument", Instrument);
            projectedCmd.Parameters.AddWithValue("maxInt", int.MaxValue);
            using var projectedReader = projectedCmd.ExecuteReader();
            if (projectedReader.Read())
            {
                return (
                    projectedReader.GetInt32(0),
                    projectedReader.IsDBNull(1) ? null : projectedReader.GetInt32(1),
                    projectedReader.IsDBNull(2) ? null : projectedReader.GetInt32(2));
            }
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT COUNT(*)::INT,
                   MAX(score)::INT,
                   MIN(score) FILTER (WHERE source = 'scrape')::INT
            FROM ({BuildCurrentStateLeaderboardSql(includeTotalCount: false, hasMaxScore: false, limitClause: string.Empty)}) current_rows
            """;
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return (0, null, null);
        return (
            reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetInt32(2));
    }

    public Dictionary<string, int> GetFilteredEntryCounts(Dictionary<string, int> maxScores)
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStateFilteredEntryCounts(maxScores);

        if (maxScores.Count == 0) return GetAllSongCounts();
        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            WITH {MaxThresholdsCte}
            SELECT le.song_id, COUNT(*)::INT
            FROM leaderboard_entries le
            LEFT JOIN max_thresholds mt ON mt.song_id = le.song_id
            WHERE le.instrument = @instrument
              AND le.score <= COALESCE(mt.max_score, le.score + 1)
            GROUP BY le.song_id
            """;
        AddMaxThresholdParameters(cmd, maxScores);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            dict[reader.GetString(0)] = reader.GetInt32(1);
        return dict;
    }
    public Dictionary<string, int> GetCurrentStateFilteredEntryCounts(Dictionary<string, int> maxScores)
    {
        if (maxScores.Count == 0) return GetCurrentStateAllSongCounts();
        using var conn = _ds.OpenConnection();
        if (HasAnyReadyCurrentProjectionScope(conn))
            return GetProjectedCurrentStateFilteredEntryCounts(conn, maxScores);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            WITH {MaxThresholdsCte},
            current_rows AS (
                {BuildCurrentStateResolvedEntriesSql()}
            )
            SELECT current_rows.song_id, COUNT(*)::INT
            FROM current_rows
            LEFT JOIN max_thresholds mt ON mt.song_id = current_rows.song_id
            WHERE current_rows.score <= COALESCE(mt.max_score, current_rows.score + 1)
            GROUP BY current_rows.song_id
            """;
        AddMaxThresholdParameters(cmd, maxScores);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            dict[reader.GetString(0)] = reader.GetInt32(1);
        return dict;
    }

    private Dictionary<string, int> GetProjectedCurrentStateFilteredEntryCounts(
        NpgsqlConnection conn,
        Dictionary<string, int> maxScores)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            WITH {MaxThresholdsCte},
            {BuildProjectionSourceCtes(filterSong: false)}
            SELECT projection.song_id, COUNT(*)::INT
            FROM {SoloCurrentProjectionTable} projection
            JOIN {SoloCurrentProjectionScopeTable} scope
              ON scope.song_id = projection.song_id
             AND scope.instrument = projection.instrument
             AND scope.projection_generation = projection.projection_generation
             AND scope.status = 'ready'
             AND scope.row_count > 0
            JOIN selected_sources source
              ON source.song_id = scope.song_id
             AND scope.source_snapshot_id IS NOT DISTINCT FROM source.source_snapshot_id
            JOIN max_thresholds mt ON mt.song_id = projection.song_id
            WHERE projection.instrument = @instrument
              AND projection.score <= mt.max_score
            GROUP BY projection.song_id
            """;
        AddMaxThresholdParameters(cmd, maxScores);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            dict[reader.GetString(0)] = reader.GetInt32(1);
        return dict;
    }
    public Dictionary<string, (int Rank, int Total)> GetPlayerStoredRankings(string accountId, string? songId = null) { using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand(); var filter = songId is not null ? "AND le.song_id = @songId" : ""; cmd.CommandText = $"SELECT le.song_id, le.rank, (SELECT COUNT(*) FROM leaderboard_entries le2 WHERE le2.song_id = le.song_id AND le2.instrument = @instrument) FROM leaderboard_entries le WHERE le.account_id = @accountId AND le.instrument = @instrument {filter}"; cmd.Parameters.AddWithValue("accountId", accountId); cmd.Parameters.AddWithValue("instrument", Instrument); if (songId is not null) cmd.Parameters.AddWithValue("songId", songId); var dict = new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase); using var r = cmd.ExecuteReader(); while (r.Read()) dict[r.GetString(0)] = (r.GetInt32(1), r.GetInt32(2)); return dict; }

    // ── Rank computation ─────────────────────────────────────────────

    public int RecomputeRanksForSong(string songId)
    {
        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "UPDATE leaderboard_entries le SET rank = sub.rn FROM " +
            "(SELECT account_id, ROW_NUMBER() OVER (ORDER BY " + SoloLeaderboardOrderingSql.OrderBy() + ") AS rn " +
            "FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument AND source = 'scrape') sub " +
            "WHERE le.song_id = @songId AND le.account_id = sub.account_id " +
            "AND le.instrument = @instrument AND le.source = 'scrape' " +
            "AND le.rank IS DISTINCT FROM sub.rn";
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        return cmd.ExecuteNonQuery();
    }

    public int RecomputeAllRanks()
    {
        using var conn = _ds.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var sc = conn.CreateCommand()) { sc.Transaction = tx; sc.CommandText = "SET LOCAL synchronous_commit = off"; sc.ExecuteNonQuery(); }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 0;
        cmd.CommandText =
            "UPDATE leaderboard_entries le SET rank = sub.rn FROM " +
            "(SELECT account_id, song_id, ROW_NUMBER() OVER (PARTITION BY song_id ORDER BY " + SoloLeaderboardOrderingSql.OrderBy() + ") AS rn " +
            "FROM leaderboard_entries WHERE instrument = @instrument AND source = 'scrape') sub " +
            "WHERE le.song_id = sub.song_id AND le.account_id = sub.account_id " +
            "AND le.instrument = @instrument AND le.source = 'scrape' " +
            "AND le.rank IS DISTINCT FROM sub.rn";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        int total = cmd.ExecuteNonQuery();
        tx.Commit();
        return total;
    }

    public int RecomputeRanksForSongs(IReadOnlyCollection<string> songIds)
    {
        if (songIds.Count == 0)
            return 0;

        using var conn = _ds.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var sc = conn.CreateCommand()) { sc.Transaction = tx; sc.CommandText = "SET LOCAL synchronous_commit = off"; sc.ExecuteNonQuery(); }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 0;
        cmd.CommandText =
            "UPDATE leaderboard_entries le SET rank = sub.rn FROM " +
            "(SELECT account_id, song_id, ROW_NUMBER() OVER (PARTITION BY song_id ORDER BY " + SoloLeaderboardOrderingSql.OrderBy() + ") AS rn " +
            "FROM leaderboard_entries WHERE instrument = @instrument AND source = 'scrape' AND song_id = ANY(@songIds)) sub " +
            "WHERE le.song_id = sub.song_id AND le.account_id = sub.account_id " +
            "AND le.instrument = @instrument AND le.source = 'scrape' " +
            "AND le.rank IS DISTINCT FROM sub.rn";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.Add(new NpgsqlParameter("songIds", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text) { Value = songIds.ToArray() });
        int total = cmd.ExecuteNonQuery();
        tx.Commit();
        return total;
    }

    // ── Pruning ──────────────────────────────────────────────────────

    public int PruneExcessEntries(string songId, int maxEntries, IReadOnlySet<string> preserveAccountIds, int? overThresholdScore = null)
    {
        int threshold = overThresholdScore ?? int.MaxValue;
        using var conn = _ds.OpenConnection(); using var tx = conn.BeginTransaction();
        using (var c = conn.CreateCommand()) { c.Transaction = tx; c.CommandText = "CREATE TEMP TABLE _preserve (account_id TEXT PRIMARY KEY) ON COMMIT DROP"; c.ExecuteNonQuery(); }
        if (preserveAccountIds.Count > 0) { using var c = conn.CreateCommand(); c.Transaction = tx; c.CommandText = "INSERT INTO _preserve VALUES (@id) ON CONFLICT DO NOTHING"; var p = c.Parameters.Add("id", NpgsqlTypes.NpgsqlDbType.Text); c.Prepare(); foreach (var id in preserveAccountIds) { p.Value = id; c.ExecuteNonQuery(); } }
        using var cmd = conn.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument AND account_id NOT IN (SELECT account_id FROM _preserve) AND score <= @threshold AND ctid NOT IN (SELECT ctid FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument AND score <= @threshold ORDER BY score DESC LIMIT @maxEntries)";
        cmd.Parameters.AddWithValue("songId", songId); cmd.Parameters.AddWithValue("instrument", Instrument); cmd.Parameters.AddWithValue("threshold", threshold); cmd.Parameters.AddWithValue("maxEntries", maxEntries);
        int deleted = cmd.ExecuteNonQuery();
        tx.Commit();
        return deleted;
    }

    public int PruneAllSongs(int maxEntriesPerSong, IReadOnlySet<string> preserveAccountIds, IReadOnlyDictionary<string, int>? songThresholds = null)
    {
        using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT song_id FROM leaderboard_entries WHERE instrument = @instrument"; cmd.Parameters.AddWithValue("instrument", Instrument);
        var songIds = new List<string>(); using var r = cmd.ExecuteReader(); while (r.Read()) songIds.Add(r.GetString(0));
        int total = 0;
        foreach (var songId in songIds) { int? threshold = songThresholds is not null && songThresholds.TryGetValue(songId, out var t) ? t : null; total += PruneExcessEntries(songId, maxEntriesPerSong, preserveAccountIds, threshold); }
        return total;
    }

    // ── Threshold band queries (for precomputation) ────────────────

    public List<int> GetScoresInBand(string songId, int lowerBound, int upperBound)
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStateScoresInBand(songId, lowerBound, upperBound);

        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT score FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument AND score > @lo AND score <= @hi ORDER BY score ASC";
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("lo", lowerBound);
        cmd.Parameters.AddWithValue("hi", upperBound);
        var list = new List<int>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetInt32(0));
        return list;
    }

    public List<int> GetCurrentStateScoresInBand(string songId, int lowerBound, int upperBound)
    {
        using var conn = _ds.OpenConnection();
        if (!MustBypassCurrentProjection)
        {
            using var projectedCmd = conn.CreateCommand();
            projectedCmd.CommandText = $"""
                WITH {BuildProjectionSourceCtes(filterSong: true)},
                ready_scope AS (
                    SELECT scope.song_id, scope.instrument, scope.projection_generation
                    FROM {SoloCurrentProjectionScopeTable} scope
                    JOIN selected_sources source
                      ON source.song_id = scope.song_id
                     AND source.source_kind IN ('snapshot', 'empty')
                     AND scope.source_snapshot_id IS NOT DISTINCT FROM source.source_snapshot_id
                    WHERE scope.song_id = @songId
                      AND scope.instrument = @instrument
                      AND scope.status = 'ready'
                )
                SELECT NULL::INTEGER AS score, TRUE AS readiness_marker
                FROM ready_scope
                UNION ALL
                SELECT projection.score, FALSE
                FROM {SoloCurrentProjectionTable} projection
                JOIN ready_scope scope
                  ON scope.song_id = projection.song_id
                 AND scope.instrument = projection.instrument
                 AND scope.projection_generation = projection.projection_generation
                WHERE projection.score > @lo
                  AND projection.score <= @hi
                ORDER BY readiness_marker DESC, score ASC
                """;
            projectedCmd.Parameters.AddWithValue("songId", songId);
            projectedCmd.Parameters.AddWithValue("instrument", Instrument);
            projectedCmd.Parameters.AddWithValue("lo", lowerBound);
            projectedCmd.Parameters.AddWithValue("hi", upperBound);
            var projectedList = new List<int>();
            using var projectedReader = projectedCmd.ExecuteReader();
            var ready = false;
            while (projectedReader.Read())
            {
                if (projectedReader.GetBoolean(1))
                    ready = true;
                else
                    projectedList.Add(projectedReader.GetInt32(0));
            }
            if (ready)
                return projectedList;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            WITH current_rows AS (
                {BuildCurrentStateResolvedEntriesSql()}
            )
            SELECT score
            FROM current_rows
            WHERE song_id = @songId
              AND score > @lo
              AND score <= @hi
            ORDER BY score ASC
            """;
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("lo", lowerBound);
        cmd.Parameters.AddWithValue("hi", upperBound);
        var list = new List<int>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(reader.GetInt32(0));
        return list;
    }

    public int GetPopulationAtOrBelow(string songId, int threshold)
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStatePopulationAtOrBelow(songId, threshold);

        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM leaderboard_entries WHERE song_id = @songId AND instrument = @instrument AND score <= @threshold";
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("threshold", threshold);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public int GetCurrentStatePopulationAtOrBelow(string songId, int threshold)
    {
        using var conn = _ds.OpenConnection();
        if (!MustBypassCurrentProjection)
        {
            using var projectedCmd = conn.CreateCommand();
            projectedCmd.CommandText = $"""
                WITH {BuildProjectionSourceCtes(filterSong: true)},
                ready_scope AS (
                    SELECT scope.song_id, scope.instrument, scope.projection_generation
                    FROM {SoloCurrentProjectionScopeTable} scope
                    JOIN selected_sources source
                      ON source.song_id = scope.song_id
                     AND source.source_kind IN ('snapshot', 'empty')
                     AND scope.source_snapshot_id IS NOT DISTINCT FROM source.source_snapshot_id
                    WHERE scope.song_id = @songId
                      AND scope.instrument = @instrument
                      AND scope.status = 'ready'
                )
                SELECT CASE
                    WHEN EXISTS (SELECT 1 FROM ready_scope)
                    THEN (
                        SELECT COUNT(*)
                        FROM {SoloCurrentProjectionTable} projection
                        JOIN ready_scope scope
                          ON scope.song_id = projection.song_id
                         AND scope.instrument = projection.instrument
                         AND scope.projection_generation = projection.projection_generation
                        WHERE projection.score <= @threshold
                    )
                    ELSE NULL
                END
                """;
            projectedCmd.Parameters.AddWithValue("songId", songId);
            projectedCmd.Parameters.AddWithValue("instrument", Instrument);
            projectedCmd.Parameters.AddWithValue("threshold", threshold);
            var projected = projectedCmd.ExecuteScalar();
            if (projected is not null and not DBNull)
                return Convert.ToInt32(projected);
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            WITH current_rows AS (
                {BuildCurrentStateResolvedEntriesSql()}
            )
            SELECT COUNT(*)
            FROM current_rows
            WHERE song_id = @songId
              AND score <= @threshold
            """;
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("threshold", threshold);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // ── Song stats ───────────────────────────────────────────────────

    public int ComputeSongStats(Dictionary<string, int?>? maxScoresByInstrument = null, Dictionary<string, long>? realPopulation = null)
    {
        if (UseSnapshotOverlayWorkerReaders)
            return ComputeCurrentStateSongStats(maxScoresByInstrument, realPopulation);

        using var conn = _ds.OpenConnection();
        var prevCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using (var c = conn.CreateCommand()) { c.CommandText = "SELECT song_id, entry_count FROM song_stats WHERE instrument = @instrument"; c.Parameters.AddWithValue("instrument", Instrument); using var r = c.ExecuteReader(); while (r.Read()) prevCounts[r.GetString(0)] = r.GetInt32(1); }
        var freshCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using (var c = conn.CreateCommand()) { c.CommandText = "SELECT song_id, COUNT(*) FROM leaderboard_entries WHERE instrument = @instrument GROUP BY song_id"; c.Parameters.AddWithValue("instrument", Instrument); using var r = c.ExecuteReader(); while (r.Read()) freshCounts[r.GetString(0)] = r.GetInt32(1); }
        var allSongIds = new HashSet<string>(prevCounts.Keys.Concat(freshCounts.Keys), StringComparer.OrdinalIgnoreCase);
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO song_stats (song_id, instrument, entry_count, previous_entry_count, log_weight, max_score, computed_at) VALUES (@songId, @instrument, @entryCount, @prevCount, @logWeight, @maxScore, @now) ON CONFLICT(song_id, instrument) DO UPDATE SET previous_entry_count = song_stats.entry_count, entry_count = EXCLUDED.entry_count, log_weight = EXCLUDED.log_weight, max_score = EXCLUDED.max_score, computed_at = EXCLUDED.computed_at";
        var pSong = cmd.Parameters.Add("songId", NpgsqlTypes.NpgsqlDbType.Text); cmd.Parameters.AddWithValue("instrument", Instrument); var pEntry = cmd.Parameters.Add("entryCount", NpgsqlTypes.NpgsqlDbType.Integer); var pPrev = cmd.Parameters.Add("prevCount", NpgsqlTypes.NpgsqlDbType.Integer); var pLog = cmd.Parameters.Add("logWeight", NpgsqlTypes.NpgsqlDbType.Double); var pMax = cmd.Parameters.Add("maxScore", NpgsqlTypes.NpgsqlDbType.Integer); var pNow = cmd.Parameters.Add("now", NpgsqlTypes.NpgsqlDbType.TimestampTz); cmd.Prepare();
        int count = 0; var now = DateTime.UtcNow;
        foreach (var songId in allSongIds)
        {
            freshCounts.TryGetValue(songId, out var fresh); prevCounts.TryGetValue(songId, out var prev);
            long pop = realPopulation is not null && realPopulation.TryGetValue(songId, out var rp) && rp > 0 ? rp : 0;
            int entryCount = Math.Max(Math.Max(fresh, prev), (int)pop);
            double logWeight = entryCount > 0 ? Math.Log2(entryCount) : 0.0;
            int? maxScore = maxScoresByInstrument is not null && maxScoresByInstrument.TryGetValue(songId, out var ms) ? ms : null;
            pSong.Value = songId; pEntry.Value = entryCount; pPrev.Value = prev; pLog.Value = logWeight; pMax.Value = (object?)maxScore ?? DBNull.Value; pNow.Value = now;
            cmd.ExecuteNonQuery(); count++;
        }
        tx.Commit();
        return count;
    }

    public int ComputeCurrentStateSongStats(
        Dictionary<string, int?>? maxScoresByInstrument = null,
        IReadOnlyDictionary<string, long>? realPopulation = null,
        bool preserveExistingEntryCount = true)
    {
        using var conn = _ds.OpenConnection();
        using var tx = conn.BeginTransaction();
        var count = ComputeCurrentStateSongStats(
            maxScoresByInstrument,
            realPopulation,
            conn,
            tx,
            preserveExistingEntryCount);
        tx.Commit();
        return count;
    }

    public int ComputeCurrentStateSongStats(
        Dictionary<string, int?>? maxScoresByInstrument,
        IReadOnlyDictionary<string, long>? realPopulation,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        bool preserveExistingEntryCount = true)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (!ReferenceEquals(transaction.Connection, connection))
        {
            throw new ArgumentException(
                "The song-stats transaction must belong to the supplied connection.",
                nameof(transaction));
        }
        var prevCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using (var c = connection.CreateCommand()) { c.Transaction = transaction; c.CommandText = "SELECT song_id, entry_count FROM song_stats WHERE instrument = @instrument"; c.Parameters.AddWithValue("instrument", Instrument); using var r = c.ExecuteReader(); while (r.Read()) prevCounts[r.GetString(0)] = r.GetInt32(1); }
        var freshCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using (var c = connection.CreateCommand())
        {
            c.Transaction = transaction;
            c.CommandText = BuildCurrentStateAllSongCountsSql();
            c.Parameters.AddWithValue("instrument", Instrument);
            using var r = c.ExecuteReader();
            while (r.Read())
                freshCounts[r.GetString(0)] = r.GetInt32(1);
        }
        var allSongIds = new HashSet<string>(prevCounts.Keys.Concat(freshCounts.Keys), StringComparer.OrdinalIgnoreCase);
        using var cmd = connection.CreateCommand(); cmd.Transaction = transaction;
        cmd.CommandText = "INSERT INTO song_stats (song_id, instrument, entry_count, previous_entry_count, log_weight, max_score, computed_at) VALUES (@songId, @instrument, @entryCount, @prevCount, @logWeight, @maxScore, @now) ON CONFLICT(song_id, instrument) DO UPDATE SET previous_entry_count = song_stats.entry_count, entry_count = EXCLUDED.entry_count, log_weight = EXCLUDED.log_weight, max_score = EXCLUDED.max_score, computed_at = EXCLUDED.computed_at";
        var pSong = cmd.Parameters.Add("songId", NpgsqlTypes.NpgsqlDbType.Text); cmd.Parameters.AddWithValue("instrument", Instrument); var pEntry = cmd.Parameters.Add("entryCount", NpgsqlTypes.NpgsqlDbType.Integer); var pPrev = cmd.Parameters.Add("prevCount", NpgsqlTypes.NpgsqlDbType.Integer); var pLog = cmd.Parameters.Add("logWeight", NpgsqlTypes.NpgsqlDbType.Double); var pMax = cmd.Parameters.Add("maxScore", NpgsqlTypes.NpgsqlDbType.Integer); var pNow = cmd.Parameters.Add("now", NpgsqlTypes.NpgsqlDbType.TimestampTz); cmd.Prepare();
        int count = 0; var now = DateTime.UtcNow;
        foreach (var songId in allSongIds)
        {
            freshCounts.TryGetValue(songId, out var fresh); prevCounts.TryGetValue(songId, out var prev);
            long pop = realPopulation is not null && realPopulation.TryGetValue(songId, out var rp) && rp > 0 ? rp : 0;
            int entryCount = Math.Max(
                fresh,
                checked((int)pop));
            if (preserveExistingEntryCount)
                entryCount = Math.Max(entryCount, prev);
            double logWeight = entryCount > 0 ? Math.Log2(entryCount) : 0.0;
            int? maxScore = maxScoresByInstrument is not null && maxScoresByInstrument.TryGetValue(songId, out var ms) ? ms : null;
            pSong.Value = songId; pEntry.Value = entryCount; pPrev.Value = prev; pLog.Value = logWeight; pMax.Value = (object?)maxScore ?? DBNull.Value; pNow.Value = now;
            cmd.ExecuteNonQuery(); count++;
        }
        return count;
    }

    public int ReplaceCurrentStateSongStatsForMaxScoreMaintenance(
        IReadOnlyDictionary<string, int?> maxScoresByInstrument,
        IReadOnlyDictionary<string, long> publicationPopulation,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(maxScoresByInstrument);
        ArgumentNullException.ThrowIfNull(publicationPopulation);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (!ReferenceEquals(transaction.Connection, connection))
        {
            throw new ArgumentException(
                "The maintenance song-stats transaction must belong to the supplied connection.",
                nameof(transaction));
        }

        var scopeSongIds = publicationPopulation.Keys
            .OrderBy(songId => songId, StringComparer.Ordinal)
            .ToArray();
        if (scopeSongIds.Length == 0)
        {
            throw new InvalidOperationException(
                $"Max-score maintenance has no frozen published scopes for {Instrument}.");
        }
        foreach (var (songId, population) in publicationPopulation)
        {
            if (string.IsNullOrWhiteSpace(songId)
                || population is < 0 or > int.MaxValue)
            {
                throw new InvalidOperationException(
                    $"Max-score maintenance population is invalid for {songId}/{Instrument}.");
            }
        }

        var previousCounts = new Dictionary<string, int>(
            StringComparer.OrdinalIgnoreCase);
        using (var previous = connection.CreateCommand())
        {
            previous.Transaction = transaction;
            previous.CommandText = """
                SELECT song_id, entry_count
                FROM song_stats
                WHERE instrument = @instrument
                """;
            previous.Parameters.AddWithValue(
                "instrument",
                Instrument);
            using var reader = previous.ExecuteReader();
            while (reader.Read())
                previousCounts[reader.GetString(0)] = reader.GetInt32(1);
        }

        var resolvedCounts = new Dictionary<string, int>(
            StringComparer.OrdinalIgnoreCase);
        using (var current = connection.CreateCommand())
        {
            current.Transaction = transaction;
            current.CommandText = BuildCurrentStateAllSongCountsSql();
            current.Parameters.AddWithValue(
                "instrument",
                Instrument);
            using var reader = current.ExecuteReader();
            while (reader.Read())
            {
                var songId = reader.GetString(0);
                if (!publicationPopulation.ContainsKey(songId))
                {
                    throw new InvalidOperationException(
                        $"Resolved max-score ranking scope {songId}/{Instrument} is absent from the frozen publication population.");
                }
                resolvedCounts[songId] = reader.GetInt32(1);
            }
        }

        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = """
                DELETE FROM song_stats
                WHERE instrument = @instrument
                  AND NOT (song_id = ANY(@songIds))
                """;
            delete.Parameters.AddWithValue(
                "instrument",
                Instrument);
            delete.Parameters.Add(
                "songIds",
                NpgsqlTypes.NpgsqlDbType.Array
                | NpgsqlTypes.NpgsqlDbType.Text).Value =
                scopeSongIds;
            delete.ExecuteNonQuery();
        }

        using var upsert = connection.CreateCommand();
        upsert.Transaction = transaction;
        upsert.CommandText = """
            INSERT INTO song_stats (
                song_id,
                instrument,
                entry_count,
                previous_entry_count,
                log_weight,
                max_score,
                computed_at)
            VALUES (
                @songId,
                @instrument,
                @entryCount,
                @previousEntryCount,
                @logWeight,
                @maxScore,
                @computedAt)
            ON CONFLICT(song_id, instrument) DO UPDATE SET
                previous_entry_count = song_stats.entry_count,
                entry_count = EXCLUDED.entry_count,
                log_weight = EXCLUDED.log_weight,
                max_score = EXCLUDED.max_score,
                computed_at = EXCLUDED.computed_at
            """;
        var songParameter = upsert.Parameters.Add(
            "songId",
            NpgsqlTypes.NpgsqlDbType.Text);
        upsert.Parameters.AddWithValue(
            "instrument",
            Instrument);
        var entryParameter = upsert.Parameters.Add(
            "entryCount",
            NpgsqlTypes.NpgsqlDbType.Integer);
        var previousParameter = upsert.Parameters.Add(
            "previousEntryCount",
            NpgsqlTypes.NpgsqlDbType.Integer);
        var weightParameter = upsert.Parameters.Add(
            "logWeight",
            NpgsqlTypes.NpgsqlDbType.Double);
        var maxParameter = upsert.Parameters.Add(
            "maxScore",
            NpgsqlTypes.NpgsqlDbType.Integer);
        var computedAtParameter = upsert.Parameters.Add(
            "computedAt",
            NpgsqlTypes.NpgsqlDbType.TimestampTz);
        upsert.Prepare();

        var computedAt = DateTime.UtcNow;
        foreach (var songId in scopeSongIds)
        {
            resolvedCounts.TryGetValue(songId, out var resolvedCount);
            previousCounts.TryGetValue(songId, out var previousCount);
            var entryCount = Math.Max(
                resolvedCount,
                checked((int)publicationPopulation[songId]));
            maxScoresByInstrument.TryGetValue(
                songId,
                out var maxScore);
            songParameter.Value = songId;
            entryParameter.Value = entryCount;
            previousParameter.Value = previousCount;
            weightParameter.Value =
                entryCount > 0 ? Math.Log2(entryCount) : 0.0;
            maxParameter.Value =
                (object?)maxScore ?? DBNull.Value;
            computedAtParameter.Value = computedAt;
            upsert.ExecuteNonQuery();
        }

        return scopeSongIds.Length;
    }

    public List<(string AccountId, string SongId)> GetOverThresholdEntries()
    {
        if (UseSnapshotOverlayWorkerReaders)
            return GetCurrentStateOverThresholdEntries();

        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT le.account_id, ss.song_id
            FROM {GetPartitionName("song_stats")} ss
            CROSS JOIN LATERAL (
                SELECT le.account_id
                FROM {GetPartitionName("leaderboard_entries")} le
                WHERE le.song_id = ss.song_id
                  AND le.score > FLOOR(ss.max_score * 1.05)::INTEGER
                ORDER BY le.score DESC
            ) le
            WHERE ss.max_score IS NOT NULL";

        var list = new List<(string, string)>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add((r.GetString(0), r.GetString(1)));
        return list;
    }

    public List<(string AccountId, string SongId)> GetCurrentStateOverThresholdEntries()
    {
        using var conn = _ds.OpenConnection();
        using var tx = conn.BeginTransaction();
        var result =
            GetCurrentStateOverThresholdEntries(conn, tx);
        tx.Commit();
        return result;
    }

    public List<(string AccountId, string SongId)>
        GetCurrentStateOverThresholdEntries(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (!ReferenceEquals(transaction.Connection, connection))
        {
            throw new ArgumentException(
                "The over-threshold transaction must belong to the supplied connection.",
                nameof(transaction));
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            WITH current_rows AS (
                {BuildCurrentStateResolvedEntriesSql()}
            )
            SELECT current_rows.account_id, ss.song_id
            FROM {GetPartitionName("song_stats")} ss
            JOIN current_rows ON current_rows.song_id = ss.song_id
            WHERE ss.max_score IS NOT NULL
              AND current_rows.score > FLOOR(ss.max_score * 1.05)::INTEGER
            ORDER BY ss.song_id, current_rows.score DESC
            """;
        cmd.Parameters.AddWithValue("instrument", Instrument);

        var list = new List<(string, string)>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add((r.GetString(0), r.GetString(1)));
        return list;
    }

    public void PopulateValidScoreOverrides(IReadOnlyList<(string SongId, string AccountId, int Score, int? Accuracy, bool? IsFullCombo, int? Stars)> overrides)
    {
        using var conn = _ds.OpenConnection(); using var tx = conn.BeginTransaction();
        PopulateValidScoreOverrides(overrides, conn, tx);
        tx.Commit();
    }

    public void PopulateValidScoreOverrides(
        IReadOnlyList<(string SongId, string AccountId, int Score, int? Accuracy, bool? IsFullCombo, int? Stars)> overrides,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (!ReferenceEquals(transaction.Connection, connection))
        {
            throw new ArgumentException(
                "The score-override transaction must belong to the supplied connection.",
                nameof(transaction));
        }
        using (var c = connection.CreateCommand()) { c.Transaction = transaction; var pName = GetPartitionName("valid_score_overrides"); c.CommandText = $"TRUNCATE {pName}"; c.ExecuteNonQuery(); }
        if (overrides.Count > 0) { using var c = connection.CreateCommand(); c.Transaction = transaction; c.CommandText = "INSERT INTO valid_score_overrides (song_id, instrument, account_id, score, accuracy, is_full_combo, stars) VALUES (@songId, @instrument, @accountId, @score, @accuracy, @fc, @stars)"; var pSong = c.Parameters.Add("songId", NpgsqlTypes.NpgsqlDbType.Text); c.Parameters.AddWithValue("instrument", Instrument); var pAcct = c.Parameters.Add("accountId", NpgsqlTypes.NpgsqlDbType.Text); var pScore = c.Parameters.Add("score", NpgsqlTypes.NpgsqlDbType.Integer); var pAcc = c.Parameters.Add("accuracy", NpgsqlTypes.NpgsqlDbType.Integer); var pFc = c.Parameters.Add("fc", NpgsqlTypes.NpgsqlDbType.Boolean); var pStars = c.Parameters.Add("stars", NpgsqlTypes.NpgsqlDbType.Integer); c.Prepare(); foreach (var o in overrides) { pSong.Value = o.SongId; pAcct.Value = o.AccountId; pScore.Value = o.Score; pAcc.Value = (object?)o.Accuracy ?? DBNull.Value; pFc.Value = (object?)o.IsFullCombo ?? DBNull.Value; pStars.Value = (object?)o.Stars ?? DBNull.Value; c.ExecuteNonQuery(); } }
    }

    // ── Account rankings ─────────────────────────────────────────────

    public int ComputeAccountRankings(int totalChartedSongs, int credibilityThreshold = 50, double populationMedian = 0.5, double thresholdMultiplier = 1.05)
    {
        using var conn = _ds.OpenConnection(); using var tx = conn.BeginTransaction();
        // TRUNCATE the partition directly — instant, no dead tuples, no vacuum needed
        using (var c = conn.CreateCommand()) { c.Transaction = tx; c.CommandText = $"TRUNCATE {GetPartitionName("account_rankings")}"; c.ExecuteNonQuery(); }
        using var cmd = conn.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandTimeout = 0;
        var computedAt = DateTime.UtcNow;
        cmd.CommandText =
            "WITH ValidEntries AS (" +
            "SELECT le.song_id, le.account_id, le.score, le.accuracy, le.is_full_combo, le.stars, COALESCE(NULLIF(le.api_rank, 0), le.rank) AS effective_rank, ss.entry_count, ss.log_weight, ss.max_score FROM leaderboard_entries le JOIN song_stats ss ON ss.song_id = le.song_id AND ss.instrument = le.instrument WHERE le.instrument = @instrument AND le.score <= COALESCE(FLOOR(ss.max_score * @threshold)::INTEGER, le.score + 1) AND ss.entry_count > 0 AND COALESCE(NULLIF(le.api_rank, 0), le.rank) > 0 " +
            "UNION ALL " +
            "SELECT vso.song_id, vso.account_id, vso.score, COALESCE(vso.accuracy, 0), COALESCE(vso.is_full_combo, false), COALESCE(vso.stars, 0), (SELECT COUNT(*) + 1 FROM leaderboard_entries le2 JOIN song_stats ss2 ON ss2.song_id = le2.song_id AND ss2.instrument = le2.instrument WHERE le2.song_id = vso.song_id AND le2.instrument = @instrument AND le2.score > vso.score AND le2.score <= COALESCE(FLOOR(ss2.max_score * @threshold)::INTEGER, le2.score + 1) AND le2.account_id != vso.account_id), ss.entry_count, ss.log_weight, ss.max_score FROM valid_score_overrides vso JOIN song_stats ss ON ss.song_id = vso.song_id AND ss.instrument = vso.instrument WHERE vso.instrument = @instrument AND ss.entry_count > 0), " +
            "Aggregated AS (" +
            "SELECT v.account_id, COUNT(*) AS songs_played, @totalCharted AS total_charted_songs, CAST(COUNT(*) AS DOUBLE PRECISION) / @totalCharted AS coverage, AVG(CAST(v.effective_rank AS DOUBLE PRECISION) / v.entry_count) AS raw_skill_rating, SUM((CAST(v.effective_rank AS DOUBLE PRECISION) / v.entry_count) * v.log_weight) / NULLIF(SUM(v.log_weight), 0) AS weighted_rating, CAST(SUM(CASE WHEN v.is_full_combo THEN 1 ELSE 0 END) AS DOUBLE PRECISION) / @totalCharted AS fc_rate, SUM(v.score) AS total_score, AVG(CASE WHEN v.max_score IS NOT NULL AND v.max_score > 0 THEN LEAST(CAST(v.score AS DOUBLE PRECISION) / v.max_score, @threshold) ELSE NULL END) AS max_score_percent, AVG(v.accuracy) AS avg_accuracy, SUM(CASE WHEN v.is_full_combo THEN 1 ELSE 0 END) AS full_combo_count, AVG(v.stars) AS avg_stars, MIN(v.effective_rank) AS best_rank, AVG(CAST(v.effective_rank AS DOUBLE PRECISION)) AS avg_rank FROM ValidEntries v GROUP BY v.account_id), " +
            "WithBayesian AS (SELECT *, (songs_played * raw_skill_rating + @m * @C) / (songs_played + @m) AS adjusted_skill_rating, (songs_played * COALESCE(weighted_rating, 1.0) + @m * @C) / (songs_played + @m) AS adjusted_weighted_rating, (songs_played * COALESCE(max_score_percent, 0.5) + @m * @C) / (songs_played + @m) AS adjusted_max_score_percent FROM Aggregated), " +
            "Ranked AS (SELECT *, ROW_NUMBER() OVER (ORDER BY adjusted_skill_rating ASC, songs_played DESC, total_score DESC, full_combo_count DESC, account_id ASC) AS adjusted_skill_rank, ROW_NUMBER() OVER (ORDER BY adjusted_weighted_rating ASC, songs_played DESC, total_score DESC, full_combo_count DESC, account_id ASC) AS weighted_rank, ROW_NUMBER() OVER (ORDER BY fc_rate DESC, total_score DESC, songs_played DESC, adjusted_skill_rating ASC, account_id ASC) AS fc_rate_rank, ROW_NUMBER() OVER (ORDER BY total_score DESC, songs_played DESC, adjusted_skill_rating ASC, account_id ASC) AS total_score_rank, ROW_NUMBER() OVER (ORDER BY adjusted_max_score_percent DESC, songs_played DESC, adjusted_skill_rating ASC, account_id ASC) AS max_score_percent_rank FROM WithBayesian) " +
            "INSERT INTO account_rankings (account_id, instrument, songs_played, total_charted_songs, coverage, raw_skill_rating, adjusted_skill_rating, adjusted_skill_rank, weighted_rating, weighted_rank, fc_rate, fc_rate_rank, total_score, total_score_rank, max_score_percent, max_score_percent_rank, avg_accuracy, full_combo_count, avg_stars, best_rank, avg_rank, raw_max_score_percent, raw_weighted_rating, computed_at) " +
            "SELECT account_id, @instrument, songs_played, total_charted_songs, coverage, raw_skill_rating, adjusted_skill_rating, adjusted_skill_rank, adjusted_weighted_rating, weighted_rank, fc_rate, fc_rate_rank, total_score, total_score_rank, adjusted_max_score_percent, max_score_percent_rank, avg_accuracy, full_combo_count, avg_stars, best_rank, avg_rank, max_score_percent, weighted_rating, @now FROM Ranked";
        cmd.Parameters.AddWithValue("instrument", Instrument); cmd.Parameters.AddWithValue("totalCharted", totalChartedSongs); cmd.Parameters.AddWithValue("m", credibilityThreshold); cmd.Parameters.AddWithValue("C", populationMedian); cmd.Parameters.AddWithValue("threshold", thresholdMultiplier); cmd.Parameters.AddWithValue("now", computedAt);
        int rows = cmd.ExecuteNonQuery();
        UpsertAccountRankingStats(conn, tx, rows, computedAt);
        tx.Commit();
        return rows;
    }

    public int SnapshotRankHistory(int retentionDays = DatabaseMaintenanceOptions.DefaultRankHistoryRetentionDays, bool cleanupRetention = true, bool useLatestState = false)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        // The latest-state path relies on ON CONFLICT, so legacy schemas without the
        // rank_history primary key always take the original path.
        useLatestState &= _rankHistoryHasPrimaryKey.Value;
        if (useLatestState)
            RankHistoryLatestStateSchema.Ensure(_ds);

        using var conn = _ds.OpenConnection();
        using var tx = conn.BeginTransaction();
        if (useLatestState)
        {
            var latestRows = SnapshotRankHistoryFromLatestState(conn, tx, today);
            tx.Commit();
            if (cleanupRetention)
                CleanupRankHistoryRetention(retentionDays);
            return latestRows;
        }

        // Legacy databases created before rank_history gained its PK cannot rely on
        // ON CONFLICT for same-day reruns, so keep the delete-and-reinsert path only
        // for that schema shape. Modern tables can compare against today's latest row
        // directly and avoid rewriting the whole day on idempotent reruns.
        if (!_rankHistoryHasPrimaryKey.Value)
        {
            using var c = conn.CreateCommand();
            c.Transaction = tx;
            c.CommandText = "DELETE FROM rank_history WHERE instrument = @instrument AND snapshot_date = @today";
            c.Parameters.AddWithValue("instrument", Instrument);
            c.Parameters.AddWithValue("today", today);
            c.ExecuteNonQuery();
        }

        // Step A: Build temp table of each account's latest snapshot.
        using (var c = conn.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = _rankHistoryHasPrimaryKey.Value
                ? @"
                    CREATE TEMP TABLE _latest_ranks ON COMMIT DROP AS
                    SELECT
                        history.account_id,
                        history.adjusted_skill_rank,
                        history.weighted_rank,
                        history.fc_rate_rank,
                        history.total_score_rank,
                        history.max_score_percent_rank,
                        history.adjusted_skill_rating,
                        history.weighted_rating,
                        history.fc_rate,
                        history.total_score,
                        history.max_score_percent,
                        history.songs_played,
                        history.coverage,
                        history.full_combo_count,
                        history.raw_max_score_percent,
                        history.raw_weighted_rating,
                        history.raw_skill_rating
                    FROM rank_history history
                    JOIN (
                        SELECT account_id, MAX(snapshot_date) AS snapshot_date
                        FROM rank_history
                        WHERE instrument = @instrument
                        GROUP BY account_id
                    ) latest
                      ON latest.account_id = history.account_id
                     AND latest.snapshot_date = history.snapshot_date
                    WHERE history.instrument = @instrument"
                : @"
                    CREATE TEMP TABLE _latest_ranks ON COMMIT DROP AS
                    SELECT DISTINCT ON (account_id)
                        account_id, adjusted_skill_rank, weighted_rank, fc_rate_rank,
                        total_score_rank, max_score_percent_rank,
                        adjusted_skill_rating, weighted_rating, fc_rate, total_score,
                        max_score_percent, songs_played, coverage, full_combo_count,
                        raw_max_score_percent, raw_weighted_rating, raw_skill_rating
                    FROM rank_history
                    WHERE instrument = @instrument
                    ORDER BY account_id, snapshot_date DESC";
            c.Parameters.AddWithValue("instrument", Instrument);
            c.ExecuteNonQuery();
        }

        // Step B: Insert only changed or new accounts. On modern schemas this also
        // updates today's row in place when rankings change later the same day.
        using (var c = conn.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = @"
                INSERT INTO rank_history (account_id, instrument, snapshot_date,
                    snapshot_taken_at,
                    adjusted_skill_rank, weighted_rank, fc_rate_rank, total_score_rank, max_score_percent_rank,
                    adjusted_skill_rating, weighted_rating, fc_rate, total_score, max_score_percent,
                    songs_played, coverage, full_combo_count, raw_max_score_percent,
                    raw_weighted_rating, raw_skill_rating, schema_version)
                SELECT ar.account_id, @instrument, @today,
                    ar.computed_at,
                    ar.adjusted_skill_rank, ar.weighted_rank, ar.fc_rate_rank, ar.total_score_rank, ar.max_score_percent_rank,
                    ar.adjusted_skill_rating, ar.weighted_rating, ar.fc_rate, ar.total_score, ar.max_score_percent,
                    ar.songs_played, ar.coverage, ar.full_combo_count, ar.raw_max_score_percent,
                    ar.raw_weighted_rating, ar.raw_skill_rating, 2
                FROM account_rankings ar
                LEFT JOIN _latest_ranks lr ON lr.account_id = ar.account_id
                WHERE ar.instrument = @instrument
                  AND (
                    lr.account_id IS NULL
                    OR lr.adjusted_skill_rank IS DISTINCT FROM ar.adjusted_skill_rank
                    OR lr.weighted_rank IS DISTINCT FROM ar.weighted_rank
                    OR lr.fc_rate_rank IS DISTINCT FROM ar.fc_rate_rank
                    OR lr.total_score_rank IS DISTINCT FROM ar.total_score_rank
                    OR lr.max_score_percent_rank IS DISTINCT FROM ar.max_score_percent_rank
                    OR lr.adjusted_skill_rating IS DISTINCT FROM ar.adjusted_skill_rating
                    OR lr.weighted_rating IS DISTINCT FROM ar.weighted_rating
                    OR lr.fc_rate IS DISTINCT FROM ar.fc_rate
                    OR lr.total_score IS DISTINCT FROM ar.total_score
                    OR lr.max_score_percent IS DISTINCT FROM ar.max_score_percent
                    OR lr.songs_played IS DISTINCT FROM ar.songs_played
                    OR lr.coverage IS DISTINCT FROM ar.coverage
                    OR lr.full_combo_count IS DISTINCT FROM ar.full_combo_count
                    OR lr.raw_max_score_percent IS DISTINCT FROM ar.raw_max_score_percent
                  )
                ON CONFLICT (account_id, instrument, snapshot_date) DO UPDATE SET
                                        snapshot_taken_at = EXCLUDED.snapshot_taken_at,
                    adjusted_skill_rank = EXCLUDED.adjusted_skill_rank,
                    weighted_rank = EXCLUDED.weighted_rank,
                    fc_rate_rank = EXCLUDED.fc_rate_rank,
                    total_score_rank = EXCLUDED.total_score_rank,
                    max_score_percent_rank = EXCLUDED.max_score_percent_rank,
                    adjusted_skill_rating = EXCLUDED.adjusted_skill_rating,
                    weighted_rating = EXCLUDED.weighted_rating,
                    fc_rate = EXCLUDED.fc_rate,
                    total_score = EXCLUDED.total_score,
                    max_score_percent = EXCLUDED.max_score_percent,
                    songs_played = EXCLUDED.songs_played,
                    coverage = EXCLUDED.coverage,
                    full_combo_count = EXCLUDED.full_combo_count,
                    raw_max_score_percent = EXCLUDED.raw_max_score_percent,
                    raw_weighted_rating = EXCLUDED.raw_weighted_rating,
                    raw_skill_rating = EXCLUDED.raw_skill_rating,
                    schema_version = EXCLUDED.schema_version";
            c.Parameters.AddWithValue("today", today);
            c.Parameters.AddWithValue("instrument", Instrument);
            c.ExecuteNonQuery();
        }

        UpsertRankHistorySnapshotStats(conn, tx, today);

        int rows;
        using (var c = conn.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = "SELECT COUNT(*) FROM rank_history WHERE instrument = @instrument AND snapshot_date = @today";
            c.Parameters.AddWithValue("instrument", Instrument);
            c.Parameters.AddWithValue("today", today);
            rows = Convert.ToInt32(c.ExecuteScalar());
        }

        RankHistoryLatestStateSchema.Invalidate(conn, tx, Instrument);
        tx.Commit();

        if (cleanupRetention)
            CleanupRankHistoryRetention(retentionDays);

        return rows;
    }

    private const string RankHistoryChangeConditionsSql = """
              (
                lr.account_id IS NULL
                OR lr.adjusted_skill_rank IS DISTINCT FROM ar.adjusted_skill_rank
                OR lr.weighted_rank IS DISTINCT FROM ar.weighted_rank
                OR lr.fc_rate_rank IS DISTINCT FROM ar.fc_rate_rank
                OR lr.total_score_rank IS DISTINCT FROM ar.total_score_rank
                OR lr.max_score_percent_rank IS DISTINCT FROM ar.max_score_percent_rank
                OR lr.adjusted_skill_rating IS DISTINCT FROM ar.adjusted_skill_rating
                OR lr.weighted_rating IS DISTINCT FROM ar.weighted_rating
                OR lr.fc_rate IS DISTINCT FROM ar.fc_rate
                OR lr.total_score IS DISTINCT FROM ar.total_score
                OR lr.max_score_percent IS DISTINCT FROM ar.max_score_percent
                OR lr.songs_played IS DISTINCT FROM ar.songs_played
                OR lr.coverage IS DISTINCT FROM ar.coverage
                OR lr.full_combo_count IS DISTINCT FROM ar.full_combo_count
                OR lr.raw_max_score_percent IS DISTINCT FROM ar.raw_max_score_percent
              )
        """;

    private const string RankHistoryColumnsSql = """
        account_id, instrument, snapshot_date, snapshot_taken_at,
        adjusted_skill_rank, weighted_rank, fc_rate_rank, total_score_rank, max_score_percent_rank,
        adjusted_skill_rating, weighted_rating, fc_rate, total_score, max_score_percent,
        songs_played, coverage, full_combo_count, raw_max_score_percent,
        raw_weighted_rating, raw_skill_rating, schema_version
        """;

    /// <summary>
    /// Snapshot path that compares against <c>rank_history_latest</c> instead of
    /// scanning the instrument's whole history. The first run for a scope that is
    /// not ready rebuilds the latest rows from history with the original scan.
    /// Writes go in account order: the day's first snapshot then lays its rows out
    /// in primary-key order, and that day's later snapshots update them in the same
    /// order instead of at random heap and index pages.
    /// </summary>
    private int SnapshotRankHistoryFromLatestState(NpgsqlConnection conn, NpgsqlTransaction tx, DateOnly today)
    {
        var ready = RankHistoryLatestStateSchema.LockAndReadReady(conn, tx, Instrument);
        if (!ready)
        {
            using var rebuild = conn.CreateCommand();
            rebuild.Transaction = tx;
            rebuild.CommandTimeout = 0;
            rebuild.CommandText = $"""
                DELETE FROM rank_history_latest WHERE instrument = @instrument;

                INSERT INTO rank_history_latest ({RankHistoryColumnsSql})
                SELECT {RankHistoryColumnsSql}
                FROM rank_history history
                WHERE history.instrument = @instrument
                  AND (history.account_id, history.snapshot_date) IN (
                      SELECT account_id, MAX(snapshot_date)
                      FROM rank_history
                      WHERE instrument = @instrument
                      GROUP BY account_id);
                """;
            rebuild.Parameters.AddWithValue("instrument", Instrument);
            rebuild.ExecuteNonQuery();
        }

        using (var c = conn.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandTimeout = 0;
            c.CommandText = $"""
                CREATE TEMP TABLE _rank_history_changes ON COMMIT DROP AS
                SELECT ar.account_id, @instrument::TEXT AS instrument, @today::DATE AS snapshot_date,
                    ar.computed_at AS snapshot_taken_at,
                    ar.adjusted_skill_rank, ar.weighted_rank, ar.fc_rate_rank, ar.total_score_rank, ar.max_score_percent_rank,
                    ar.adjusted_skill_rating, ar.weighted_rating, ar.fc_rate, ar.total_score, ar.max_score_percent,
                    ar.songs_played, ar.coverage, ar.full_combo_count, ar.raw_max_score_percent,
                    ar.raw_weighted_rating, ar.raw_skill_rating, 2::SMALLINT AS schema_version
                FROM account_rankings ar
                LEFT JOIN rank_history_latest lr
                  ON lr.instrument = @instrument AND lr.account_id = ar.account_id
                WHERE ar.instrument = @instrument
                  AND {RankHistoryChangeConditionsSql};

                INSERT INTO rank_history ({RankHistoryColumnsSql})
                SELECT {RankHistoryColumnsSql} FROM _rank_history_changes
                ORDER BY account_id
                ON CONFLICT (account_id, instrument, snapshot_date) DO UPDATE SET
                    snapshot_taken_at = EXCLUDED.snapshot_taken_at,
                    adjusted_skill_rank = EXCLUDED.adjusted_skill_rank,
                    weighted_rank = EXCLUDED.weighted_rank,
                    fc_rate_rank = EXCLUDED.fc_rate_rank,
                    total_score_rank = EXCLUDED.total_score_rank,
                    max_score_percent_rank = EXCLUDED.max_score_percent_rank,
                    adjusted_skill_rating = EXCLUDED.adjusted_skill_rating,
                    weighted_rating = EXCLUDED.weighted_rating,
                    fc_rate = EXCLUDED.fc_rate,
                    total_score = EXCLUDED.total_score,
                    max_score_percent = EXCLUDED.max_score_percent,
                    songs_played = EXCLUDED.songs_played,
                    coverage = EXCLUDED.coverage,
                    full_combo_count = EXCLUDED.full_combo_count,
                    raw_max_score_percent = EXCLUDED.raw_max_score_percent,
                    raw_weighted_rating = EXCLUDED.raw_weighted_rating,
                    raw_skill_rating = EXCLUDED.raw_skill_rating,
                    schema_version = EXCLUDED.schema_version;

                INSERT INTO rank_history_latest ({RankHistoryColumnsSql})
                SELECT {RankHistoryColumnsSql} FROM _rank_history_changes
                ORDER BY account_id
                ON CONFLICT (instrument, account_id) DO UPDATE SET
                    snapshot_date = EXCLUDED.snapshot_date,
                    snapshot_taken_at = EXCLUDED.snapshot_taken_at,
                    adjusted_skill_rank = EXCLUDED.adjusted_skill_rank,
                    weighted_rank = EXCLUDED.weighted_rank,
                    fc_rate_rank = EXCLUDED.fc_rate_rank,
                    total_score_rank = EXCLUDED.total_score_rank,
                    max_score_percent_rank = EXCLUDED.max_score_percent_rank,
                    adjusted_skill_rating = EXCLUDED.adjusted_skill_rating,
                    weighted_rating = EXCLUDED.weighted_rating,
                    fc_rate = EXCLUDED.fc_rate,
                    total_score = EXCLUDED.total_score,
                    max_score_percent = EXCLUDED.max_score_percent,
                    songs_played = EXCLUDED.songs_played,
                    coverage = EXCLUDED.coverage,
                    full_combo_count = EXCLUDED.full_combo_count,
                    raw_max_score_percent = EXCLUDED.raw_max_score_percent,
                    raw_weighted_rating = EXCLUDED.raw_weighted_rating,
                    raw_skill_rating = EXCLUDED.raw_skill_rating,
                    schema_version = EXCLUDED.schema_version
                WHERE EXCLUDED.snapshot_date >= rank_history_latest.snapshot_date;
                """;
            c.Parameters.AddWithValue("instrument", Instrument);
            c.Parameters.AddWithValue("today", today);
            c.ExecuteNonQuery();
        }

        RankHistoryLatestStateSchema.MarkReady(conn, tx, Instrument, rebuilt: !ready);
        UpsertRankHistorySnapshotStats(conn, tx, today);

        using var count = conn.CreateCommand();
        count.Transaction = tx;
        count.CommandText = "SELECT COUNT(*) FROM rank_history_latest WHERE instrument = @instrument AND snapshot_date = @today";
        count.Parameters.AddWithValue("instrument", Instrument);
        count.Parameters.AddWithValue("today", today);
        return Convert.ToInt32(count.ExecuteScalar());
    }

    public int CleanupRankHistoryRetention(
        int retentionDays = DatabaseMaintenanceOptions.DefaultRankHistoryRetentionDays,
        int commandTimeoutSeconds = 0)
    {
        if (retentionDays <= 0)
            return 0;

        var cutoff = RankHistoryRetention.Cutoff(retentionDays);
        var scope = RankHistoryRetention.SoloScope(Instrument);

        using var conn = _ds.OpenConnection();
        using var tx = conn.BeginTransaction();
        var decision = RankHistoryRetention.Decide(
            conn,
            tx,
            scope,
            GetPartitionName("rank_history"),
            cutoff);
        if (decision == RankHistoryRetention.RetentionDecision.UpToDate)
            return 0;
        if (decision == RankHistoryRetention.RetentionDecision.NeedsRewrite)
        {
            _log.LogWarning(
                "Rank history retention for {Instrument} is not initialized and the table is large; run tools/postgres-rank-history-retention-rewrite.py instead of deleting it row by row.",
                Instrument);
            return 0;
        }

        // Keep every row after the cutoff and each account's newest row at or
        // before it; delete the older rows that a newer kept row supersedes.
        using var c = conn.CreateCommand();
        c.Transaction = tx;
        c.CommandTimeout = Math.Max(0, commandTimeoutSeconds);
        c.CommandText = @"
            DELETE FROM rank_history rh
            WHERE rh.instrument = @instrument
              AND rh.snapshot_date < @cutoff
              AND EXISTS (
                  SELECT 1
                  FROM rank_history newer
                  WHERE newer.instrument = @instrument
                    AND newer.account_id = rh.account_id
                    AND newer.snapshot_date > rh.snapshot_date
                    AND newer.snapshot_date <= @cutoff)";
        c.Parameters.AddWithValue("instrument", Instrument);
        c.Parameters.Add("cutoff", NpgsqlDbType.Date).Value = cutoff;
        var deleted = c.ExecuteNonQuery();
        RankHistoryRetention.RecordRetainedCutoff(conn, tx, scope, cutoff);
        tx.Commit();

        if (deleted > 0)
            _log.LogDebug("Trimmed {DeletedCount} retained rank_history rows for {Instrument}.", deleted, Instrument);

        return deleted;
    }

    /// <summary>Reads rankings, optionally without backfilling the count cache on read-only connections.</summary>
    public (List<AccountRankingDto> Entries, int TotalCount) GetAccountRankings(string rankBy = "adjusted", int page = 1, int pageSize = 50, bool cacheRankedCount = true)
    {
        var (col, dir) = RankByColumn(rankBy);
        using var conn = _ds.OpenConnection();

        var total = GetRankedAccountCountWithBackfill(conn, cacheRankedCount);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT account_id, songs_played, total_charted_songs, coverage, raw_skill_rating, adjusted_skill_rating, adjusted_skill_rank, weighted_rating, weighted_rank, fc_rate, fc_rate_rank, total_score, total_score_rank, max_score_percent, max_score_percent_rank, avg_accuracy, full_combo_count, avg_stars, best_rank, avg_rank, computed_at, raw_max_score_percent, raw_weighted_rating FROM account_rankings WHERE instrument = @instrument ORDER BY {col} {dir} LIMIT @limit OFFSET @offset";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("limit", pageSize);
        cmd.Parameters.AddWithValue("offset", (page - 1) * pageSize);
        var list = new List<AccountRankingDto>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(ReadAccountRanking(r));
        return (list, total);
    }

    public List<AccountRankingDto> GetAllAccountRankings()
    {
        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT account_id,
                   songs_played,
                   total_charted_songs,
                   coverage,
                   raw_skill_rating,
                   adjusted_skill_rating,
                   adjusted_skill_rank,
                   weighted_rating,
                   weighted_rank,
                   fc_rate,
                   fc_rate_rank,
                   total_score,
                   total_score_rank,
                   max_score_percent,
                   max_score_percent_rank,
                   avg_accuracy,
                   full_combo_count,
                   avg_stars,
                   best_rank,
                   avg_rank,
                   computed_at,
                   raw_max_score_percent,
                   raw_weighted_rating
            FROM account_rankings
            WHERE instrument = @instrument
            ORDER BY account_id
            """;
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var rankings = new List<AccountRankingDto>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            rankings.Add(ReadAccountRanking(reader));
        return rankings;
    }

    public AccountRankingDto? GetAccountRanking(string accountId) { using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand(); cmd.CommandText = "SELECT account_id, songs_played, total_charted_songs, coverage, raw_skill_rating, adjusted_skill_rating, adjusted_skill_rank, weighted_rating, weighted_rank, fc_rate, fc_rate_rank, total_score, total_score_rank, max_score_percent, max_score_percent_rank, avg_accuracy, full_combo_count, avg_stars, best_rank, avg_rank, computed_at, raw_max_score_percent, raw_weighted_rating FROM account_rankings WHERE instrument = @instrument AND account_id = @accountId"; cmd.Parameters.AddWithValue("instrument", Instrument); cmd.Parameters.AddWithValue("accountId", accountId); using var r = cmd.ExecuteReader(); return r.Read() ? ReadAccountRanking(r) : null; }

    public (List<AccountRankingDto> Above, AccountRankingDto? Self, List<AccountRankingDto> Below) GetAccountRankingNeighborhood(string accountId, int radius = 5, string rankBy = "totalscore")
    {
        var self = GetAccountRanking(accountId); if (self is null) return (new(), null, new());
        if (radius <= 0) return (new(), self, new());
        var (rankCol, _) = RankByColumn(rankBy);
        var selfRankValue = InstrumentDatabase.GetRankValue(self, rankBy);
        using var conn = _ds.OpenConnection();
        var above = new List<AccountRankingDto>();
        using (var cmd = conn.CreateCommand()) { cmd.CommandText = $"SELECT account_id, songs_played, total_charted_songs, coverage, raw_skill_rating, adjusted_skill_rating, adjusted_skill_rank, weighted_rating, weighted_rank, fc_rate, fc_rate_rank, total_score, total_score_rank, max_score_percent, max_score_percent_rank, avg_accuracy, full_combo_count, avg_stars, best_rank, avg_rank, computed_at, raw_max_score_percent, raw_weighted_rating FROM account_rankings WHERE instrument = @instrument AND {rankCol} < @selfRank ORDER BY {rankCol} DESC LIMIT @radius"; cmd.Parameters.AddWithValue("instrument", Instrument); cmd.Parameters.AddWithValue("selfRank", selfRankValue); cmd.Parameters.AddWithValue("radius", radius); using var r = cmd.ExecuteReader(); while (r.Read()) above.Add(ReadAccountRanking(r)); }
        above.Reverse();
        var below = new List<AccountRankingDto>();
        using (var cmd = conn.CreateCommand()) { cmd.CommandText = $"SELECT account_id, songs_played, total_charted_songs, coverage, raw_skill_rating, adjusted_skill_rating, adjusted_skill_rank, weighted_rating, weighted_rank, fc_rate, fc_rate_rank, total_score, total_score_rank, max_score_percent, max_score_percent_rank, avg_accuracy, full_combo_count, avg_stars, best_rank, avg_rank, computed_at, raw_max_score_percent, raw_weighted_rating FROM account_rankings WHERE instrument = @instrument AND {rankCol} > @selfRank ORDER BY {rankCol} ASC LIMIT @radius"; cmd.Parameters.AddWithValue("instrument", Instrument); cmd.Parameters.AddWithValue("selfRank", selfRankValue); cmd.Parameters.AddWithValue("radius", radius); using var r = cmd.ExecuteReader(); while (r.Read()) below.Add(ReadAccountRanking(r)); }
        return (above, self, below);
    }

    public List<RankHistoryDto> GetRankHistory(string accountId, int days = 30)
    {
        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT
                h.snapshot_date,
                h.snapshot_taken_at,
                h.adjusted_skill_rank,
                h.weighted_rank,
                h.fc_rate_rank,
                h.total_score_rank,
                h.max_score_percent_rank,
                h.adjusted_skill_rating,
                h.weighted_rating,
                h.fc_rate,
                h.total_score,
                h.max_score_percent,
                h.songs_played,
                h.coverage,
                h.full_combo_count,
                h.raw_max_score_percent,
                h.raw_weighted_rating,
                h.raw_skill_rating,
                rhs.total_charted_songs,
                rhs.ranked_account_count
            FROM (
                SELECT DISTINCT ON (snapshot_date)
                    snapshot_date,
                    snapshot_taken_at,
                    adjusted_skill_rank,
                    weighted_rank,
                    fc_rate_rank,
                    total_score_rank,
                    max_score_percent_rank,
                    adjusted_skill_rating,
                    weighted_rating,
                    fc_rate,
                    total_score,
                    max_score_percent,
                    songs_played,
                    coverage,
                    full_combo_count,
                    raw_max_score_percent,
                    raw_weighted_rating,
                    raw_skill_rating
                FROM rank_history
                WHERE instrument = @instrument AND account_id = @accountId AND snapshot_date >= @cutoff
                ORDER BY snapshot_date DESC
            ) h
            LEFT JOIN {RankHistorySnapshotStatsTable} rhs
                ON rhs.instrument = @instrument AND rhs.snapshot_date = h.snapshot_date
            ORDER BY h.snapshot_date";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("accountId", accountId);
        cmd.Parameters.AddWithValue("cutoff", DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-days)));

        var list = new List<RankHistoryDto>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new RankHistoryDto
            {
                SnapshotDate = r.GetDateTime(0).ToString("yyyy-MM-dd"),
                SnapshotTakenAt = r.IsDBNull(1) ? null : r.GetFieldValue<DateTime>(1).ToString("o"),
                AdjustedSkillRank = r.GetInt32(2),
                WeightedRank = r.GetInt32(3),
                FcRateRank = r.GetInt32(4),
                TotalScoreRank = r.GetInt32(5),
                MaxScorePercentRank = r.GetInt32(6),
                AdjustedSkillRating = r.IsDBNull(7) ? null : r.GetDouble(7),
                WeightedRating = r.IsDBNull(8) ? null : r.GetDouble(8),
                FcRate = r.IsDBNull(9) ? null : r.GetDouble(9),
                TotalScore = r.IsDBNull(10) ? null : r.GetInt64(10),
                MaxScorePercent = r.IsDBNull(11) ? null : r.GetDouble(11),
                SongsPlayed = r.IsDBNull(12) ? null : r.GetInt32(12),
                Coverage = r.IsDBNull(13) ? null : r.GetDouble(13),
                FullComboCount = r.IsDBNull(14) ? null : r.GetInt32(14),
                RawMaxScorePercent = r.IsDBNull(15) ? null : r.GetDouble(15),
                RawWeightedRating = r.IsDBNull(16) ? null : r.GetDouble(16),
                RawSkillRating = r.IsDBNull(17) ? null : r.GetDouble(17),
                TotalChartedSongs = r.IsDBNull(18) ? null : r.GetInt32(18),
                RankedAccountCount = r.IsDBNull(19) ? null : r.GetInt32(19),
            });
        return list;
    }

    public int GetRankedAccountCount()
    {
        using var conn = _ds.OpenConnection();
        return GetRankedAccountCountWithBackfill(conn);
    }

    public int? GetCachedRankedAccountCount()
    {
        using var conn = _ds.OpenConnection();
        return GetCachedRankedAccountCount(conn);
    }

    public int GetTotalChartedSongs()
    {
        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(total_charted_songs), 0) FROM account_rankings WHERE instrument = @instrument";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public List<(string AccountId, double AdjustedSkillRating, int SongsPlayed, int AdjustedSkillRank)> GetAllRankingSummaries()
    {
        using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT account_id, adjusted_skill_rating, songs_played, adjusted_skill_rank FROM account_rankings WHERE instrument = @instrument";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var list = new List<(string, double, int, int)>(); using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(0), r.GetDouble(1), r.GetInt32(2), r.GetInt32(3)));
        return list;
    }

    public List<(string AccountId, double AdjustedSkillRating, double WeightedRating, double FcRate, long TotalScore, double MaxScorePercent, int SongsPlayed, int FullComboCount)> GetAllRankingSummariesFull()
    {
        using var conn = _ds.OpenConnection(); using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT account_id, adjusted_skill_rating, weighted_rating, fc_rate, total_score, max_score_percent, songs_played, full_combo_count FROM account_rankings WHERE instrument = @instrument";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var list = new List<(string, double, double, double, long, double, int, int)>(); using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(0), r.GetDouble(1), r.GetDouble(2), r.GetDouble(3), r.GetInt64(4), r.GetDouble(5), r.GetInt32(6), r.GetInt32(7)));
        return list;
    }

    public List<AccountRankingSummary> GetAllRankingSummariesDetailed(
        int commandTimeoutSeconds = 0)
    {
        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        if (commandTimeoutSeconds > 0)
            cmd.CommandTimeout = commandTimeoutSeconds;
        cmd.CommandText = "SELECT account_id, adjusted_skill_rating, weighted_rating, fc_rate, total_score, max_score_percent, songs_played, full_combo_count, total_charted_songs, coverage, raw_skill_rating, raw_weighted_rating, raw_max_score_percent FROM account_rankings WHERE instrument = @instrument";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        var list = new List<AccountRankingSummary>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new AccountRankingSummary(
                r.GetString(0),
                r.GetDouble(1),
                r.GetDouble(2),
                r.GetDouble(3),
                r.GetInt64(4),
                r.GetDouble(5),
                r.GetInt32(6),
                r.GetInt32(7),
                r.GetInt32(8),
                r.GetDouble(9),
                r.GetDouble(10),
                r.IsDBNull(11) ? null : r.GetDouble(11),
                r.IsDBNull(12) ? null : r.GetDouble(12)));
        }

        return list;
    }

    // ── Private helpers ──────────────────────────────────────────────

    private void SyncBandContextEntries(
        string songId,
        IReadOnlyList<LeaderboardEntry> entries,
        DateTime now,
        NpgsqlConnection conn,
        NpgsqlTransaction tx)
    {
        foreach (var entry in entries)
        {
            var bandMembersJson = SerializeBandMembers(entry);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = bandMembersJson is not null
                ? $"""
                    INSERT INTO {LeaderboardBandContextTable} (
                        song_id, instrument, account_id, score, accuracy, is_full_combo,
                        stars, season, percentile, source, difficulty, end_time,
                        band_members_json, band_score, base_score, instrument_bonus,
                        overdrive_bonus, instrument_combo, first_seen_at, last_updated_at)
                    VALUES (
                        @songId, @instrument, @accountId, @score, @accuracy, @isFullCombo,
                        @stars, @season, @percentile, @source, @difficulty, @endTime,
                        @bandMembersJson, @bandScore, @baseScore, @instrumentBonus,
                        @overdriveBonus, @instrumentCombo, @now, @now)
                    ON CONFLICT (song_id, instrument, account_id) DO UPDATE SET
                        score = CASE WHEN EXCLUDED.score != {LeaderboardBandContextTable}.score THEN EXCLUDED.score ELSE {LeaderboardBandContextTable}.score END,
                        accuracy = CASE WHEN EXCLUDED.score != {LeaderboardBandContextTable}.score THEN EXCLUDED.accuracy ELSE {LeaderboardBandContextTable}.accuracy END,
                        is_full_combo = CASE WHEN EXCLUDED.score != {LeaderboardBandContextTable}.score THEN EXCLUDED.is_full_combo ELSE {LeaderboardBandContextTable}.is_full_combo END,
                        stars = CASE WHEN EXCLUDED.score != {LeaderboardBandContextTable}.score THEN EXCLUDED.stars ELSE {LeaderboardBandContextTable}.stars END,
                        season = CASE WHEN EXCLUDED.score != {LeaderboardBandContextTable}.score THEN EXCLUDED.season ELSE {LeaderboardBandContextTable}.season END,
                        difficulty = CASE
                            WHEN EXCLUDED.difficulty >= 0 AND {LeaderboardBandContextTable}.difficulty < 0 THEN EXCLUDED.difficulty
                            WHEN EXCLUDED.score != {LeaderboardBandContextTable}.score THEN EXCLUDED.difficulty
                            ELSE {LeaderboardBandContextTable}.difficulty
                        END,
                        percentile = CASE
                            WHEN EXCLUDED.score != {LeaderboardBandContextTable}.score THEN EXCLUDED.percentile
                            WHEN EXCLUDED.percentile > 0 AND {LeaderboardBandContextTable}.percentile <= 0 THEN EXCLUDED.percentile
                            ELSE {LeaderboardBandContextTable}.percentile
                        END,
                        source = CASE
                            WHEN {LeaderboardBandContextTable}.source = 'scrape' THEN 'scrape'
                            WHEN EXCLUDED.source = 'scrape' THEN 'scrape'
                            WHEN {LeaderboardBandContextTable}.source = 'backfill' THEN 'backfill'
                            WHEN EXCLUDED.source = 'backfill' THEN 'backfill'
                            ELSE EXCLUDED.source
                        END,
                        end_time = CASE WHEN EXCLUDED.score != {LeaderboardBandContextTable}.score THEN EXCLUDED.end_time ELSE {LeaderboardBandContextTable}.end_time END,
                        band_members_json = COALESCE(EXCLUDED.band_members_json, {LeaderboardBandContextTable}.band_members_json),
                        band_score = COALESCE(EXCLUDED.band_score, {LeaderboardBandContextTable}.band_score),
                        base_score = COALESCE(EXCLUDED.base_score, {LeaderboardBandContextTable}.base_score),
                        instrument_bonus = COALESCE(EXCLUDED.instrument_bonus, {LeaderboardBandContextTable}.instrument_bonus),
                        overdrive_bonus = COALESCE(EXCLUDED.overdrive_bonus, {LeaderboardBandContextTable}.overdrive_bonus),
                        instrument_combo = COALESCE(EXCLUDED.instrument_combo, {LeaderboardBandContextTable}.instrument_combo),
                        first_seen_at = LEAST({LeaderboardBandContextTable}.first_seen_at, EXCLUDED.first_seen_at),
                        last_updated_at = EXCLUDED.last_updated_at
                    WHERE EXCLUDED.score != {LeaderboardBandContextTable}.score
                       OR (EXCLUDED.source = 'scrape' AND {LeaderboardBandContextTable}.source != 'scrape')
                       OR (EXCLUDED.difficulty >= 0 AND {LeaderboardBandContextTable}.difficulty < 0)
                       OR (EXCLUDED.percentile > 0 AND {LeaderboardBandContextTable}.percentile <= 0)
                       OR (EXCLUDED.band_members_json IS NOT NULL AND {LeaderboardBandContextTable}.band_members_json IS NULL)
                       OR COALESCE(EXCLUDED.base_score, -1) != COALESCE({LeaderboardBandContextTable}.base_score, -1)
                       OR COALESCE(EXCLUDED.overdrive_bonus, -1) != COALESCE({LeaderboardBandContextTable}.overdrive_bonus, -1)
                    """
                : $"""
                    UPDATE {LeaderboardBandContextTable} context
                    SET score = CASE WHEN @score != context.score THEN @score ELSE context.score END,
                        accuracy = CASE WHEN @score != context.score THEN @accuracy ELSE context.accuracy END,
                        is_full_combo = CASE WHEN @score != context.score THEN @isFullCombo ELSE context.is_full_combo END,
                        stars = CASE WHEN @score != context.score THEN @stars ELSE context.stars END,
                        season = CASE WHEN @score != context.score THEN @season ELSE context.season END,
                        difficulty = CASE
                            WHEN @difficulty >= 0 AND context.difficulty < 0 THEN @difficulty
                            WHEN @score != context.score THEN @difficulty
                            ELSE context.difficulty
                        END,
                        percentile = CASE
                            WHEN @score != context.score THEN @percentile
                            WHEN @percentile > 0 AND context.percentile <= 0 THEN @percentile
                            ELSE context.percentile
                        END,
                        source = CASE
                            WHEN context.source = 'scrape' THEN 'scrape'
                            WHEN @source = 'scrape' THEN 'scrape'
                            WHEN context.source = 'backfill' THEN 'backfill'
                            WHEN @source = 'backfill' THEN 'backfill'
                            ELSE @source
                        END,
                        end_time = CASE WHEN @score != context.score THEN @endTime ELSE context.end_time END,
                        last_updated_at = @now
                    WHERE context.song_id = @songId
                      AND context.instrument = @instrument
                      AND context.account_id = @accountId
                      AND (
                          @score != context.score
                          OR (@source = 'scrape' AND context.source != 'scrape')
                          OR (@difficulty >= 0 AND context.difficulty < 0)
                          OR (@percentile > 0 AND context.percentile <= 0)
                      )
                    """;

            cmd.Parameters.AddWithValue("songId", songId);
            cmd.Parameters.AddWithValue("instrument", Instrument);
            cmd.Parameters.AddWithValue("accountId", entry.AccountId);
            cmd.Parameters.AddWithValue("score", entry.Score);
            cmd.Parameters.AddWithValue("accuracy", entry.Accuracy);
            cmd.Parameters.AddWithValue("isFullCombo", entry.IsFullCombo);
            cmd.Parameters.AddWithValue("stars", entry.Stars);
            cmd.Parameters.AddWithValue("season", entry.Season);
            cmd.Parameters.AddWithValue("percentile", entry.Percentile);
            cmd.Parameters.AddWithValue("source", entry.Source ?? "scrape");
            cmd.Parameters.AddWithValue("difficulty", entry.Difficulty);
            cmd.Parameters.AddWithValue("endTime", (object?)entry.EndTime ?? DBNull.Value);
            if (bandMembersJson is not null)
            {
                cmd.Parameters.AddWithValue("bandMembersJson", NpgsqlDbType.Jsonb, bandMembersJson);
                cmd.Parameters.AddWithValue("bandScore", entry.BandScore.HasValue ? entry.BandScore.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("baseScore", entry.BaseScore.HasValue ? entry.BaseScore.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("instrumentBonus", entry.InstrumentBonus.HasValue ? entry.InstrumentBonus.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("overdriveBonus", entry.OverdriveBonus.HasValue ? entry.OverdriveBonus.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("instrumentCombo", (object?)entry.InstrumentCombo ?? DBNull.Value);
            }
            cmd.Parameters.AddWithValue("now", now);
            cmd.ExecuteNonQuery();
        }
    }

    private int SyncOverlayEntries(
        string songId,
        IReadOnlyList<LeaderboardEntry> entries,
        DateTime now,
        NpgsqlConnection conn,
        NpgsqlTransaction tx)
    {
        var scrapeAccountIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var overlayRowsByAccount = new Dictionary<string, LeaderboardOverlayWriteRow>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (IsScrapeSource(entry.Source))
            {
                scrapeAccountIds.Add(entry.AccountId);
                overlayRowsByAccount.Remove(entry.AccountId);
                continue;
            }

            if (!TryCreateOverlayWriteRow(songId, entry, now, out var overlayRow))
                continue;

            if (scrapeAccountIds.Contains(entry.AccountId))
                continue;

            if (!overlayRowsByAccount.TryGetValue(entry.AccountId, out var existingRow)
                || overlayRow.SourcePriority > existingRow.SourcePriority
                || overlayRow.SourcePriority == existingRow.SourcePriority)
            {
                overlayRowsByAccount[entry.AccountId] = overlayRow;
            }
        }

        var affected = 0;
        if (scrapeAccountIds.Count > 0)
            affected += DeleteOverlayEntries(conn, tx, songId, scrapeAccountIds);

        if (overlayRowsByAccount.Count > 0)
            affected += UpsertOverlayEntries(conn, tx, overlayRowsByAccount.Values);

        return affected;
    }

    private static bool IsScrapeSource(string? source) =>
        string.IsNullOrWhiteSpace(source) || string.Equals(source, "scrape", StringComparison.OrdinalIgnoreCase);

    private bool TryCreateOverlayWriteRow(string songId, LeaderboardEntry entry, DateTime now, [NotNullWhen(true)] out LeaderboardOverlayWriteRow? row)
    {
        if (!TryGetOverlayMetadata(entry.Source, out var sourcePriority, out var overlayReason))
        {
            row = default;
            return false;
        }

        row = new LeaderboardOverlayWriteRow(
            songId,
            Instrument,
            entry.AccountId,
            entry.Score,
            entry.Accuracy,
            entry.IsFullCombo,
            entry.Stars,
            entry.Season,
            entry.Percentile,
            entry.Rank,
            entry.Source ?? "overlay",
            entry.Difficulty,
            entry.ApiRank,
            entry.EndTime,
            SerializeBandMembers(entry),
            entry.BandScore,
            entry.BaseScore,
            entry.InstrumentBonus,
            entry.OverdriveBonus,
            entry.InstrumentCombo,
            now,
            now,
            sourcePriority,
            overlayReason);
        return true;
    }

    private static bool TryGetOverlayMetadata(string? source, out int sourcePriority, out string overlayReason)
    {
        switch (source)
        {
            case "backfill":
                sourcePriority = OverlayPriorityPreservedCurrent;
                overlayReason = "preserved-backfill";
                return true;
            case "refresh":
                sourcePriority = OverlayPriorityPreservedCurrent;
                overlayReason = "preserved-refresh";
                return true;
            case "neighbor":
                sourcePriority = OverlayPriorityNeighbor;
                overlayReason = "preserved-neighbor";
                return true;
            default:
                sourcePriority = 0;
                overlayReason = string.Empty;
                return false;
        }
    }

    private int DeleteOverlayEntries(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        string songId,
        IReadOnlyCollection<string> accountIds)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"DELETE FROM {LeaderboardEntriesOverlayTable} WHERE song_id = @songId AND instrument = @instrument AND account_id = ANY(@accountIds)";
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("accountIds", accountIds.ToArray());
        return cmd.ExecuteNonQuery();
    }

    private static int UpsertOverlayEntries(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        IEnumerable<LeaderboardOverlayWriteRow> rows)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            INSERT INTO {LeaderboardEntriesOverlayTable}
            (song_id, instrument, account_id, score, accuracy, is_full_combo, stars, season, percentile, rank, source, difficulty, api_rank, end_time, band_members_json, band_score, base_score, instrument_bonus, overdrive_bonus, instrument_combo, first_seen_at, last_updated_at, source_priority, overlay_reason)
            VALUES
            (@songId, @instrument, @accountId, @score, @accuracy, @isFullCombo, @stars, @season, @percentile, @rank, @source, @difficulty, @apiRank, @endTime, @bandMembersJson, @bandScore, @baseScore, @instrumentBonus, @overdriveBonus, @instrumentCombo, @firstSeenAt, @lastUpdatedAt, @sourcePriority, @overlayReason)
            ON CONFLICT (song_id, instrument, account_id) DO UPDATE SET
                score = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN EXCLUDED.score ELSE {LeaderboardEntriesOverlayTable}.score END,
                accuracy = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN EXCLUDED.accuracy ELSE {LeaderboardEntriesOverlayTable}.accuracy END,
                is_full_combo = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN EXCLUDED.is_full_combo ELSE {LeaderboardEntriesOverlayTable}.is_full_combo END,
                stars = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN EXCLUDED.stars ELSE {LeaderboardEntriesOverlayTable}.stars END,
                season = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN EXCLUDED.season ELSE {LeaderboardEntriesOverlayTable}.season END,
                percentile = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN EXCLUDED.percentile ELSE {LeaderboardEntriesOverlayTable}.percentile END,
                rank = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN EXCLUDED.rank ELSE {LeaderboardEntriesOverlayTable}.rank END,
                source = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN EXCLUDED.source ELSE {LeaderboardEntriesOverlayTable}.source END,
                difficulty = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN EXCLUDED.difficulty ELSE {LeaderboardEntriesOverlayTable}.difficulty END,
                api_rank = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN EXCLUDED.api_rank ELSE {LeaderboardEntriesOverlayTable}.api_rank END,
                end_time = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN EXCLUDED.end_time ELSE {LeaderboardEntriesOverlayTable}.end_time END,
                band_members_json = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN COALESCE(EXCLUDED.band_members_json, {LeaderboardEntriesOverlayTable}.band_members_json) ELSE {LeaderboardEntriesOverlayTable}.band_members_json END,
                band_score = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN COALESCE(EXCLUDED.band_score, {LeaderboardEntriesOverlayTable}.band_score) ELSE {LeaderboardEntriesOverlayTable}.band_score END,
                base_score = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN COALESCE(EXCLUDED.base_score, {LeaderboardEntriesOverlayTable}.base_score) ELSE {LeaderboardEntriesOverlayTable}.base_score END,
                instrument_bonus = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN COALESCE(EXCLUDED.instrument_bonus, {LeaderboardEntriesOverlayTable}.instrument_bonus) ELSE {LeaderboardEntriesOverlayTable}.instrument_bonus END,
                overdrive_bonus = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN COALESCE(EXCLUDED.overdrive_bonus, {LeaderboardEntriesOverlayTable}.overdrive_bonus) ELSE {LeaderboardEntriesOverlayTable}.overdrive_bonus END,
                instrument_combo = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN COALESCE(EXCLUDED.instrument_combo, {LeaderboardEntriesOverlayTable}.instrument_combo) ELSE {LeaderboardEntriesOverlayTable}.instrument_combo END,
                first_seen_at = LEAST({LeaderboardEntriesOverlayTable}.first_seen_at, EXCLUDED.first_seen_at),
                last_updated_at = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN EXCLUDED.last_updated_at ELSE {LeaderboardEntriesOverlayTable}.last_updated_at END,
                source_priority = GREATEST({LeaderboardEntriesOverlayTable}.source_priority, EXCLUDED.source_priority),
                overlay_reason = CASE WHEN EXCLUDED.source_priority >= {LeaderboardEntriesOverlayTable}.source_priority THEN EXCLUDED.overlay_reason ELSE {LeaderboardEntriesOverlayTable}.overlay_reason END
            """;
        cmd.Parameters.Add("songId", NpgsqlDbType.Text);
        cmd.Parameters.Add("instrument", NpgsqlDbType.Text);
        cmd.Parameters.Add("accountId", NpgsqlDbType.Text);
        cmd.Parameters.Add("score", NpgsqlDbType.Integer);
        cmd.Parameters.Add("accuracy", NpgsqlDbType.Integer);
        cmd.Parameters.Add("isFullCombo", NpgsqlDbType.Boolean);
        cmd.Parameters.Add("stars", NpgsqlDbType.Integer);
        cmd.Parameters.Add("season", NpgsqlDbType.Integer);
        cmd.Parameters.Add("percentile", NpgsqlDbType.Double);
        cmd.Parameters.Add("rank", NpgsqlDbType.Integer);
        cmd.Parameters.Add("source", NpgsqlDbType.Text);
        cmd.Parameters.Add("difficulty", NpgsqlDbType.Integer);
        cmd.Parameters.Add("apiRank", NpgsqlDbType.Integer);
        cmd.Parameters.Add("endTime", NpgsqlDbType.Text);
        cmd.Parameters.Add("bandMembersJson", NpgsqlDbType.Jsonb);
        cmd.Parameters.Add("bandScore", NpgsqlDbType.Integer);
        cmd.Parameters.Add("baseScore", NpgsqlDbType.Integer);
        cmd.Parameters.Add("instrumentBonus", NpgsqlDbType.Integer);
        cmd.Parameters.Add("overdriveBonus", NpgsqlDbType.Integer);
        cmd.Parameters.Add("instrumentCombo", NpgsqlDbType.Text);
        cmd.Parameters.Add("firstSeenAt", NpgsqlDbType.TimestampTz);
        cmd.Parameters.Add("lastUpdatedAt", NpgsqlDbType.TimestampTz);
        cmd.Parameters.Add("sourcePriority", NpgsqlDbType.Integer);
        cmd.Parameters.Add("overlayReason", NpgsqlDbType.Text);
        cmd.Prepare();

        var affected = 0;
        foreach (var row in rows)
        {
            cmd.Parameters["songId"].Value = row.SongId;
            cmd.Parameters["instrument"].Value = row.Instrument;
            cmd.Parameters["accountId"].Value = row.AccountId;
            cmd.Parameters["score"].Value = row.Score;
            cmd.Parameters["accuracy"].Value = row.Accuracy;
            cmd.Parameters["isFullCombo"].Value = row.IsFullCombo;
            cmd.Parameters["stars"].Value = row.Stars;
            cmd.Parameters["season"].Value = row.Season;
            cmd.Parameters["percentile"].Value = row.Percentile;
            cmd.Parameters["rank"].Value = row.Rank;
            cmd.Parameters["source"].Value = row.Source;
            cmd.Parameters["difficulty"].Value = row.Difficulty;
            cmd.Parameters["apiRank"].Value = row.ApiRank > 0 ? row.ApiRank : DBNull.Value;
            cmd.Parameters["endTime"].Value = (object?)row.EndTime ?? DBNull.Value;
            cmd.Parameters["bandMembersJson"].Value = (object?)row.BandMembersJson ?? DBNull.Value;
            cmd.Parameters["bandScore"].Value = row.BandScore.HasValue ? row.BandScore.Value : DBNull.Value;
            cmd.Parameters["baseScore"].Value = row.BaseScore.HasValue ? row.BaseScore.Value : DBNull.Value;
            cmd.Parameters["instrumentBonus"].Value = row.InstrumentBonus.HasValue ? row.InstrumentBonus.Value : DBNull.Value;
            cmd.Parameters["overdriveBonus"].Value = row.OverdriveBonus.HasValue ? row.OverdriveBonus.Value : DBNull.Value;
            cmd.Parameters["instrumentCombo"].Value = (object?)row.InstrumentCombo ?? DBNull.Value;
            cmd.Parameters["firstSeenAt"].Value = row.FirstSeenAt;
            cmd.Parameters["lastUpdatedAt"].Value = row.LastUpdatedAt;
            cmd.Parameters["sourcePriority"].Value = row.SourcePriority;
            cmd.Parameters["overlayReason"].Value = row.OverlayReason;
            affected += cmd.ExecuteNonQuery();
        }

        return affected;
    }

    private (List<LeaderboardEntryDto> Entries, int TotalCount) GetCurrentStateLeaderboardCore(
        string songId,
        int? top,
        int offset,
        int? maxScore,
        bool includeTotalCount)
    {
        using var conn = _ds.OpenConnection();
        var projected = TryGetProjectedCurrentStateLeaderboardCore(conn, songId, top, offset, maxScore, includeTotalCount);
        if (projected is not null)
            return projected.Value;

        using var cmd = conn.CreateCommand();
        var limitClause = top.HasValue ? $"LIMIT {top.Value} OFFSET {offset}" : "";
        cmd.CommandText = BuildCurrentStateLeaderboardSql(includeTotalCount, maxScore.HasValue, limitClause);
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);
        if (maxScore.HasValue)
            cmd.Parameters.AddWithValue("maxScore", maxScore.Value);

        var list = new List<LeaderboardEntryDto>();
        var total = 0;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadEntryDto(reader));
            if (includeTotalCount && total == 0)
                total = reader.GetInt32(10);
        }

        return (list, total);
    }

    private (List<LeaderboardEntryDto> Entries, int TotalCount)? TryGetProjectedCurrentStateLeaderboardCore(
        NpgsqlConnection conn,
        string songId,
        int? top,
        int offset,
        int? maxScore,
        bool includeTotalCount)
    {
        var rowCount = TryGetReadyCurrentProjectionRowCount(conn, songId);
        if (!rowCount.HasValue)
            return null;
        if (rowCount.Value == 0)
            return ([], 0);

        using var cmd = conn.CreateCommand();
        var limitClause = top.HasValue ? $"LIMIT {top.Value} OFFSET {offset}" : string.Empty;
        if (maxScore.HasValue)
        {
            cmd.CommandText = UseStoredProjectionRanksForFilteredReads
                ? $"""
                    WITH {BuildProjectionSourceCtes(filterSong: true)},
                    ready_scope AS (
                        SELECT scope.song_id,
                               scope.instrument,
                               scope.projection_generation,
                               scope.row_count
                        FROM {SoloCurrentProjectionScopeTable} scope
                        JOIN selected_sources selected
                          ON selected.song_id = scope.song_id
                         AND selected.source_kind IN ('snapshot', 'empty')
                         AND scope.source_snapshot_id IS NOT DISTINCT FROM selected.source_snapshot_id
                        WHERE scope.song_id = @songId
                          AND scope.instrument = @instrument
                          AND scope.status = 'ready'
                    ),
                    invalid_count AS (
                        SELECT COUNT(*)::BIGINT AS removed_above
                        FROM {SoloCurrentProjectionTable} projection
                        JOIN ready_scope scope
                          ON scope.song_id = projection.song_id
                         AND scope.instrument = projection.instrument
                         AND scope.projection_generation = projection.projection_generation
                        WHERE projection.score > @maxScore
                    )
                    SELECT projection.account_id,
                           projection.score,
                           projection.accuracy,
                           projection.is_full_combo,
                           projection.stars,
                           projection.season,
                           projection.difficulty,
                           projection.percentile,
                           projection.end_time,
                           (projection.rank - invalid.removed_above)::BIGINT AS rank,
                           GREATEST(scope.row_count - invalid.removed_above, 0)::INT AS total_count,
                           projection.api_rank,
                           projection.source
                    FROM {SoloCurrentProjectionTable} projection
                    JOIN ready_scope scope
                      ON scope.song_id = projection.song_id
                     AND scope.instrument = projection.instrument
                     AND scope.projection_generation = projection.projection_generation
                    CROSS JOIN invalid_count invalid
                    WHERE projection.score <= @maxScore
                    ORDER BY projection.rank, projection.account_id ASC
                    {limitClause}
                    """
                : $"""
                    WITH {BuildProjectionSourceCtes(filterSong: true)},
                    ranked_rows AS (
                        SELECT projection.account_id, projection.score, projection.accuracy, projection.is_full_combo,
                               projection.stars, projection.season, projection.difficulty, projection.percentile, projection.end_time,
                               ROW_NUMBER() OVER (
                                   ORDER BY {SoloLeaderboardOrderingSql.OrderBy("projection")}) AS rank,
                               COUNT(*) OVER ()::INT AS total_count,
                               projection.api_rank,
                               projection.source
                        FROM {SoloCurrentProjectionTable} projection
                        JOIN {SoloCurrentProjectionScopeTable} scope
                          ON scope.song_id = projection.song_id
                         AND scope.instrument = projection.instrument
                         AND scope.projection_generation = projection.projection_generation
                         AND scope.status = 'ready'
                        JOIN selected_sources selected
                          ON selected.song_id = scope.song_id
                         AND selected.source_kind IN ('snapshot', 'empty')
                         AND scope.source_snapshot_id IS NOT DISTINCT FROM selected.source_snapshot_id
                        WHERE projection.song_id = @songId
                          AND projection.instrument = @instrument
                          AND projection.score <= @maxScore
                    )
                    SELECT account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time,
                           rank, total_count, api_rank, source
                    FROM ranked_rows
                    ORDER BY rank, account_id ASC
                    {limitClause}
                    """;
            cmd.Parameters.AddWithValue("maxScore", maxScore.Value);
        }
        else
        {
            var totalCount = includeTotalCount ? (int)Math.Min(rowCount.Value, int.MaxValue) : 0;
            cmd.CommandText = $"""
                WITH {BuildProjectionSourceCtes(filterSong: true)}
                SELECT projection.account_id, projection.score, projection.accuracy, projection.is_full_combo,
                       projection.stars, projection.season, projection.difficulty, projection.percentile, projection.end_time,
                       projection.rank::BIGINT AS rank, @totalCount::INT AS total_count,
                       projection.api_rank, projection.source
                FROM {SoloCurrentProjectionTable} projection
                JOIN {SoloCurrentProjectionScopeTable} scope
                  ON scope.song_id = projection.song_id
                 AND scope.instrument = projection.instrument
                 AND scope.projection_generation = projection.projection_generation
                 AND scope.status = 'ready'
                JOIN selected_sources selected
                  ON selected.song_id = scope.song_id
                 AND selected.source_kind IN ('snapshot', 'empty')
                 AND scope.source_snapshot_id IS NOT DISTINCT FROM selected.source_snapshot_id
                WHERE projection.song_id = @songId
                  AND projection.instrument = @instrument
                ORDER BY projection.rank, projection.account_id ASC
                {limitClause}
                """;
            cmd.Parameters.AddWithValue("totalCount", totalCount);
        }

        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("instrument", Instrument);

        var list = new List<LeaderboardEntryDto>();
        var total = 0;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadEntryDto(reader));
            if (includeTotalCount && total == 0)
                total = reader.GetInt32(10);
        }
        reader.Close();

        if (list.Count == 0 && TryGetReadyCurrentProjectionRowCount(conn, songId) is null)
            return null;

        return (list, total);
    }

    private string BuildCurrentStateRawEntryRowsSql(bool filterSong, bool filterAccounts = false)
    {
        var liveSongFilter = filterSong ? "AND live.song_id = @songId" : string.Empty;
        var snapshotSongFilter = filterSong ? "AND snapshot.song_id = @songId" : string.Empty;
        var overlaySongFilter = filterSong ? "AND overlay.song_id = @songId" : string.Empty;
        var liveAccountFilter = filterAccounts ? "AND live.account_id = ANY(@accountIds)" : string.Empty;
        var snapshotAccountFilter = filterAccounts ? "AND snapshot.account_id = ANY(@accountIds)" : string.Empty;
        var overlayAccountFilter = filterAccounts ? "AND overlay.account_id = ANY(@accountIds)" : string.Empty;
        var allowLegacyRows = !UsePublishedScopeSourcesForRead && !UseSnapshotOverlayWorkerReaders
            ? "TRUE"
            : "FALSE";
        var allowUnmappedOverlayRows = UsePublishedScopeSourcesForRead ? "FALSE" : "TRUE";

        return $"""
            WITH {BuildSelectedSourceCtes(filterSong)},
            candidate_rows AS (
                SELECT live.song_id, live.account_id, live.score, live.accuracy, live.is_full_combo,
                       live.stars, live.season, live.difficulty, live.percentile, live.end_time,
                       live.rank, live.api_rank, live.source,
                       1 AS origin_precedence,
                       0 AS source_priority
                FROM leaderboard_entries live
                WHERE live.instrument = @instrument
                  AND {allowLegacyRows}
                  {liveSongFilter}
                  {liveAccountFilter}
                  AND NOT EXISTS (
                      SELECT 1
                      FROM selected_sources selected
                      WHERE selected.song_id = live.song_id
                  )
                UNION ALL
                SELECT snapshot.song_id, snapshot.account_id, snapshot.score, snapshot.accuracy,
                       snapshot.is_full_combo, snapshot.stars, snapshot.season, snapshot.difficulty,
                       snapshot.percentile, snapshot.end_time, snapshot.rank, snapshot.api_rank,
                       snapshot.source,
                       1 AS origin_precedence,
                       0 AS source_priority
                FROM {LeaderboardEntriesSnapshotTable} snapshot
                JOIN selected_sources selected
                  ON selected.song_id = snapshot.song_id
                 AND selected.source_kind = 'snapshot'
                 AND selected.source_snapshot_id = snapshot.snapshot_id
                WHERE snapshot.instrument = @instrument
                  {snapshotSongFilter}
                  {snapshotAccountFilter}
                UNION ALL
                SELECT overlay.song_id, overlay.account_id, overlay.score, overlay.accuracy,
                       overlay.is_full_combo, overlay.stars, overlay.season, overlay.difficulty,
                       overlay.percentile, overlay.end_time, overlay.rank, overlay.api_rank,
                       overlay.source,
                       0 AS origin_precedence,
                       overlay.source_priority
                FROM {LeaderboardEntriesOverlayTable} overlay
                WHERE overlay.instrument = @instrument
                  {overlaySongFilter}
                  {overlayAccountFilter}
                  AND (
                      {allowUnmappedOverlayRows}
                      OR EXISTS (
                          SELECT 1
                          FROM selected_sources selected
                          WHERE selected.song_id = overlay.song_id
                      )
                  )
            ),
            resolved_rows AS (
                SELECT DISTINCT ON (song_id, account_id)
                       song_id, account_id, score, accuracy, is_full_combo, stars, season,
                       difficulty, percentile, end_time, rank, api_rank, source
                FROM candidate_rows
                ORDER BY song_id, account_id, origin_precedence ASC, source_priority DESC
            )
            SELECT song_id, account_id, score, accuracy, is_full_combo, stars, season,
                   difficulty, percentile, end_time, rank, api_rank, source
            FROM resolved_rows
            """;
    }

    private string BuildSelectedSourceCtes(bool filterSong)
    {
        if (UsePublishedScopeSourcesForRead)
        {
            var songFilter = filterSong ? "AND source.song_id = @songId" : string.Empty;
            return $"""
                {PublishedSoloScopeSql.CurrentSourcesCte},
                selected_sources AS (
                    SELECT source.song_id, source.source_kind, source.source_snapshot_id
                    FROM published_sources source
                    WHERE source.instrument = @instrument
                      {songFilter}
                )
                """;
        }

        var activeSongFilter = filterSong ? "AND state.song_id = @songId" : string.Empty;
        return $"""
            selected_sources AS (
                SELECT state.song_id, 'snapshot'::text AS source_kind, state.active_snapshot_id AS source_snapshot_id
                FROM {LeaderboardSnapshotStateTable} state
                WHERE state.instrument = @instrument
                  AND state.is_finalized = TRUE
                  AND state.active_snapshot_id IS NOT NULL
                  {activeSongFilter}
            )
            """;
    }

    private string BuildProjectionSourceCtes(bool filterSong)
    {
        if (UsePublishedScopeSourcesForRead)
        {
            var publishedSongFilter = filterSong ? "AND source.song_id = @songId" : string.Empty;
            return $"""
                {PublishedSoloScopeSql.CurrentSourcesCte},
                selected_sources AS (
                    SELECT
                        source.song_id,
                        source.source_kind,
                        source.projection_source_snapshot_id AS source_snapshot_id
                    FROM published_sources source
                    WHERE source.instrument = @instrument
                      {publishedSongFilter}
                )
                """;
        }

        var activeSongFilter = filterSong ? "AND state.song_id = @songId" : string.Empty;
        var projectionSongFilter = filterSong ? "AND scope.song_id = @songId" : string.Empty;
        var usePublishedSnapshotDuringFreeze =
            UseValidatedCurrentProjectionForWorkerReaders
            || ValidatedProjectionReadScope.Value
                ? "FALSE"
                : "publication.public_reads_frozen";
        return $"""
            publication AS (
                SELECT
                    COALESCE(public_reads_frozen, FALSE) AS public_reads_frozen,
                    published_scrape_id
                FROM scrape_publication_state
                WHERE id = TRUE
            ),
            active_sources AS (
                SELECT state.song_id, state.active_snapshot_id
                FROM {LeaderboardSnapshotStateTable} state
                WHERE state.instrument = @instrument
                  AND state.is_finalized = TRUE
                  AND state.active_snapshot_id IS NOT NULL
                  {activeSongFilter}
            ),
            projection_scopes AS (
                SELECT scope.song_id
                FROM {SoloCurrentProjectionScopeTable} scope
                WHERE scope.instrument = @instrument
                  AND scope.status = 'ready'
                  {projectionSongFilter}
            ),
            selected_sources AS (
                SELECT
                    COALESCE(active.song_id, scope.song_id) AS song_id,
                    'snapshot'::text AS source_kind,
                    CASE
                        WHEN active.active_snapshot_id IS NOT NULL
                         AND {usePublishedSnapshotDuringFreeze}
                         AND publication.published_scrape_id IS NOT NULL
                            THEN publication.published_scrape_id::bigint
                        ELSE active.active_snapshot_id
                    END AS source_snapshot_id
                FROM active_sources active
                FULL JOIN projection_scopes scope ON scope.song_id = active.song_id
                LEFT JOIN publication ON TRUE
            )
            """;
    }

    private string BuildPlayerReadSourceCtes(
        bool filterSong,
        bool useProjection)
    {
        var sourceCtes = useProjection
            ? BuildProjectionSourceCtes(filterSong)
            : BuildSelectedSourceCtes(filterSong);
        var publishedSongFilter = filterSong
            ? "AND source.song_id = @songId"
            : string.Empty;
        var fallbackSources = UsePublishedScopeSourcesForRead
            ? $"""
                SELECT source.song_id,
                       source.source_kind,
                       source.source_snapshot_id
                FROM published_sources source
                WHERE source.instrument = @instrument
                  {publishedSongFilter}
              """
            : useProjection
                ? """
                    SELECT source.song_id,
                           source.source_kind,
                           source.source_snapshot_id
                    FROM selected_sources source
                    WHERE source.source_snapshot_id IS NOT NULL
                  """
                : """
                    SELECT source.song_id,
                           source.source_kind,
                           source.source_snapshot_id
                    FROM selected_sources source
                  """;
        if (!useProjection)
        {
            return $"""
                {sourceCtes},
                fallback_sources AS (
                    {fallbackSources}
                ),
                ready_sources AS (
                    SELECT NULL::text AS song_id,
                           NULL::bigint AS projection_generation
                    WHERE FALSE
                ),
                missing_sources AS (
                    SELECT source.song_id,
                           source.source_kind,
                           source.source_snapshot_id
                    FROM fallback_sources source
                )
                """;
        }

        var projectionGenerationGuard = UsePublishedScopeSourcesForRead
            ? $"""
                AND (
                    scope.row_count = 0
                    OR EXISTS (
                        SELECT 1
                        FROM {SoloCurrentProjectionTable} projection
                        WHERE projection.song_id = scope.song_id
                          AND projection.instrument = scope.instrument
                          AND projection.projection_generation =
                                scope.projection_generation
                    )
                )
                """
            : string.Empty;
        return $"""
            {sourceCtes},
            fallback_sources AS (
                {fallbackSources}
            ),
            ready_sources AS (
                SELECT DISTINCT
                       source.song_id,
                       scope.projection_generation
                FROM selected_sources source
                JOIN {SoloCurrentProjectionScopeTable} scope
                  ON scope.song_id = source.song_id
                 AND scope.instrument = @instrument
                 AND scope.status = 'ready'
                 AND scope.source_snapshot_id IS NOT DISTINCT FROM
                        source.source_snapshot_id
                {projectionGenerationGuard}
            ),
            missing_sources AS (
                SELECT source.song_id,
                       source.source_kind,
                       source.source_snapshot_id
                FROM fallback_sources source
                LEFT JOIN ready_sources ready
                  ON ready.song_id = source.song_id
                WHERE ready.song_id IS NULL
            )
            """;
    }

    private string BuildCurrentStateLeaderboardSql(bool includeTotalCount, bool hasMaxScore, string limitClause)
    {
        var totalProjection = includeTotalCount ? "total_count" : "0";
        var totalComputation = includeTotalCount ? ", COUNT(*) OVER ()::INT AS total_count" : string.Empty;
        var scoreFilter = hasMaxScore ? "WHERE score <= @maxScore" : string.Empty;
        var allowLegacyRows = !UsePublishedScopeSourcesForRead && !UseSnapshotOverlayWorkerReaders ? "TRUE" : "FALSE";
        var allowUnmappedOverlayRows = UsePublishedScopeSourcesForRead ? "FALSE" : "TRUE";

        return $"""
            WITH {BuildSelectedSourceCtes(filterSong: true)},
            base_rows AS (
                SELECT account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time, api_rank, source, first_seen_at
                FROM leaderboard_entries
                WHERE song_id = @songId
                  AND instrument = @instrument
                  AND {allowLegacyRows}
                  AND NOT EXISTS (SELECT 1 FROM selected_sources)
                UNION ALL
                SELECT snapshot.account_id, snapshot.score, snapshot.accuracy, snapshot.is_full_combo, snapshot.stars,
                       snapshot.season, snapshot.difficulty, snapshot.percentile, snapshot.end_time, snapshot.api_rank,
                       snapshot.source, snapshot.first_seen_at
                FROM {LeaderboardEntriesSnapshotTable} snapshot
                JOIN selected_sources selected
                  ON selected.song_id = snapshot.song_id
                 AND selected.source_kind = 'snapshot'
                 AND selected.source_snapshot_id = snapshot.snapshot_id
                WHERE snapshot.song_id = @songId
                  AND snapshot.instrument = @instrument
            ),
            candidate_rows AS (
                SELECT account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time, api_rank, source, first_seen_at,
                       1 AS origin_precedence,
                       0 AS source_priority
                FROM base_rows
                UNION ALL
                SELECT account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time, api_rank, source, first_seen_at,
                       0 AS origin_precedence,
                       source_priority
                FROM {LeaderboardEntriesOverlayTable}
                WHERE song_id = @songId
                  AND instrument = @instrument
                  AND ({allowUnmappedOverlayRows} OR EXISTS (SELECT 1 FROM selected_sources))
            ),
            resolved_rows AS (
                SELECT DISTINCT ON (account_id)
                    account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time, api_rank, source, first_seen_at
                FROM candidate_rows
                ORDER BY account_id, origin_precedence ASC, source_priority DESC
            ),
            ranked_rows AS (
                SELECT account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time,
                       ROW_NUMBER() OVER (ORDER BY {SoloLeaderboardOrderingSql.OrderBy()}) AS rank
                       {totalComputation},
                       api_rank,
                       source
                FROM resolved_rows
                {scoreFilter}
            )
            SELECT account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time, rank,
                   {totalProjection} AS total_count,
                   api_rank,
                   source
            FROM ranked_rows
            ORDER BY rank, account_id ASC
            {limitClause}
            """;
    }

    private string BuildCurrentStateNeighborhoodSql() =>
        $"""
            WITH current_state AS (
                SELECT account_id, score, rank
                FROM ({BuildCurrentStateLeaderboardSql(includeTotalCount: false, hasMaxScore: false, limitClause: string.Empty)}) current_rows
            )
            SELECT account_id, rank, score
            FROM current_state
            WHERE rank BETWEEN @lo AND @hi
              AND account_id != @exclude
            ORDER BY rank, account_id ASC
            """;

    private string BuildCurrentStateSongIdsForAccountSql(
        bool useProjection = true)
    {
        var allowLegacyRows = !UsePublishedScopeSourcesForRead && !UseSnapshotOverlayWorkerReaders ? "TRUE" : "FALSE";
        var allowUnmappedOverlayRows = UsePublishedScopeSourcesForRead ? "FALSE" : "TRUE";
        var projectedRows = useProjection
            ? $"""
                SELECT projection.song_id, projection.account_id
                FROM {SoloCurrentProjectionTable} projection
                JOIN ready_sources ready
                  ON ready.song_id = projection.song_id
                 AND ready.projection_generation =
                        projection.projection_generation
                WHERE projection.account_id = @accountId
                  AND projection.instrument = @instrument
              """
            : """
                SELECT NULL::text AS song_id, NULL::text AS account_id
                WHERE FALSE
              """;
        return
        $"""
            WITH {BuildPlayerReadSourceCtes(
                filterSong: false,
                useProjection)},
            fallback_target_rows AS (
                SELECT le.song_id, le.account_id,
                       1 AS origin_precedence,
                       0 AS source_priority
                FROM leaderboard_entries le
                WHERE le.instrument = @instrument
                  AND le.account_id = @accountId
                  AND {allowLegacyRows}
                  AND NOT EXISTS (
                      SELECT 1
                      FROM fallback_sources selected
                      WHERE selected.song_id = le.song_id
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM ready_sources ready
                      WHERE ready.song_id = le.song_id
                  )
                UNION ALL
                SELECT snapshot.song_id, snapshot.account_id,
                       1 AS origin_precedence,
                       0 AS source_priority
                FROM {LeaderboardEntriesSnapshotTable} snapshot
                JOIN missing_sources selected
                  ON selected.song_id = snapshot.song_id
                 AND selected.source_kind = 'snapshot'
                 AND selected.source_snapshot_id = snapshot.snapshot_id
                WHERE snapshot.instrument = @instrument
                  AND snapshot.account_id = @accountId
                UNION ALL
                SELECT overlay.song_id, overlay.account_id,
                       0 AS origin_precedence,
                       overlay.source_priority
                FROM {LeaderboardEntriesOverlayTable} overlay
                WHERE overlay.instrument = @instrument
                  AND overlay.account_id = @accountId
                  AND (
                      (
                          {allowUnmappedOverlayRows}
                          AND NOT EXISTS (
                              SELECT 1
                              FROM ready_sources ready
                              WHERE ready.song_id = overlay.song_id
                          )
                      )
                      OR EXISTS (
                          SELECT 1 FROM missing_sources selected
                          WHERE selected.song_id = overlay.song_id
                      )
                  )
            ),
            fallback_rows AS (
                SELECT DISTINCT ON (song_id, account_id)
                    song_id, account_id
                FROM fallback_target_rows
                ORDER BY song_id, account_id, origin_precedence ASC, source_priority DESC
            ),
            projected_rows AS (
                {projectedRows}
            )
            SELECT song_id
            FROM (
                SELECT song_id FROM projected_rows
                UNION
                SELECT song_id FROM fallback_rows
            ) all_song_ids
            ORDER BY song_id
            """;
    }

    private string BuildCurrentStateAllSongCountsSql() =>
        $"""
            SELECT song_id, COUNT(*)::INT
            FROM ({BuildCurrentStateResolvedEntriesSql()}) resolved_rows
            GROUP BY song_id
            """;

    private string BuildCurrentStateResolvedEntriesSql()
    {
        if (UsePublishedScopeSourcesForRead)
        {
            return $"""
                WITH {PublishedSoloScopeSql.CurrentResolvedEntriesCte}
                SELECT song_id,
                       account_id,
                       score,
                       accuracy,
                       is_full_combo,
                       stars,
                       rank,
                       api_rank,
                       first_seen_at,
                       end_time
                FROM resolved_rows
                """;
        }

        // Legacy rows (songs without a finalized snapshot) and active-snapshot rows
        // are disjoint and each unique per (song_id, account_id); overlay rows are
        // unique per (song_id, instrument, account_id) and take precedence. So
        // resolving needs only an anti-join against the small overlay set, not a
        // DISTINCT ON sort of every row. NOT IN over the NOT NULL key columns keeps
        // that a hashed subplan filter; NOT EXISTS let the planner pick a merge
        // anti-join that sorted every base row. Every selected source here is a
        // snapshot, so the snapshot join does not filter on source_kind (that
        // filter made the planner underestimate snapshot rows about 20-fold).
        // Legacy songs come from a loose index scan so a legacy partition is read
        // only for songs that still need it.
        var allowLegacyRows = UseSnapshotOverlayWorkerReaders ? "FALSE" : "TRUE";
        return
        $"""
            WITH RECURSIVE {BuildSelectedSourceCtes(filterSong: false)},
            legacy_song_probe AS (
                SELECT (
                    SELECT min(le.song_id)
                    FROM leaderboard_entries le
                    WHERE le.instrument = @instrument
                ) AS song_id
                WHERE {allowLegacyRows}
                UNION ALL
                SELECT (
                    SELECT min(le.song_id)
                    FROM leaderboard_entries le
                    WHERE le.instrument = @instrument
                      AND le.song_id > probe.song_id
                )
                FROM legacy_song_probe probe
                WHERE probe.song_id IS NOT NULL
            ),
            legacy_songs AS (
                SELECT probe.song_id
                FROM legacy_song_probe probe
                WHERE probe.song_id IS NOT NULL
                  AND NOT EXISTS (
                      SELECT 1
                      FROM selected_sources selected
                      WHERE selected.song_id = probe.song_id
                  )
            ),
            base_rows AS (
                SELECT le.song_id, le.account_id, le.score, le.accuracy, le.is_full_combo, le.stars,
                       le.rank, le.api_rank, le.first_seen_at, le.end_time
                FROM legacy_songs legacy
                JOIN leaderboard_entries le
                  ON le.instrument = @instrument
                 AND le.song_id = legacy.song_id
                UNION ALL
                SELECT snapshot.song_id, snapshot.account_id, snapshot.score, snapshot.accuracy, snapshot.is_full_combo, snapshot.stars,
                       snapshot.rank, snapshot.api_rank, snapshot.first_seen_at, snapshot.end_time
                FROM {LeaderboardEntriesSnapshotTable} snapshot
                JOIN selected_sources selected
                  ON selected.song_id = snapshot.song_id
                 AND selected.source_snapshot_id = snapshot.snapshot_id
                WHERE snapshot.instrument = @instrument
            ),
            overlay_rows AS (
                SELECT overlay.song_id, overlay.account_id, overlay.score, overlay.accuracy, overlay.is_full_combo, overlay.stars,
                       overlay.rank, overlay.api_rank, overlay.first_seen_at, overlay.end_time
                FROM {LeaderboardEntriesOverlayTable} overlay
                WHERE overlay.instrument = @instrument
            ),
            resolved_rows AS (
                SELECT song_id, account_id, score, accuracy, is_full_combo, stars, rank, api_rank, first_seen_at, end_time
                FROM overlay_rows
                UNION ALL
                SELECT base.song_id, base.account_id, base.score, base.accuracy, base.is_full_combo, base.stars,
                       base.rank, base.api_rank, base.first_seen_at, base.end_time
                FROM base_rows base
                WHERE (base.song_id, base.account_id) NOT IN (
                    SELECT overlay.song_id, overlay.account_id
                    FROM overlay_rows overlay
                )
            )
            SELECT song_id, account_id, score, accuracy, is_full_combo, stars, rank, api_rank, first_seen_at, end_time
            FROM resolved_rows
            """;
    }

    private string BuildCurrentStatePlayerScoresSql(
        bool hasSongIdFilter,
        bool includeAccountId = false,
        bool hasSongIdsFilter = false,
        bool useProjection = true)
    {
        var songFilterFor = new Func<string, string>(alias =>
            hasSongIdFilter
                ? $"AND {alias}.song_id = @songId"
                : hasSongIdsFilter
                    ? $"AND {alias}.song_id = ANY(@songIds)"
                    : string.Empty);
        var songFilter = songFilterFor("projection");
        var targetAccountFilter = includeAccountId
            ? "account_id = ANY(@accountIds)"
            : "account_id = @accountId";
        var branchTargetAccountFilter = includeAccountId
            ? "ANY(@accountIds)"
            : "@accountId";
        var accountFilter = includeAccountId
            ? "account_id = ANY(@accountIds)"
            : "account_id = @accountId";
        var accountProjection = includeAccountId ? "account_id, " : string.Empty;
        var allowLegacyRows = !UsePublishedScopeSourcesForRead && !UseSnapshotOverlayWorkerReaders ? "TRUE" : "FALSE";
        var allowUnmappedOverlayRows = UsePublishedScopeSourcesForRead ? "FALSE" : "TRUE";
        var projectedRows = useProjection
            ? $"""
                SELECT projection.account_id,
                       projection.song_id,
                       projection.score,
                       projection.accuracy,
                       projection.is_full_combo,
                       projection.stars,
                       projection.season,
                       projection.difficulty,
                       projection.percentile,
                       projection.end_time,
                       projection.rank::INT AS rank,
                       projection.api_rank
                FROM {SoloCurrentProjectionTable} projection
                JOIN ready_sources ready
                  ON ready.song_id = projection.song_id
                 AND ready.projection_generation =
                        projection.projection_generation
                WHERE projection.{targetAccountFilter}
                  AND projection.instrument = @instrument
                  {songFilter}
              """
            : """
                SELECT NULL::text AS account_id,
                       NULL::text AS song_id,
                       NULL::integer AS score,
                       NULL::integer AS accuracy,
                       NULL::boolean AS is_full_combo,
                       NULL::integer AS stars,
                       NULL::integer AS season,
                       NULL::integer AS difficulty,
                       NULL::double precision AS percentile,
                       NULL::text AS end_time,
                       NULL::integer AS rank,
                       NULL::integer AS api_rank
                WHERE FALSE
              """;
        return $"""
            WITH {BuildPlayerReadSourceCtes(
                filterSong: hasSongIdFilter,
                useProjection)},
            target_rows AS (
                SELECT le.song_id, le.account_id,
                       1 AS origin_precedence,
                       0 AS source_priority
                FROM leaderboard_entries le
                WHERE le.instrument = @instrument
                  AND le.account_id = {branchTargetAccountFilter}
                  AND {allowLegacyRows}
                  {songFilterFor("le")}
                  AND NOT EXISTS (
                      SELECT 1
                      FROM fallback_sources selected
                      WHERE selected.song_id = le.song_id
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM ready_sources ready
                      WHERE ready.song_id = le.song_id
                  )
                UNION ALL
                SELECT snapshot.song_id, snapshot.account_id,
                       1 AS origin_precedence,
                       0 AS source_priority
                FROM {LeaderboardEntriesSnapshotTable} snapshot
                JOIN missing_sources selected
                  ON selected.song_id = snapshot.song_id
                 AND selected.source_kind = 'snapshot'
                 AND selected.source_snapshot_id = snapshot.snapshot_id
                WHERE snapshot.instrument = @instrument
                  AND snapshot.account_id = {branchTargetAccountFilter}
                  {songFilterFor("snapshot")}
                UNION ALL
                SELECT overlay.song_id, overlay.account_id,
                       0 AS origin_precedence,
                       overlay.source_priority
                FROM {LeaderboardEntriesOverlayTable} overlay
                WHERE overlay.instrument = @instrument
                  AND overlay.account_id = {branchTargetAccountFilter}
                  {songFilterFor("overlay")}
                  AND (
                      (
                          {allowUnmappedOverlayRows}
                          AND NOT EXISTS (
                              SELECT 1
                              FROM ready_sources ready
                              WHERE ready.song_id = overlay.song_id
                          )
                      )
                      OR EXISTS (
                          SELECT 1 FROM missing_sources selected
                          WHERE selected.song_id = overlay.song_id
                      )
                  )
            ),
            affected_songs AS (
                SELECT DISTINCT song_id
                FROM target_rows
            ),
            fallback_base_rows AS (
                SELECT le.song_id, le.account_id, le.score, le.accuracy, le.is_full_combo, le.stars,
                       le.season, le.difficulty, le.percentile, le.end_time, le.api_rank, le.first_seen_at,
                       1 AS origin_precedence,
                       0 AS source_priority
                FROM leaderboard_entries le
                JOIN affected_songs affected
                  ON affected.song_id = le.song_id
                WHERE le.instrument = @instrument
                  AND {allowLegacyRows}
                  AND NOT EXISTS (
                      SELECT 1
                      FROM fallback_sources selected
                      WHERE selected.song_id = le.song_id
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM ready_sources ready
                      WHERE ready.song_id = le.song_id
                  )
                UNION ALL
                SELECT snapshot.song_id, snapshot.account_id, snapshot.score, snapshot.accuracy,
                       snapshot.is_full_combo, snapshot.stars, snapshot.season, snapshot.difficulty,
                       snapshot.percentile, snapshot.end_time, snapshot.api_rank, snapshot.first_seen_at,
                       1 AS origin_precedence,
                       0 AS source_priority
                FROM {LeaderboardEntriesSnapshotTable} snapshot
                JOIN missing_sources selected
                  ON selected.song_id = snapshot.song_id
                 AND selected.source_kind = 'snapshot'
                 AND selected.source_snapshot_id = snapshot.snapshot_id
                JOIN affected_songs affected
                  ON affected.song_id = snapshot.song_id
                WHERE snapshot.instrument = @instrument
                UNION ALL
                SELECT overlay.song_id, overlay.account_id, overlay.score, overlay.accuracy,
                       overlay.is_full_combo, overlay.stars, overlay.season, overlay.difficulty,
                       overlay.percentile, overlay.end_time, overlay.api_rank, overlay.first_seen_at,
                       0 AS origin_precedence,
                       overlay.source_priority
                FROM {LeaderboardEntriesOverlayTable} overlay
                JOIN affected_songs affected
                  ON affected.song_id = overlay.song_id
                WHERE overlay.instrument = @instrument
                  AND (
                      (
                          {allowUnmappedOverlayRows}
                          AND NOT EXISTS (
                              SELECT 1
                              FROM ready_sources ready
                              WHERE ready.song_id = overlay.song_id
                          )
                      )
                      OR EXISTS (
                          SELECT 1 FROM missing_sources selected
                          WHERE selected.song_id = overlay.song_id
                      )
                  )
            ),
            fallback_resolved_rows AS (
                SELECT DISTINCT ON (song_id, account_id)
                    song_id, account_id, score, accuracy, is_full_combo, stars, season,
                    difficulty, percentile, end_time, api_rank, first_seen_at
                FROM fallback_base_rows
                ORDER BY song_id, account_id, origin_precedence ASC, source_priority DESC
            ),
            fallback_ranked_rows AS (
                SELECT song_id, account_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time,
                       ROW_NUMBER() OVER (
                           PARTITION BY song_id
                           ORDER BY {SoloLeaderboardOrderingSql.OrderBy()})::INT AS rank,
                       api_rank
                FROM fallback_resolved_rows
            ),
            fallback_rows AS (
                SELECT account_id, song_id, score, accuracy, is_full_combo, stars, season,
                       difficulty, percentile, end_time, rank, api_rank
                FROM fallback_ranked_rows
                WHERE {accountFilter}
            ),
            projected_rows AS (
                {projectedRows}
            )
            SELECT {accountProjection}song_id, score, accuracy, is_full_combo, stars, season, difficulty, percentile, end_time, rank, api_rank
            FROM (
                SELECT account_id, song_id, score, accuracy, is_full_combo, stars, season,
                       difficulty, percentile, end_time, rank, api_rank
                FROM projected_rows
                UNION ALL
                SELECT account_id, song_id, score, accuracy, is_full_combo, stars, season,
                       difficulty, percentile, end_time, rank, api_rank
                FROM fallback_rows
            ) all_player_scores
            ORDER BY {accountProjection}song_id
            """;
    }

    private string BuildCurrentStatePlayerScoresForSongsSql(
        bool useProjection = true) =>
        BuildCurrentStatePlayerScoresSql(
            hasSongIdFilter: false,
            hasSongIdsFilter: true,
            useProjection: useProjection);

    private string BuildCurrentStatePlayerRankingsFallbackSql(
        bool hasSongIdFilter,
        bool useProjection)
    {
        var songFilter = hasSongIdFilter
            ? "AND le.song_id = @songId"
            : string.Empty;
        var snapshotSongFilter = hasSongIdFilter
            ? "AND snapshot.song_id = @songId"
            : string.Empty;
        var overlaySongFilter = hasSongIdFilter
            ? "AND overlay.song_id = @songId"
            : string.Empty;
        var allowLegacyRows =
            !UsePublishedScopeSourcesForRead
            && !UseSnapshotOverlayWorkerReaders
                ? "TRUE"
                : "FALSE";
        var allowUnmappedOverlayRows =
            UsePublishedScopeSourcesForRead
                ? "FALSE"
                : "TRUE";
        return $"""
            WITH {MaxThresholdsCte},
            {BuildPlayerReadSourceCtes(
                filterSong: hasSongIdFilter,
                useProjection)},
            target_rows AS (
                SELECT le.song_id, le.account_id,
                       1 AS origin_precedence,
                       0 AS source_priority
                FROM leaderboard_entries le
                WHERE le.instrument = @instrument
                  AND le.account_id = @accountId
                  AND {allowLegacyRows}
                  {songFilter}
                  AND NOT EXISTS (
                      SELECT 1
                      FROM fallback_sources selected
                      WHERE selected.song_id = le.song_id
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM ready_sources ready
                      WHERE ready.song_id = le.song_id
                  )
                UNION ALL
                SELECT snapshot.song_id, snapshot.account_id,
                       1 AS origin_precedence,
                       0 AS source_priority
                FROM {LeaderboardEntriesSnapshotTable} snapshot
                JOIN missing_sources selected
                  ON selected.song_id = snapshot.song_id
                 AND selected.source_kind = 'snapshot'
                 AND selected.source_snapshot_id = snapshot.snapshot_id
                WHERE snapshot.instrument = @instrument
                  AND snapshot.account_id = @accountId
                  {snapshotSongFilter}
                UNION ALL
                SELECT overlay.song_id, overlay.account_id,
                       0 AS origin_precedence,
                       overlay.source_priority
                FROM {LeaderboardEntriesOverlayTable} overlay
                WHERE overlay.instrument = @instrument
                  AND overlay.account_id = @accountId
                  {overlaySongFilter}
                  AND (
                      (
                          {allowUnmappedOverlayRows}
                          AND NOT EXISTS (
                              SELECT 1
                              FROM ready_sources ready
                              WHERE ready.song_id = overlay.song_id
                          )
                      )
                      OR EXISTS (
                          SELECT 1
                          FROM missing_sources selected
                          WHERE selected.song_id = overlay.song_id
                      )
                  )
            ),
            affected_songs AS (
                SELECT DISTINCT song_id
                FROM target_rows
            ),
            fallback_base_rows AS (
                SELECT le.song_id, le.account_id, le.score,
                       le.end_time, le.first_seen_at,
                       1 AS origin_precedence,
                       0 AS source_priority
                FROM leaderboard_entries le
                JOIN affected_songs affected
                  ON affected.song_id = le.song_id
                WHERE le.instrument = @instrument
                  AND {allowLegacyRows}
                  AND NOT EXISTS (
                      SELECT 1
                      FROM fallback_sources selected
                      WHERE selected.song_id = le.song_id
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM ready_sources ready
                      WHERE ready.song_id = le.song_id
                  )
                UNION ALL
                SELECT snapshot.song_id, snapshot.account_id, snapshot.score,
                       snapshot.end_time, snapshot.first_seen_at,
                       1 AS origin_precedence,
                       0 AS source_priority
                FROM {LeaderboardEntriesSnapshotTable} snapshot
                JOIN missing_sources selected
                  ON selected.song_id = snapshot.song_id
                 AND selected.source_kind = 'snapshot'
                 AND selected.source_snapshot_id = snapshot.snapshot_id
                JOIN affected_songs affected
                  ON affected.song_id = snapshot.song_id
                WHERE snapshot.instrument = @instrument
                UNION ALL
                SELECT overlay.song_id, overlay.account_id, overlay.score,
                       overlay.end_time, overlay.first_seen_at,
                       0 AS origin_precedence,
                       overlay.source_priority
                FROM {LeaderboardEntriesOverlayTable} overlay
                JOIN affected_songs affected
                  ON affected.song_id = overlay.song_id
                WHERE overlay.instrument = @instrument
                  AND (
                      (
                          {allowUnmappedOverlayRows}
                          AND NOT EXISTS (
                              SELECT 1
                              FROM ready_sources ready
                              WHERE ready.song_id = overlay.song_id
                          )
                      )
                      OR EXISTS (
                          SELECT 1
                          FROM missing_sources selected
                          WHERE selected.song_id = overlay.song_id
                      )
                  )
            ),
            fallback_resolved_rows AS (
                SELECT DISTINCT ON (song_id, account_id)
                       song_id, account_id, score, end_time, first_seen_at
                FROM fallback_base_rows
                ORDER BY song_id, account_id,
                         origin_precedence ASC,
                         source_priority DESC
            ),
            fallback_ranked_rows AS (
                SELECT resolved.song_id,
                       resolved.account_id,
                       ROW_NUMBER() OVER (
                           PARTITION BY resolved.song_id
                           ORDER BY {SoloLeaderboardOrderingSql.OrderBy("resolved")})
                           AS rank
                FROM fallback_resolved_rows resolved
                LEFT JOIN max_thresholds threshold
                  ON threshold.song_id = resolved.song_id
                WHERE resolved.score <= COALESCE(
                    threshold.max_score,
                    resolved.score + 1)
            )
            SELECT song_id, rank
            FROM fallback_ranked_rows
            WHERE account_id = @accountId
            """;
    }

    private sealed record LeaderboardOverlayWriteRow(
        string SongId,
        string Instrument,
        string AccountId,
        int Score,
        int Accuracy,
        bool IsFullCombo,
        int Stars,
        int Season,
        double Percentile,
        int Rank,
        string Source,
        int Difficulty,
        int ApiRank,
        string? EndTime,
        string? BandMembersJson,
        int? BandScore,
        int? BaseScore,
        int? InstrumentBonus,
        int? OverdriveBonus,
        string? InstrumentCombo,
        DateTime FirstSeenAt,
        DateTime LastUpdatedAt,
        int SourcePriority,
        string OverlayReason);

    private LeaderboardEntryDto ReadEntryDto(NpgsqlDataReader r) => new() { AccountId = r.GetString(0), Score = r.GetInt32(1), Accuracy = r.IsDBNull(2) ? 0 : r.GetInt32(2), IsFullCombo = !r.IsDBNull(3) && r.GetBoolean(3), Stars = r.IsDBNull(4) ? 0 : r.GetInt32(4), Season = r.IsDBNull(5) ? 0 : r.GetInt32(5), Difficulty = r.IsDBNull(6) ? 0 : r.GetInt32(6), Percentile = r.IsDBNull(7) ? 0 : r.GetDouble(7), EndTime = r.IsDBNull(8) ? null : r.GetString(8), Rank = r.FieldCount > 9 && !r.IsDBNull(9) ? (int)r.GetInt64(9) : 0, ApiRank = r.FieldCount > 11 && !r.IsDBNull(11) ? r.GetInt32(11) : 0, Source = r.FieldCount > 12 && !r.IsDBNull(12) ? r.GetString(12) : "scrape", OfflineAccuracyKnown = !r.IsDBNull(2), OfflineFullCombo = r.IsDBNull(3) ? null : r.GetBoolean(3), OfflineStars = r.IsDBNull(4) ? null : r.GetInt32(4), OfflineSeason = r.IsDBNull(5) ? null : r.GetInt32(5), OfflineDifficulty = r.IsDBNull(6) ? null : r.GetInt32(6), OfflinePercentile = r.IsDBNull(7) ? null : r.GetDouble(7) };
    private static LeaderboardEntry ReadCurrentStateEntry(NpgsqlDataReader r) => new()
    {
        AccountId = r.GetString(1),
        Score = r.GetInt32(2),
        Accuracy = r.IsDBNull(3) ? 0 : r.GetInt32(3),
        IsFullCombo = !r.IsDBNull(4) && r.GetBoolean(4),
        Stars = r.IsDBNull(5) ? 0 : r.GetInt32(5),
        Season = r.IsDBNull(6) ? 0 : r.GetInt32(6),
        Difficulty = r.IsDBNull(7) ? 0 : r.GetInt32(7),
        Percentile = r.IsDBNull(8) ? 0 : r.GetDouble(8),
        EndTime = r.IsDBNull(9) ? null : r.GetString(9),
        Rank = r.IsDBNull(10) ? 0 : r.GetInt32(10),
        ApiRank = r.IsDBNull(11) ? 0 : r.GetInt32(11),
        Source = r.IsDBNull(12) ? "scrape" : r.GetString(12),
    };
    private PlayerScoreDto ReadPlayerScore(NpgsqlDataReader r) => new() { SongId = r.GetString(0), Instrument = Instrument, Score = r.GetInt32(1), Accuracy = r.IsDBNull(2) ? 0 : r.GetInt32(2), IsFullCombo = !r.IsDBNull(3) && r.GetBoolean(3), Stars = r.IsDBNull(4) ? 0 : r.GetInt32(4), Season = r.IsDBNull(5) ? 0 : r.GetInt32(5), Difficulty = r.IsDBNull(6) ? 0 : r.GetInt32(6), Percentile = r.IsDBNull(7) ? 0 : r.GetDouble(7), EndTime = r.IsDBNull(8) ? null : r.GetString(8), Rank = r.IsDBNull(9) ? 0 : r.GetInt32(9), ApiRank = r.IsDBNull(10) ? 0 : r.GetInt32(10) };
    private static AccountRankingDto ReadAccountRanking(NpgsqlDataReader r) => new() { AccountId = r.GetString(0), SongsPlayed = r.GetInt32(1), TotalChartedSongs = r.GetInt32(2), Coverage = r.GetDouble(3), RawSkillRating = r.GetDouble(4), AdjustedSkillRating = r.GetDouble(5), AdjustedSkillRank = r.GetInt32(6), WeightedRating = r.GetDouble(7), WeightedRank = r.GetInt32(8), FcRate = r.GetDouble(9), FcRateRank = r.GetInt32(10), TotalScore = r.GetInt64(11), TotalScoreRank = r.GetInt32(12), MaxScorePercent = r.GetDouble(13), MaxScorePercentRank = r.GetInt32(14), AvgAccuracy = r.GetDouble(15), FullComboCount = r.GetInt32(16), AvgStars = r.GetDouble(17), BestRank = r.GetInt32(18), AvgRank = r.GetDouble(19), ComputedAt = r.GetDateTime(20).ToString("o"), RawMaxScorePercent = r.IsDBNull(21) ? null : r.GetDouble(21), RawWeightedRating = r.IsDBNull(22) ? null : r.GetDouble(22) };
    private static (string Column, string Direction) RankByColumn(string rankBy) => rankBy switch { "weighted" => ("weighted_rank", "ASC"), "fcrate" => ("fc_rate_rank", "ASC"), "totalscore" => ("total_score_rank", "ASC"), "maxscore" => ("max_score_percent_rank", "ASC"), _ => ("adjusted_skill_rank", "ASC") };

    /// <summary>Maps instrument name to the partition table name for TRUNCATE operations.</summary>
    private string GetPartitionName(string parentTable) => Instrument switch
    {
        "Solo_Guitar" => $"{parentTable}_solo_guitar",
        "Solo_Bass" => $"{parentTable}_solo_bass",
        "Solo_Drums" => $"{parentTable}_solo_drums",
        "Solo_Vocals" => $"{parentTable}_solo_vocals",
        "Solo_PeripheralGuitar" => $"{parentTable}_pro_guitar",
        "Solo_PeripheralBass" => $"{parentTable}_pro_bass",
        "Solo_PeripheralVocals" => $"{parentTable}_pro_vocals",
        "Solo_PeripheralCymbals" => $"{parentTable}_pro_cymbals",
        "Solo_PeripheralDrums" => $"{parentTable}_pro_drums",
        _ => throw new ArgumentException($"Unknown instrument: {Instrument}"),
    };

    private bool ResolveRankHistoryHasPrimaryKey()
    {
        using var conn = _ds.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT EXISTS (
                SELECT 1
                FROM pg_constraint
                WHERE conrelid = to_regclass(@tableName)
                  AND contype = 'p'
            )";
        cmd.Parameters.AddWithValue("tableName", "public.rank_history");
        var hasPrimaryKey = (bool)(cmd.ExecuteScalar() ?? false);
        if (!hasPrimaryKey)
            _log.LogWarning("rank_history has no primary key; using legacy same-day snapshot path for {Instrument}.", Instrument);
        return hasPrimaryKey;
    }

    // ── Materialized valid entries for ranking pipeline ───────────────

    /// <summary>
    /// Materializes the <c>leaderboard_entries × song_stats</c> join into a temp table
    /// for canonical base-ranking computation.
    ///
    /// The temp table (<c>_valid_entries</c>) lives for the lifetime of <paramref name="conn"/>
    /// and should be dropped explicitly or by closing the connection when done.
    ///
    /// Also creates <c>_valid_entries_overrides</c> for valid_score_overrides data.
    /// </summary>
    public void MaterializeValidEntries(NpgsqlConnection conn, double baseThreshold)
    {
        if (UseSnapshotOverlayWorkerReaders)
        {
            MaterializeCurrentStateValidEntries(conn, baseThreshold);
            return;
        }

        // Drop any leftover tables from a previous call on this connection
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "DROP TABLE IF EXISTS _valid_entries; DROP TABLE IF EXISTS _valid_entries_overrides";
            c.ExecuteNonQuery();
        }

        // Materialize the main join — this is the most expensive scan,
        // done once and reused for everything downstream.
        using (var c = conn.CreateCommand())
        {
            c.CommandTimeout = 0;
            c.CommandText = @"
                CREATE TEMP TABLE _valid_entries AS
                SELECT le.song_id, le.account_id, le.score, le.accuracy, le.is_full_combo, le.stars,
                       COALESCE(NULLIF(le.api_rank, 0), le.rank) AS effective_rank,
                       ss.entry_count, ss.log_weight, ss.max_score
                FROM leaderboard_entries le
                JOIN song_stats ss ON ss.song_id = le.song_id AND ss.instrument = le.instrument
                WHERE le.instrument = @instrument
                  AND ss.entry_count > 0
                  AND COALESCE(NULLIF(le.api_rank, 0), le.rank) > 0";
            c.Parameters.AddWithValue("instrument", Instrument);
            c.ExecuteNonQuery();
        }

        // Create indexes for downstream queries
        using (var c = conn.CreateCommand())
        {
            c.CommandTimeout = 0;
            c.CommandText = @"
                CREATE INDEX ON _valid_entries (account_id);
                CREATE INDEX ON _valid_entries (max_score, score) WHERE max_score IS NOT NULL AND max_score > 0;
                CREATE INDEX ON _valid_entries (song_id, score)";
            c.ExecuteNonQuery();
        }

        // Materialize valid_score_overrides with song_stats joined
        using (var c = conn.CreateCommand())
        {
            c.CommandText = @"
                CREATE TEMP TABLE _valid_entries_overrides AS
                SELECT vso.song_id, vso.account_id, vso.score,
                       COALESCE(vso.accuracy, 0) AS accuracy,
                       COALESCE(vso.is_full_combo, false) AS is_full_combo,
                       COALESCE(vso.stars, 0) AS stars,
                       ss.entry_count, ss.log_weight, ss.max_score
                FROM valid_score_overrides vso
                JOIN song_stats ss ON ss.song_id = vso.song_id AND ss.instrument = vso.instrument
                WHERE vso.instrument = @instrument AND ss.entry_count > 0";
            c.Parameters.AddWithValue("instrument", Instrument);
            c.ExecuteNonQuery();
        }

        using (var c = conn.CreateCommand())
        {
            c.CommandTimeout = 0;
            c.CommandText = "ANALYZE _valid_entries; ANALYZE _valid_entries_overrides";
            c.ExecuteNonQuery();
        }
    }

    public void MaterializeCurrentStateValidEntries(NpgsqlConnection conn, double baseThreshold)
        => MaterializeCurrentStateValidEntriesCore(
            conn,
            transaction: null,
            currentCatalogSongIds: null,
            baseThreshold);

    public void MaterializeCurrentStateValidEntries(
        NpgsqlConnection conn,
        IReadOnlyCollection<string> currentCatalogSongIds,
        double baseThreshold)
        => MaterializeCurrentStateValidEntriesCore(
            conn,
            transaction: null,
            currentCatalogSongIds,
            baseThreshold);

    public void MaterializeCurrentStateValidEntries(
        NpgsqlConnection conn,
        NpgsqlTransaction? transaction,
        double baseThreshold)
        => MaterializeCurrentStateValidEntriesCore(
            conn,
            transaction,
            currentCatalogSongIds: null,
            baseThreshold);

    public void MaterializeCurrentStateValidEntries(
        NpgsqlConnection conn,
        NpgsqlTransaction? transaction,
        IReadOnlyCollection<string> currentCatalogSongIds,
        double baseThreshold)
        => MaterializeCurrentStateValidEntriesCore(
            conn,
            transaction,
            currentCatalogSongIds,
            baseThreshold);

    private void MaterializeCurrentStateValidEntriesCore(
        NpgsqlConnection conn,
        NpgsqlTransaction? transaction,
        IReadOnlyCollection<string>? currentCatalogSongIds,
        double baseThreshold)
    {
        ArgumentNullException.ThrowIfNull(conn);
        if (transaction is not null
            && !ReferenceEquals(transaction.Connection, conn))
        {
            throw new ArgumentException(
                "The ranking materialization transaction must belong to the supplied connection.",
                nameof(transaction));
        }
        var filterCurrentCatalog = currentCatalogSongIds is not null;
        var catalogSongIds = currentCatalogSongIds?
            .Where(static songId => !string.IsNullOrWhiteSpace(songId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray()
            ?? [];
        using (var c = conn.CreateCommand())
        {
            c.Transaction = transaction;
            c.CommandText = "DROP TABLE IF EXISTS _valid_entries; DROP TABLE IF EXISTS _valid_entries_overrides";
            c.ExecuteNonQuery();
        }

        using (var c = conn.CreateCommand())
        {
            c.Transaction = transaction;
            c.CommandTimeout = 0;
            c.CommandText = $"""
                CREATE TEMP TABLE _valid_entries AS
                WITH current_rows AS (
                    {BuildCurrentStateResolvedEntriesSql()}
                )
                SELECT current_rows.song_id, current_rows.account_id, current_rows.score, current_rows.accuracy, current_rows.is_full_combo, current_rows.stars,
                       COALESCE(NULLIF(current_rows.api_rank, 0), current_rows.rank) AS effective_rank,
                       ss.entry_count, ss.log_weight, ss.max_score
                FROM current_rows
                JOIN song_stats ss ON ss.song_id = current_rows.song_id AND ss.instrument = @instrument
                WHERE ss.entry_count > 0
                  AND (NOT @filterCurrentCatalog OR current_rows.song_id = ANY(@currentCatalogSongIds))
                  AND COALESCE(NULLIF(current_rows.api_rank, 0), current_rows.rank) > 0
                """;
            c.Parameters.AddWithValue("instrument", Instrument);
            c.Parameters.AddWithValue(
                "filterCurrentCatalog",
                filterCurrentCatalog);
            c.Parameters.Add(
                "currentCatalogSongIds",
                NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
                catalogSongIds;
            c.ExecuteNonQuery();
        }

        using (var c = conn.CreateCommand())
        {
            c.Transaction = transaction;
            c.CommandTimeout = 0;
            c.CommandText = @"
                CREATE INDEX ON _valid_entries (account_id);
                CREATE INDEX ON _valid_entries (max_score, score) WHERE max_score IS NOT NULL AND max_score > 0;
                CREATE INDEX ON _valid_entries (song_id, score)";
            c.ExecuteNonQuery();
        }

        // Override ranks are computed later against _valid_entries (see
        // ComputeAccountRankingsFromMaterialized). Here we only keep overrides
        // whose account still has a current row, and the constant song filter
        // lets the planner resolve current state for just those songs instead
        // of the whole instrument.
        var overrideSongIds = new List<string>();
        using (var c = conn.CreateCommand())
        {
            c.Transaction = transaction;
            c.CommandText = "SELECT DISTINCT song_id FROM valid_score_overrides WHERE instrument = @instrument";
            c.Parameters.AddWithValue("instrument", Instrument);
            using var reader = c.ExecuteReader();
            while (reader.Read())
                overrideSongIds.Add(reader.GetString(0));
        }

        using (var c = conn.CreateCommand())
        {
            c.Transaction = transaction;
            c.CommandTimeout = 0;
            c.CommandText = $"""
                CREATE TEMP TABLE _valid_entries_overrides AS
                WITH current_rows AS (
                    {BuildCurrentStateResolvedEntriesSql()}
                )
                SELECT vso.song_id, vso.account_id, vso.score,
                       COALESCE(vso.accuracy, 0) AS accuracy,
                       COALESCE(vso.is_full_combo, false) AS is_full_combo,
                       COALESCE(vso.stars, 0) AS stars,
                       ss.entry_count, ss.log_weight, ss.max_score
                FROM valid_score_overrides vso
                JOIN current_rows current_member ON current_member.song_id = vso.song_id AND current_member.account_id = vso.account_id
                JOIN song_stats ss ON ss.song_id = vso.song_id AND ss.instrument = vso.instrument
                WHERE vso.instrument = @instrument
                  AND current_member.song_id = ANY(@overrideSongIds)
                  AND (NOT @filterCurrentCatalog OR vso.song_id = ANY(@currentCatalogSongIds))
                  AND ss.entry_count > 0
                """;
            c.Parameters.AddWithValue("instrument", Instrument);
            c.Parameters.Add(
                "overrideSongIds",
                NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
                overrideSongIds.ToArray();
            c.Parameters.AddWithValue(
                "filterCurrentCatalog",
                filterCurrentCatalog);
            c.Parameters.Add(
                "currentCatalogSongIds",
                NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
                catalogSongIds;
            c.ExecuteNonQuery();
        }

        using (var c = conn.CreateCommand())
        {
            c.Transaction = transaction;
            c.CommandTimeout = 0;
            c.CommandText = "ANALYZE _valid_entries; ANALYZE _valid_entries_overrides";
            c.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Compute account rankings from the materialized <c>_valid_entries</c> temp table.
    /// Must be called on the same connection that created the temp table.
    /// </summary>
    public int ComputeAccountRankingsFromMaterialized(
        NpgsqlConnection conn, int totalChartedSongs,
        int credibilityThreshold, double populationMedian, double thresholdMultiplier)
    {
        using var tx = conn.BeginTransaction();
        var rows = ComputeAccountRankingsFromMaterialized(
            conn,
            tx,
            totalChartedSongs,
            credibilityThreshold,
            populationMedian,
            thresholdMultiplier);
        tx.Commit();
        return rows;
    }

    public int ComputeAccountRankingsFromMaterialized(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        int totalChartedSongs,
        int credibilityThreshold,
        double populationMedian,
        double thresholdMultiplier)
    {
        ArgumentNullException.ThrowIfNull(conn);
        ArgumentNullException.ThrowIfNull(tx);
        if (!ReferenceEquals(tx.Connection, conn))
        {
            throw new ArgumentException(
                "The account-ranking transaction must belong to the supplied connection.",
                nameof(tx));
        }
        using (var c = conn.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = $"TRUNCATE {GetPartitionName("account_rankings")}";
            c.ExecuteNonQuery();
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 0;
        cmd.CommandText =
            "WITH ValidEntries AS (" +
            "SELECT song_id, account_id, score, accuracy, is_full_combo, stars, effective_rank, entry_count, log_weight, max_score " +
            "FROM _valid_entries WHERE score <= COALESCE(FLOOR(max_score * @threshold)::INTEGER, score + 1) " +
            "UNION ALL " +
            "SELECT o.song_id, o.account_id, o.score, o.accuracy, o.is_full_combo, o.stars, " +
            "(SELECT COUNT(*) + 1 FROM _valid_entries le2 " +
            "WHERE le2.song_id = o.song_id AND le2.score > o.score " +
            "AND le2.score <= COALESCE(FLOOR(le2.max_score * @threshold)::INTEGER, le2.score + 1) AND le2.account_id != o.account_id), " +
            "o.entry_count, o.log_weight, o.max_score " +
            "FROM _valid_entries_overrides o), " +
            "Aggregated AS (" +
            "SELECT v.account_id, COUNT(*) AS songs_played, @totalCharted AS total_charted_songs, CAST(COUNT(*) AS DOUBLE PRECISION) / @totalCharted AS coverage, AVG(CAST(v.effective_rank AS DOUBLE PRECISION) / v.entry_count) AS raw_skill_rating, SUM((CAST(v.effective_rank AS DOUBLE PRECISION) / v.entry_count) * v.log_weight) / NULLIF(SUM(v.log_weight), 0) AS weighted_rating, CAST(SUM(CASE WHEN v.is_full_combo THEN 1 ELSE 0 END) AS DOUBLE PRECISION) / @totalCharted AS fc_rate, SUM(v.score) AS total_score, AVG(CASE WHEN v.max_score IS NOT NULL AND v.max_score > 0 THEN LEAST(CAST(v.score AS DOUBLE PRECISION) / v.max_score, @threshold) ELSE NULL END) AS max_score_percent, AVG(v.accuracy) AS avg_accuracy, SUM(CASE WHEN v.is_full_combo THEN 1 ELSE 0 END) AS full_combo_count, AVG(v.stars) AS avg_stars, MIN(v.effective_rank) AS best_rank, AVG(CAST(v.effective_rank AS DOUBLE PRECISION)) AS avg_rank FROM ValidEntries v GROUP BY v.account_id), " +
            "WithBayesian AS (SELECT *, (songs_played * raw_skill_rating + @m * @C) / (songs_played + @m) AS adjusted_skill_rating, (songs_played * COALESCE(weighted_rating, 1.0) + @m * @C) / (songs_played + @m) AS adjusted_weighted_rating, (songs_played * COALESCE(max_score_percent, 0.5) + @m * @C) / (songs_played + @m) AS adjusted_max_score_percent FROM Aggregated), " +
            "Ranked AS (SELECT *, ROW_NUMBER() OVER (ORDER BY adjusted_skill_rating ASC, songs_played DESC, total_score DESC, full_combo_count DESC, account_id ASC) AS adjusted_skill_rank, ROW_NUMBER() OVER (ORDER BY adjusted_weighted_rating ASC, songs_played DESC, total_score DESC, full_combo_count DESC, account_id ASC) AS weighted_rank, ROW_NUMBER() OVER (ORDER BY fc_rate DESC, total_score DESC, songs_played DESC, adjusted_skill_rating ASC, account_id ASC) AS fc_rate_rank, ROW_NUMBER() OVER (ORDER BY total_score DESC, songs_played DESC, adjusted_skill_rating ASC, account_id ASC) AS total_score_rank, ROW_NUMBER() OVER (ORDER BY adjusted_max_score_percent DESC, songs_played DESC, adjusted_skill_rating ASC, account_id ASC) AS max_score_percent_rank FROM WithBayesian) " +
            "INSERT INTO account_rankings (account_id, instrument, songs_played, total_charted_songs, coverage, raw_skill_rating, adjusted_skill_rating, adjusted_skill_rank, weighted_rating, weighted_rank, fc_rate, fc_rate_rank, total_score, total_score_rank, max_score_percent, max_score_percent_rank, avg_accuracy, full_combo_count, avg_stars, best_rank, avg_rank, raw_max_score_percent, raw_weighted_rating, computed_at) " +
            "SELECT account_id, @instrument, songs_played, total_charted_songs, coverage, raw_skill_rating, adjusted_skill_rating, adjusted_skill_rank, adjusted_weighted_rating, weighted_rank, fc_rate, fc_rate_rank, total_score, total_score_rank, adjusted_max_score_percent, max_score_percent_rank, avg_accuracy, full_combo_count, avg_stars, best_rank, avg_rank, max_score_percent, weighted_rating, @now FROM Ranked";
        cmd.Parameters.AddWithValue("instrument", Instrument);
        cmd.Parameters.AddWithValue("totalCharted", totalChartedSongs);
        cmd.Parameters.AddWithValue("m", credibilityThreshold);
        cmd.Parameters.AddWithValue("C", populationMedian);
        cmd.Parameters.AddWithValue("threshold", thresholdMultiplier);
        var computedAt = DateTime.UtcNow;
        cmd.Parameters.AddWithValue("now", computedAt);
        int rows = cmd.ExecuteNonQuery();
        UpsertAccountRankingStats(conn, tx, rows, computedAt);
        return rows;
    }

    /// <summary>
    /// Opens and returns a raw connection for use by the ranking pipeline.
    /// The caller is responsible for disposing the connection.
    /// </summary>
    public NpgsqlConnection OpenConnection() => _ds.OpenConnection();

    public void Dispose() { }
}
