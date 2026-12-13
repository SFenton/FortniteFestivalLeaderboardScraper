using System.Collections.Concurrent;
using System.Diagnostics;
using FSTService.Scraping;
using Npgsql;
using NpgsqlTypes;

namespace FSTService.Persistence;

public sealed partial class MetaDatabase
{
    private const int DefaultPruneMaxScopesPerBatch = 200;
    private const int DefaultPruneRowBudget = 25_000;
    private const int MinimumPruneRowBudget = 5_000;
    private static readonly TimeSpan DefaultPruneWallClockBudget =
        TimeSpan.FromMinutes(10);
    internal Action<string, int>?
        BandProjectionPruneBeforeClearTestHook
    { get; set; }

    public BandProjectionPruneResult
        PruneSupersededBandProjectionEntries(
            CancellationToken ct = default) =>
        PruneSupersededBandProjectionEntries(
            DefaultPruneMaxScopesPerBatch,
            DefaultPruneRowBudget,
            DefaultPruneWallClockBudget,
            ct);

    internal BandProjectionPruneResult
        PruneSupersededBandProjectionEntries(
            int maxScopesPerBatch,
            int rowBudget,
            TimeSpan wallClockBudget,
            CancellationToken ct = default)
    {
        if (maxScopesPerBatch <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(maxScopesPerBatch));
        if (rowBudget <= 0)
            throw new ArgumentOutOfRangeException(nameof(rowBudget));
        if (wallClockBudget <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(wallClockBudget));

        var started = Stopwatch.StartNew();
        var results =
            new ConcurrentBag<BandProjectionPruneResult>();
        Parallel.ForEach(
            BandInstrumentMapping.AllBandTypes,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 3,
                CancellationToken = ct,
            },
            bandType =>
                results.Add(
                    PruneSupersededBandProjectionPartition(
                        bandType,
                        maxScopesPerBatch,
                        rowBudget,
                        wallClockBudget,
                        started,
                        ct)));

        var deletedRows =
            results.Sum(static result => result.DeletedRows);
        var clearedScopes =
            results.Sum(static result => result.ClearedScopes);
        var completed =
            results.All(static result => result.Completed);
        if (deletedRows > 0 || clearedScopes > 0 || !completed)
        {
            _log.LogInformation(
                "Band projection prune completed={Completed}; deleted {DeletedRows:N0} superseded row(s) and cleared {ClearedScopes:N0} scope flag(s) in {ElapsedMs:N3} ms.",
                completed,
                deletedRows,
                clearedScopes,
                started.Elapsed.TotalMilliseconds);
        }

        return new BandProjectionPruneResult(
            deletedRows,
            clearedScopes,
            completed);
    }

    private BandProjectionPruneResult
        PruneSupersededBandProjectionPartition(
            string bandType,
            int initialMaxScopesPerBatch,
            int initialRowBudget,
            TimeSpan wallClockBudget,
            Stopwatch invocationStopwatch,
            CancellationToken ct)
    {
        using var conn = _ds.OpenConnection();
        using (var timeouts = conn.CreateCommand())
        {
            timeouts.CommandText = """
                SET lock_timeout = '1s';
                SET statement_timeout = '30s';
                """;
            timeouts.ExecuteNonQuery();
        }
        long deletedRows = 0;
        var clearedScopes = 0;
        var maxScopesPerBatch = initialMaxScopesPerBatch;
        var rowBudget = initialRowBudget;
        var stalledPasses = 0;

        while (invocationStopwatch.Elapsed < wallClockBudget)
        {
            ct.ThrowIfCancellationRequested();
            PruneWorkItem[] work;
            long batchDeletedRows;
            int batchClearedScopes;
            try
            {
                (work, batchDeletedRows) =
                    DeleteSupersededBandProjectionBatch(
                        conn,
                        bandType,
                        maxScopesPerBatch,
                        rowBudget);
                if (work.Length == 0)
                    return new BandProjectionPruneResult(
                        deletedRows,
                        clearedScopes,
                        Completed: true);

                deletedRows += batchDeletedRows;
                batchClearedScopes =
                    ClearUnchangedPruneFlags(
                        conn,
                        bandType,
                        work);
            }
            catch (PostgresException ex)
                when (ex.SqlState is "55P03" or "57014")
            {
                if (maxScopesPerBatch == 1
                    && rowBudget == MinimumPruneRowBudget)
                {
                    _log.LogWarning(
                        ex,
                        "Band projection prune stopped for {BandType} at its minimum batch size after a lock or statement timeout.",
                        bandType);
                    return new BandProjectionPruneResult(
                        deletedRows,
                        clearedScopes,
                        Completed: false);
                }

                maxScopesPerBatch =
                    Math.Max(1, maxScopesPerBatch / 2);
                rowBudget = Math.Max(
                    MinimumPruneRowBudget,
                    rowBudget / 2);
                _log.LogInformation(
                    ex,
                    "Band projection prune reduced {BandType} batch limits to {ScopeLimit:N0} scope(s) and {RowBudget:N0} row(s) after a lock or statement timeout.",
                    bandType,
                    maxScopesPerBatch,
                    rowBudget);
                continue;
            }

            clearedScopes += batchClearedScopes;
            if (batchClearedScopes == 0)
            {
                stalledPasses++;
                if (stalledPasses >= 3)
                {
                    _log.LogInformation(
                        "Band projection prune stopped for {BandType} after three passes without clearing a scope; pending work will be retried after concurrent rebuild activity settles.",
                        bandType);
                    return new BandProjectionPruneResult(
                        deletedRows,
                        clearedScopes,
                        Completed: false);
                }
            }
            else
            {
                stalledPasses = 0;
            }
        }

        return new BandProjectionPruneResult(
            deletedRows,
            clearedScopes,
            Completed: false);
    }

    private static (PruneWorkItem[] Work, long DeletedRows)
        DeleteSupersededBandProjectionBatch(
            NpgsqlConnection conn,
            string bandType,
            int maxScopesPerBatch,
            int rowBudget)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 30;
        cmd.CommandText = """
            WITH ranked AS (
                SELECT
                    song_id,
                    ranking_scope,
                    scope_combo_id,
                    published_generation,
                    projection_generation,
                    ROW_NUMBER() OVER (
                        ORDER BY song_id,
                            ranking_scope,
                            scope_combo_id
                    ) AS rn,
                    SUM(
                        GREATEST(
                            published_row_count,
                            row_count,
                            1)
                    ) OVER (
                        ORDER BY song_id,
                            ranking_scope,
                            scope_combo_id
                        ROWS BETWEEN UNBOUNDED PRECEDING
                            AND CURRENT ROW
                    ) AS cum_rows
                FROM band_current_projection_scope
                WHERE prune_pending = TRUE
                  AND band_type = @bandType
                ORDER BY song_id,
                    ranking_scope,
                    scope_combo_id
                LIMIT @maxScopesPerBatch
            ),
            work AS (
                SELECT
                    song_id,
                    ranking_scope,
                    scope_combo_id,
                    published_generation,
                    projection_generation
                FROM ranked
                WHERE rn = 1 OR cum_rows <= @rowBudget
            ),
            deleted AS (
                DELETE FROM current_band_leaderboard_entries entries
                USING work
                WHERE entries.band_type = @bandType
                  AND entries.song_id = work.song_id
                  AND entries.ranking_scope = work.ranking_scope
                  AND entries.scope_combo_id = work.scope_combo_id
                  AND entries.projection_generation
                      IS DISTINCT FROM work.published_generation
                  AND entries.projection_generation
                      IS DISTINCT FROM work.projection_generation
                RETURNING 1
            )
            SELECT
                work.song_id,
                work.ranking_scope,
                work.scope_combo_id,
                work.published_generation,
                work.projection_generation,
                (SELECT COUNT(*) FROM deleted)::BIGINT AS deleted_rows
            FROM work;
            """;
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue(
            "maxScopesPerBatch",
            maxScopesPerBatch);
        cmd.Parameters.AddWithValue("rowBudget", rowBudget);

        var work = new List<PruneWorkItem>();
        long deletedRows = 0;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            work.Add(
                new PruneWorkItem(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3)
                        ? null
                        : reader.GetInt64(3),
                    reader.GetInt64(4)));
            deletedRows = reader.GetInt64(5);
        }
        return (work.ToArray(), deletedRows);
    }

    private int ClearUnchangedPruneFlags(
        NpgsqlConnection conn,
        string bandType,
        IReadOnlyCollection<PruneWorkItem> work)
    {
        BandProjectionPruneBeforeClearTestHook?.Invoke(
            bandType,
            work.Count);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 30;
        cmd.CommandText = """
            WITH lockable AS (
                SELECT scope.song_id,
                       scope.ranking_scope,
                       scope.scope_combo_id
                FROM band_current_projection_scope scope
                JOIN unnest(
                        @songIds::TEXT[],
                        @rankingScopes::TEXT[],
                        @comboIds::TEXT[],
                        @pubGens::BIGINT[],
                        @projGens::BIGINT[]
                     ) AS work(
                         song_id,
                         ranking_scope,
                         scope_combo_id,
                         published_generation,
                         projection_generation)
                  ON scope.song_id = work.song_id
                 AND scope.ranking_scope = work.ranking_scope
                 AND scope.scope_combo_id = work.scope_combo_id
                WHERE scope.band_type = @bandType
                  AND scope.prune_pending = TRUE
                  AND scope.published_generation
                      IS NOT DISTINCT FROM work.published_generation
                  AND scope.projection_generation
                      IS NOT DISTINCT FROM work.projection_generation
                FOR UPDATE OF scope SKIP LOCKED
            )
            UPDATE band_current_projection_scope scope
            SET prune_pending = FALSE,
                updated_at = @now
            FROM lockable
            WHERE scope.band_type = @bandType
              AND scope.song_id = lockable.song_id
              AND scope.ranking_scope = lockable.ranking_scope
              AND scope.scope_combo_id = lockable.scope_combo_id;
            """;
        cmd.Parameters.AddWithValue(
            "songIds",
            NpgsqlDbType.Array | NpgsqlDbType.Text,
            work.Select(static item => item.SongId).ToArray());
        cmd.Parameters.AddWithValue(
            "rankingScopes",
            NpgsqlDbType.Array | NpgsqlDbType.Text,
            work.Select(
                    static item => item.RankingScope)
                .ToArray());
        cmd.Parameters.AddWithValue(
            "comboIds",
            NpgsqlDbType.Array | NpgsqlDbType.Text,
            work.Select(
                    static item => item.ScopeComboId)
                .ToArray());
        cmd.Parameters.AddWithValue(
            "pubGens",
            NpgsqlDbType.Array | NpgsqlDbType.Bigint,
            work.Select(
                    static item => item.PublishedGeneration)
                .ToArray());
        cmd.Parameters.AddWithValue(
            "projGens",
            NpgsqlDbType.Array | NpgsqlDbType.Bigint,
            work.Select(
                    static item => item.ProjectionGeneration)
                .ToArray());
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("now", DateTime.UtcNow);
        return cmd.ExecuteNonQuery();
    }

    private sealed record PruneWorkItem(
        string SongId,
        string RankingScope,
        string ScopeComboId,
        long? PublishedGeneration,
        long ProjectionGeneration);
}
