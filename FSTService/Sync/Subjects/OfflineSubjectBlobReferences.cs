using FSTService.Sync.Offline;
using Npgsql;

namespace FSTService.Sync.Subjects;

/// <summary>Live subject blob references for the shared 24-hour garbage collector.</summary>
public sealed class OfflineSubjectBlobReferences(NpgsqlDataSource source) : IOfflineBlobReferenceSource
{
    public async Task<IReadOnlySet<string>> GetReferencedSha256sAsync(CancellationToken ct)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT DISTINCT elem->>'sha256' FROM sync_offline_subject,
            LATERAL jsonb_array_elements(COALESCE(manifest_json->'shards','[]'::jsonb)) elem
            WHERE elem->>'sha256' IS NOT NULL
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(ct)) set.Add(reader.GetString(0));
        return set;
    }
}
