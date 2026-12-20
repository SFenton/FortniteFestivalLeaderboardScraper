using System.Data;
using Npgsql;
using NpgsqlTypes;

namespace FSTService.Sync.Subjects;

/// <summary>Transactional lifecycle queue and orphan cleanup SQL shared by all host roles.</summary>
public static class OfflineSubjectSql
{
    public const string EnqueueSql = """
        INSERT INTO sync_offline_subject_queue(subject_kind,subject_id,priority,enqueued_at)
        SELECT d.kind,d.id,@priority,clock_timestamp()
        FROM (SELECT DISTINCT k.kind,LOWER(k.id) AS id FROM unnest(@kinds::smallint[],@ids::text[]) k(kind,id)) d
        ON CONFLICT(subject_kind,subject_id) DO UPDATE SET
          priority=LEAST(sync_offline_subject_queue.priority,EXCLUDED.priority),enqueued_at=EXCLUDED.enqueued_at
        """;
    public const string CleanupLockSql = "SELECT pg_advisory_xact_lock(hashtextextended('fst.offline-subject-cleanup',0))";
    public const string CleanupSql = """
        WITH gone AS (
          DELETE FROM sync_offline_subject s WHERE (@scopeIds::text[] IS NULL OR s.subject_id=ANY(@scopeIds))
          AND ((s.subject_kind=0 AND NOT EXISTS(SELECT 1 FROM registered_users u WHERE u.account_id=s.subject_id))
            OR (s.subject_kind=1 AND NOT EXISTS(SELECT 1 FROM registered_bands b WHERE b.band_id=s.subject_id))) RETURNING 1),
        q AS (
          DELETE FROM sync_offline_subject_queue qq WHERE (@scopeIds::text[] IS NULL OR qq.subject_id=ANY(@scopeIds))
          AND ((qq.subject_kind=0 AND NOT EXISTS(SELECT 1 FROM registered_users u WHERE u.account_id=qq.subject_id))
            OR (qq.subject_kind=1 AND NOT EXISTS(SELECT 1 FROM registered_bands b WHERE b.band_id=qq.subject_id))) RETURNING 1)
        UPDATE sync_offline_watermark SET revision=revision+1,updated_at=now()
        WHERE key='offline-subjects' AND EXISTS(SELECT 1 FROM gone)
        """;
    public const string MarkUnreferencedSql = """
        UPDATE sync_offline_blob b SET unreferenced_since=now()
        WHERE b.domain='offline-subjects' AND b.unreferenced_since IS NULL
          AND (@candidates::text[] IS NULL OR b.sha256=ANY(@candidates))
          AND NOT EXISTS (
            SELECT 1 FROM sync_offline_subject s,
            LATERAL jsonb_array_elements(COALESCE(s.manifest_json->'shards','[]'::jsonb)) elem
            WHERE elem->>'sha256'=b.sha256)
        """;
    public static void Enqueue(NpgsqlConnection conn, NpgsqlTransaction tx, short priority, IEnumerable<short> kinds, IEnumerable<string> ids)
    {
        var pairs = kinds.Zip(ids)
            .Where(p => p.First != 0 || OfflineSubjectKey.IsHexAccountId(p.Second))
            .Select(p => (p.First, OfflineSubjectKey.Normalize(p.Second)))
            .Distinct()
            .ToArray();
        if (pairs.Length == 0) return;
        using var cmd = new NpgsqlCommand(EnqueueSql, conn, tx);
        cmd.Parameters.AddWithValue("priority", priority);
        cmd.Parameters.AddWithValue("kinds", pairs.Select(p => p.Item1).ToArray());
        cmd.Parameters.AddWithValue("ids", pairs.Select(p => p.Item2).ToArray());
        cmd.ExecuteNonQuery();
    }
    public static void CleanupUnregistered(NpgsqlConnection conn, NpgsqlTransaction tx, string[]? scopeIds)
    {
        // Serialize concurrent unregistrations before CleanupSql takes its READ COMMITTED snapshot.
        using (var lockCmd = new NpgsqlCommand(CleanupLockSql, conn, tx))
            lockCmd.ExecuteNonQuery();
        using var cmd = new NpgsqlCommand(CleanupSql, conn, tx);
        cmd.Parameters.Add("scopeIds", NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
            scopeIds is null ? DBNull.Value : scopeIds.Select(OfflineSubjectKey.Normalize).ToArray();
        if (cmd.ExecuteNonQuery() == 0) return;
        using var mark = new NpgsqlCommand(MarkUnreferencedSql, conn, tx);
        mark.Parameters.Add("candidates", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = DBNull.Value;
        mark.ExecuteNonQuery();
    }

    public static async Task CleanupUnregisteredAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string[]? scopeIds, CancellationToken ct)
    {
        // Serialize concurrent unregistrations before CleanupSql takes its READ COMMITTED snapshot.
        await using (var lockCmd = new NpgsqlCommand(CleanupLockSql, conn, tx))
            await lockCmd.ExecuteNonQueryAsync(ct);
        await using var cmd = new NpgsqlCommand(CleanupSql, conn, tx);
        cmd.Parameters.Add("scopeIds", NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
            scopeIds is null ? DBNull.Value : scopeIds.Select(OfflineSubjectKey.Normalize).ToArray();
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) return;
        await using var mark = new NpgsqlCommand(MarkUnreferencedSql, conn, tx);
        mark.Parameters.Add("candidates", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = DBNull.Value;
        await mark.ExecuteNonQueryAsync(ct);
    }
}
