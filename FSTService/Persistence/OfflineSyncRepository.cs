using System.Text.Json;
using FSTService.Sync.Offline;
using Npgsql;

namespace FSTService.Persistence;

/// <summary>Atomic offline manifest reads and serialized global publication commits.</summary>
public sealed class OfflineSyncRepository(NpgsqlDataSource source) : IOfflineSubjectWatermarkReader
{
    public const long OfflineGlobalWriteLockId = 7311506720944717313L;
    internal const string PublicationGuardSql = """
        SELECT current_publication_id,public_reads_frozen,updated_at
        FROM scrape_publication_state WHERE id=TRUE FOR SHARE
        """;

    public async Task<OfflineSyncSnapshot> ReadSnapshotAsync(CancellationToken ct)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        await using (var cmd = new NpgsqlCommand("SET TRANSACTION READ ONLY", conn, tx)) await cmd.ExecuteNonQueryAsync(ct);
        OfflineSyncState? state = null;
        await using (var cmd = new NpgsqlCommand("SELECT ledger_epoch,dir_epoch,format_version,profiles_publication_id,profiles_dir_epoch,profiles_built_at,last_build_publication_id,last_build_fingerprint,dead_ordinal_ratio FROM sync_offline_state WHERE id", conn, tx))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct))
                state = new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                    reader.IsDBNull(6) ? null : reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetFloat(8));
        var manifests = new Dictionary<string, OfflineManifest>(StringComparer.Ordinal);
        await using (var cmd = new NpgsqlCommand("SELECT domain,epoch,revision,publication_id,dir_epoch,shards_json FROM sync_offline_manifest", conn, tx))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var domain = reader.GetString(0);
                var shards = JsonSerializer.Deserialize<OfflineShard[]>(reader.GetString(5), JsonOptions) ?? [];
                manifests[domain] = new(reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt32(4), shards, []);
            }
        if (state is not null)
        {
            var ledger = new Dictionary<string, List<OfflineLedgerChange>>(StringComparer.Ordinal);
            await using (var cmd = new NpgsqlCommand("SELECT domain,revision,manifest_json FROM sync_offline_ledger WHERE epoch=@epoch ORDER BY domain,revision", conn, tx))
            {
                cmd.Parameters.AddWithValue("epoch", state.LedgerEpoch);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var domain = reader.GetString(0);
                    var change = JsonSerializer.Deserialize<LedgerJson>(reader.GetString(2), JsonOptions) ?? new([], []);
                    if (!ledger.TryGetValue(domain, out var list)) ledger[domain] = list = [];
                    list.Add(new(reader.GetInt64(1), change.Changed, change.Removed));
                }
            }
            foreach (var (domain, manifest) in manifests.ToArray())
                if (manifest.Epoch == state.LedgerEpoch && ledger.TryGetValue(domain, out var list))
                    manifests[domain] = manifest with { Ledger = list.ToArray() };
        }
        string? subjects = null;
        await using (var cmd = new NpgsqlCommand("SELECT epoch,revision FROM sync_offline_watermark WHERE key='offline-subjects'", conn, tx))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct) && reader.GetInt64(1) > 0) subjects = $"s{reader.GetInt32(0)}.{reader.GetInt64(1)}";
        await tx.CommitAsync(ct);
        return new(state, manifests, subjects, DateTimeOffset.UtcNow);
    }

    public async Task<(int Epoch, int DirEpoch, int FormatVersion, long Revision, int[] Watermarks, Dictionary<(int Kind, string Id), int> Ordinals)>
        ReadPlanAsync(CancellationToken ct)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        await using (var cmd = new NpgsqlCommand("SET TRANSACTION READ ONLY", conn, tx)) await cmd.ExecuteNonQueryAsync(ct);
        int epoch = 1, dir = 1, format = 1; long revision = 0;
        await using (var cmd = new NpgsqlCommand("SELECT ledger_epoch,dir_epoch,format_version FROM sync_offline_state WHERE id", conn, tx))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { epoch = reader.GetInt32(0); dir = reader.GetInt32(1); format = reader.GetInt32(2); }
        await using (var cmd = new NpgsqlCommand("SELECT revision FROM sync_offline_watermark WHERE key='offline-global'", conn, tx))
        { var value = await cmd.ExecuteScalarAsync(ct); if (value is long r) revision = r; }
        var ordinals = new Dictionary<(int, string), int>();
        var marks = new[] { -1, -1 };
        await using (var cmd = new NpgsqlCommand("SELECT kind,external_id,ordinal FROM sync_offline_ordinal", conn, tx))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var kind = reader.GetInt16(0);
                var ordinal = reader.GetInt32(2);
                ordinals[(kind, reader.GetString(1))] = ordinal;
                marks[kind] = Math.Max(marks[kind], ordinal);
            }
        await tx.CommitAsync(ct);
        return (epoch, dir, format, revision, marks, ordinals);
    }

    public async Task<bool> CommitAsync(int epoch, int dir, int format, int targetEpoch, int targetDir, bool compact,
        int[] watermarks, IEnumerable<(int Kind, string Id, int Ordinal)> newOrdinals, long publication, string fingerprint,
        bool profiles, DateTimeOffset? profilesBuiltAt, double deadRatio, IEnumerable<(string Domain, string Key, OfflineShard Shard, string ColsSha)> blobs,
        IOfflineShardBlobStore store, DateTimeOffset? startFreeze, Func<int,bool> stillValid, int generation,
        CancellationToken ct, Func<CancellationToken,Task>? beforePublicationCheck = null, int targetFormatVersion = 1)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await using (var cmd = new NpgsqlCommand("SET LOCAL lock_timeout='5s'; SET LOCAL statement_timeout='120s'; SELECT pg_advisory_xact_lock(7311506720944717313);", conn, tx))
            await cmd.ExecuteNonQueryAsync(ct);
        await using (var cmd = new NpgsqlCommand("SELECT ledger_epoch,dir_epoch,format_version FROM sync_offline_state WHERE id FOR UPDATE", conn, tx))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            if (!await reader.ReadAsync(ct) || reader.GetInt32(0) != epoch || reader.GetInt32(1) != dir || reader.GetInt32(2) != format)
                return false;
        var all = blobs.ToArray();
        foreach (var blob in all)
            if (!store.TryVerifyExists(blob.Shard.Sha256)) throw new IOException($"Offline shard disappeared: {blob.Shard.Sha256}");
        await store.MarkReferencedAsync(conn, tx, all.Select(x => x.Shard.Sha256), ct);
        if (compact)
        {
            await using var cmd = new NpgsqlCommand("DELETE FROM sync_offline_ordinal; DELETE FROM sync_offline_ledger;", conn, tx);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await using var cmd = new NpgsqlCommand("SELECT kind,COALESCE(MAX(ordinal),-1) FROM sync_offline_ordinal GROUP BY kind", conn, tx);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                if (watermarks[reader.GetInt16(0)] != reader.GetInt32(1)) return false;
        }
        var pending = newOrdinals.ToArray();
        const int ordinalBatchSize = 25_000;
        for (var offset = 0; offset < pending.Length; offset += ordinalBatchSize)
        {
            var count = Math.Min(ordinalBatchSize, pending.Length - offset);
            var kinds = new short[count];
            var ids = new string[count];
            var ords = new int[count];
            for (var i = 0; i < count; i++)
            {
                var row = pending[offset + i];
                kinds[i] = (short)row.Kind;
                ids[i] = row.Id;
                ords[i] = row.Ordinal;
            }
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO sync_offline_ordinal(kind,external_id,ordinal,epoch)
                SELECT k, id, o, @e FROM unnest(@k::smallint[], @id::text[], @o::integer[]) AS u(k, id, o)
                ON CONFLICT DO NOTHING
                """, conn, tx);
            cmd.Parameters.AddWithValue("k", kinds);
            cmd.Parameters.AddWithValue("id", ids);
            cmd.Parameters.AddWithValue("o", ords);
            cmd.Parameters.AddWithValue("e", targetDir);
            if (await cmd.ExecuteNonQueryAsync(ct) != count) return false;
        }
        var anyManifestUpdated = false;
        foreach (var group in all.GroupBy(x => x.Domain, StringComparer.Ordinal))
        {
            var current = group.Select(x => x.Shard).OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
            var previous = await ReadManifestAsync(conn, tx, group.Key, ct);
            var changed = current.Where(x => previous is null || !previous.Shards.Any(p => p.Key == x.Key && p.Sha256 == x.Sha256)).Select(x => x.Key).Order(StringComparer.Ordinal).ToArray();
            var removed = previous?.Shards.Select(x => x.Key).Except(current.Select(x => x.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() ?? [];
            var revision = previous?.Revision ?? 0;
            if (compact || previous is null || previous.Epoch != targetEpoch || (group.Key == "offline-profiles" ? profiles : previous.PublicationId != publication || changed.Length > 0 || removed.Length > 0))
            {
                anyManifestUpdated = true;
                if (compact || previous is null || previous.Epoch != targetEpoch) revision = 1; else revision++;
                var pub = group.Key == "offline-profiles" && !profiles ? previous?.PublicationId ?? publication : publication;
                await using (var cmd = new NpgsqlCommand("""INSERT INTO sync_offline_manifest(domain,epoch,revision,publication_id,dir_epoch,shards_json) VALUES(@d,@e,@r,@p,@dir,@s::jsonb) ON CONFLICT(domain) DO UPDATE SET epoch=excluded.epoch,revision=excluded.revision,publication_id=excluded.publication_id,dir_epoch=excluded.dir_epoch,shards_json=excluded.shards_json,updated_at=now() WHERE sync_offline_manifest.revision=@prev""", conn, tx))
                {
                    cmd.Parameters.AddWithValue("d", group.Key); cmd.Parameters.AddWithValue("e", targetEpoch); cmd.Parameters.AddWithValue("r", revision);
                    cmd.Parameters.AddWithValue("p", pub); cmd.Parameters.AddWithValue("dir", targetDir); cmd.Parameters.AddWithValue("s", JsonSerializer.Serialize(current, JsonOptions)); cmd.Parameters.AddWithValue("prev", previous?.Revision ?? 0);
                    if (await cmd.ExecuteNonQueryAsync(ct) != 1) return false;
                }
                await using (var cmd = new NpgsqlCommand("INSERT INTO sync_offline_ledger(domain,epoch,revision,publication_id,dir_epoch,manifest_json) VALUES(@d,@e,@r,@p,@dir,@s::jsonb)", conn, tx))
                {
                    cmd.Parameters.AddWithValue("d", group.Key); cmd.Parameters.AddWithValue("e", targetEpoch); cmd.Parameters.AddWithValue("r", revision);
                    cmd.Parameters.AddWithValue("p", pub); cmd.Parameters.AddWithValue("dir", targetDir);
                    cmd.Parameters.AddWithValue("s", JsonSerializer.Serialize(new LedgerJson(compact ? current.Select(x => x.Key).ToArray() : changed, removed), JsonOptions));
                    await cmd.ExecuteNonQueryAsync(ct);
                }
            }
            await using (var cmd = new NpgsqlCommand("DELETE FROM sync_offline_ledger WHERE domain=@d AND epoch=@e AND revision < @min", conn, tx))
            { cmd.Parameters.AddWithValue("d", group.Key); cmd.Parameters.AddWithValue("e", targetEpoch); cmd.Parameters.AddWithValue("min", revision - 95); await cmd.ExecuteNonQueryAsync(ct); }
        }
        foreach (var blob in all)
        {
            await using var cmd = new NpgsqlCommand("""INSERT INTO sync_offline_blob(sha256,domain,shard_key,dir_epoch,cols_sha256,wire_bytes,raw_bytes,rows) VALUES(@sha,@d,@k,@dir,@cols,@w,@raw,@rows) ON CONFLICT(sha256) DO UPDATE SET unreferenced_since=NULL""", conn, tx);
            cmd.Parameters.AddWithValue("sha", blob.Shard.Sha256); cmd.Parameters.AddWithValue("d", blob.Domain); cmd.Parameters.AddWithValue("k", blob.Key);
            cmd.Parameters.AddWithValue("dir", targetDir); cmd.Parameters.AddWithValue("cols", blob.ColsSha); cmd.Parameters.AddWithValue("w", blob.Shard.WireBytes);
            cmd.Parameters.AddWithValue("raw", blob.Shard.RawBytes); cmd.Parameters.AddWithValue("rows", blob.Shard.Rows);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var cmd = new NpgsqlCommand("UPDATE sync_offline_blob SET unreferenced_since=COALESCE(unreferenced_since,now()) WHERE domain LIKE 'offline-%' AND domain <> 'offline-subjects' AND NOT (sha256=ANY(@live))", conn, tx))
        { cmd.Parameters.AddWithValue("live", all.Select(x => x.Shard.Sha256).Distinct().ToArray()); await cmd.ExecuteNonQueryAsync(ct); }
        await using (var cmd = new NpgsqlCommand(anyManifestUpdated
            ? """UPDATE sync_offline_state SET ledger_epoch=@e,dir_epoch=@dir,format_version=@f,last_build_publication_id=@p,last_build_fingerprint=@finger,dead_ordinal_ratio=@dead,profiles_publication_id=CASE WHEN @profiles THEN @p ELSE profiles_publication_id END,profiles_dir_epoch=CASE WHEN @profiles THEN @dir ELSE profiles_dir_epoch END,profiles_built_at=CASE WHEN @profiles THEN @built ELSE profiles_built_at END,updated_at=now() WHERE id; INSERT INTO sync_offline_watermark(key,epoch,revision,updated_at) VALUES('offline-global',@e,1,now()) ON CONFLICT(key) DO UPDATE SET epoch=excluded.epoch,revision=sync_offline_watermark.revision+1,updated_at=now()"""
            : """UPDATE sync_offline_state SET ledger_epoch=@e,dir_epoch=@dir,format_version=@f,last_build_publication_id=@p,last_build_fingerprint=@finger,dead_ordinal_ratio=@dead,profiles_publication_id=CASE WHEN @profiles THEN @p ELSE profiles_publication_id END,profiles_dir_epoch=CASE WHEN @profiles THEN @dir ELSE profiles_dir_epoch END,profiles_built_at=CASE WHEN @profiles THEN @built ELSE profiles_built_at END,updated_at=now() WHERE id""", conn, tx))
        {
            cmd.Parameters.AddWithValue("e", targetEpoch); cmd.Parameters.AddWithValue("dir", targetDir); cmd.Parameters.AddWithValue("f", targetFormatVersion);
            cmd.Parameters.AddWithValue("p", publication); cmd.Parameters.AddWithValue("finger", fingerprint); cmd.Parameters.AddWithValue("profiles", profiles);
            cmd.Parameters.AddWithValue("built", (object?)profilesBuiltAt ?? DBNull.Value); cmd.Parameters.AddWithValue("dead", (float)deadRatio);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        if (beforePublicationCheck is not null) await beforePublicationCheck(ct);
        if (!stillValid(generation) || !await IsPublicationCurrentAsync(conn, tx, publication, startFreeze, ct))
            return false;
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>Locks and rechecks the publication/freeze row in the commit transaction.</summary>
    internal static async Task<bool> IsPublicationCurrentAsync(NpgsqlConnection conn,NpgsqlTransaction tx,long publication,DateTimeOffset? startFreeze,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand(PublicationGuardSql,conn,tx);
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) && !reader.IsDBNull(0) && reader.GetInt64(0)==publication &&
            !reader.GetBoolean(1) && !reader.IsDBNull(2) && reader.GetFieldValue<DateTimeOffset>(2)==startFreeze;
    }

    private static async Task<OfflineManifest?> ReadManifestAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string domain, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT epoch,revision,publication_id,dir_epoch,shards_json FROM sync_offline_manifest WHERE domain=@d", conn, tx);
        cmd.Parameters.AddWithValue("d", domain);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3),
            JsonSerializer.Deserialize<OfflineShard[]>(reader.GetString(4), JsonOptions) ?? [], []) : null;
    }

    public async Task<IReadOnlySet<string>> GetReferencedAsync(CancellationToken ct)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT DISTINCT shard->>'sha256' FROM sync_offline_manifest CROSS JOIN LATERAL jsonb_array_elements(shards_json) shard", conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(ct)) if (!reader.IsDBNull(0)) set.Add(reader.GetString(0));
        return set;
    }

    public async Task<string?> GetSubjectPositionAsync(CancellationToken ct)
    {
        await using var conn=await source.OpenConnectionAsync(ct);
        await using var cmd=new NpgsqlCommand("SELECT epoch,revision FROM sync_offline_watermark WHERE key='offline-subjects'",conn);
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)&&reader.GetInt64(1)>0?$"s{reader.GetInt32(0)}.{reader.GetInt64(1)}":null;
    }

    public async Task<(int Epoch,long Revision,string? Subjects)> ReadWatermarkAsync(CancellationToken ct)
    {
        await using var conn=await source.OpenConnectionAsync(ct);
        await using var cmd=new NpgsqlCommand("SELECT key,epoch,revision FROM sync_offline_watermark WHERE key IN ('offline-global','offline-subjects')",conn);
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        var epoch=0; long revision=0; string? subjects=null;
        while(await reader.ReadAsync(ct))
        {
            if(reader.GetString(0)=="offline-global") {epoch=reader.GetInt32(1);revision=reader.GetInt64(2);}
            else if(reader.GetInt64(2)>0) subjects=$"s{reader.GetInt32(1)}.{reader.GetInt64(2)}";
        }
        return (epoch,revision,subjects);
    }

    public async Task<Dictionary<(string Domain,string Key),(OfflineShard Shard,string Cols)>> GetActiveBlobsAsync(CancellationToken ct)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""SELECT m.domain,s->>'key',s->>'sha256',(s->>'wireBytes')::int,(s->>'rawBytes')::int,(s->>'rows')::int,b.cols_sha256 FROM sync_offline_manifest m CROSS JOIN LATERAL jsonb_array_elements(m.shards_json) s LEFT JOIN sync_offline_blob b ON b.sha256=s->>'sha256'""",conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result=new Dictionary<(string,string),(OfflineShard,string)>();
        while(await reader.ReadAsync(ct))
            result[(reader.GetString(0),reader.GetString(1))]=(new(reader.GetString(1),reader.GetString(2),reader.GetInt32(3),reader.GetInt32(4),reader.GetInt32(5)),reader.IsDBNull(6)?"":reader.GetString(6));
        return result;
    }

    public async Task SweepAsync(IReadOnlySet<string> live, IEnumerable<OfflineBlobFile> files, TimeSpan grace, CancellationToken ct)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var cmd = new NpgsqlCommand("UPDATE sync_offline_blob SET unreferenced_since=NULL WHERE sha256=ANY(@live) AND unreferenced_since IS NOT NULL", conn, tx))
        { cmd.Parameters.AddWithValue("live", live.ToArray()); await cmd.ExecuteNonQueryAsync(ct); }
        await using (var cmd = new NpgsqlCommand("""
            UPDATE sync_offline_blob SET unreferenced_since=COALESCE(unreferenced_since,now())
            WHERE domain='offline-subjects' AND NOT (sha256=ANY(@live))
            """, conn, tx))
        { cmd.Parameters.AddWithValue("live", live.ToArray()); await cmd.ExecuteNonQueryAsync(ct); }
        foreach (var file in files.Where(x => !live.Contains(x.Sha256) && x.Length is > 0 and <= 4_194_304))
        {
            await using var cmd = new NpgsqlCommand("""INSERT INTO sync_offline_blob(sha256,domain,shard_key,dir_epoch,cols_sha256,wire_bytes,raw_bytes,rows,unreferenced_since) VALUES(@sha,'untracked','',1,@sha,@w,@raw,0,now()) ON CONFLICT(sha256) DO UPDATE SET unreferenced_since=COALESCE(sync_offline_blob.unreferenced_since,now())""", conn, tx);
            cmd.Parameters.AddWithValue("sha", file.Sha256); cmd.Parameters.AddWithValue("w", (int)file.Length); cmd.Parameters.AddWithValue("raw", Math.Clamp((int)file.Length, 1, 16_777_216));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<HashSet<string>> ExpiredAsync(IReadOnlySet<string> live, TimeSpan grace, CancellationToken ct)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT sha256 FROM sync_offline_blob WHERE unreferenced_since < now()-@grace AND NOT (sha256=ANY(@live))", conn);
        cmd.Parameters.AddWithValue("grace", grace); cmd.Parameters.AddWithValue("live", live.ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var expired = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(ct)) expired.Add(reader.GetString(0));
        return expired;
    }

    public async Task DeleteBlobRowAsync(string sha, CancellationToken ct)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("DELETE FROM sync_offline_blob WHERE sha256=@sha", conn);
        cmd.Parameters.AddWithValue("sha", sha); await cmd.ExecuteNonQueryAsync(ct);
    }

    private sealed record LedgerJson(string[] Changed, string[] Removed);
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
