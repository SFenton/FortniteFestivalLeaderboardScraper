using System.Text.Json;
using Npgsql;

namespace FSTService.Sync.Subjects;

/// <summary>Strictly read-only, repeatable registration and subject snapshot.</summary>
public sealed class OfflineSubjectReadStore(NpgsqlDataSource source)
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public async Task<IReadOnlyDictionary<string, OfflineSubjectReadResult>> ReadAsync(IReadOnlyList<OfflineSubjectKey> subjects, CancellationToken ct)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL statement_timeout='2s';", conn, tx))
            await setup.ExecuteNonQueryAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT k.kind,k.id,
              CASE k.kind WHEN 0 THEN EXISTS (SELECT 1 FROM registered_users u WHERE u.account_id=k.id)
              ELSE EXISTS (SELECT 1 FROM registered_bands b WHERE b.band_id=k.id) END,
              s.epoch,s.revision,s.publication_id,s.status,s.manifest_json::text,
              current_setting('transaction_read_only'),pg_current_xact_id_if_assigned()
            FROM unnest(@kinds::smallint[],@ids::text[]) AS k(kind,id)
            LEFT JOIN sync_offline_subject s ON s.subject_kind=k.kind AND s.subject_id=k.id
            """, conn, tx);
        cmd.Parameters.AddWithValue("kinds", subjects.Select(s => s.Kind).ToArray());
        cmd.Parameters.AddWithValue("ids", subjects.Select(s => s.Id).ToArray());
        var result = new Dictionary<string, OfflineSubjectReadResult>(StringComparer.Ordinal);
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                if (reader.GetString(8) != "on" || !reader.IsDBNull(9))
                    throw new InvalidOperationException("Subject snapshot transaction is not strictly read-only.");
                var key = new OfflineSubjectKey(reader.GetInt16(0), reader.GetString(1));
                result[key.WireKey] = new(key, reader.GetBoolean(2), reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetInt64(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : JsonSerializer.Deserialize<OfflineSubjectManifest>(reader.GetString(7), JsonOptions));
            }
        await tx.CommitAsync(ct);
        return result;
    }
}
