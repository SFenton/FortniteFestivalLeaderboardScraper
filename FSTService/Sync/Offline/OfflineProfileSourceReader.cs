using FSTService.Persistence;
using Npgsql;

namespace FSTService.Sync.Offline;

/// <summary>Reads compact leaderboard-only profile stats from published tables.</summary>
public sealed class OfflineProfileSourceReader(NpgsqlDataSource source)
{
    internal static bool IsDirectorySubject(int kind,string id,IReadOnlySet<string> accounts,IReadOnlySet<string> bands) =>
        kind==0 ? accounts.Contains(id) : kind==1 && bands.Contains(id);

    public async Task<Dictionary<string,(string Type,string Team,string[] Members)>> ReadBandsAsync(IEnumerable<string> ids,CancellationToken ct)
    {
        var result=new Dictionary<string,(string,string,string[])>(StringComparer.Ordinal);
        var wanted=ids.ToHashSet(StringComparer.Ordinal);
        if(wanted.Count==0) return result;
        await using var conn=await source.OpenConnectionAsync(ct);
        foreach(var type in FSTService.Scraping.BandInstrumentMapping.AllBandTypes)
        {
            var table=BandRankingStorageNames.QuoteIdentifier(BandRankingStorageNames.GetPublishedRankingTable(type));
            await using var cmd=new NpgsqlCommand($"SELECT team_key,team_members FROM {table} WHERE band_type=@type AND ranking_scope='overall' AND combo_id=''",conn);
            cmd.Parameters.AddWithValue("type",type);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            while(await reader.ReadAsync(ct))
            {
                var team=reader.GetString(0); var id=BandIdentity.CreateBandId(type,team);
                if(wanted.Contains(id)) result[id]=(type,team,reader.GetFieldValue<string[]>(1));
            }
        }
        return result;
    }

    public async Task<List<(int Kind, string Id, string Code, int Metric, int Rank, long? Score, int? Pct, int? Fc, int? Played, string? Payload)>>
        ReadAsync(IReadOnlySet<string> accounts, IReadOnlySet<string> bands, CancellationToken ct)
    {
        var output = new List<(int, string, string, int, int, long?, int?, int?, int?, string?)>();
        if (accounts.Count == 0 && bands.Count == 0) return output;
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        await using (var cmd = new NpgsqlCommand("SET TRANSACTION READ ONLY", conn, tx)) await cmd.ExecuteNonQueryAsync(ct);
        foreach (var instrument in accounts.Count == 0 ? [] : ComboIds.CanonicalOrder)
        {
            ct.ThrowIfCancellationRequested();
            await using var cmd = new NpgsqlCommand("""SELECT account_id, adjusted_skill_rank, total_score::bigint, full_combo_count, songs_played FROM account_rankings WHERE instrument=@instrument AND account_id=ANY(@accounts)""", conn, tx);
            cmd.Parameters.AddWithValue("instrument", instrument);
            cmd.Parameters.AddWithValue("accounts", accounts.ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) if(IsDirectorySubject(0,reader.GetString(0),accounts,bands)) output.Add((0, reader.GetString(0), instrument, 0, reader.IsDBNull(1)?0:reader.GetInt32(1),
                reader.IsDBNull(2)?null:reader.GetInt64(2), null, reader.IsDBNull(3)?null:reader.GetInt32(3), reader.IsDBNull(4)?null:reader.GetInt32(4), null));
        }
        if(accounts.Count>0)
        await using (var cmd = new NpgsqlCommand("SELECT account_id,composite_rank,total_songs_played FROM composite_rankings WHERE account_id=ANY(@accounts)", conn, tx))
        {
            cmd.Parameters.AddWithValue("accounts", accounts.ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) if(IsDirectorySubject(0,reader.GetString(0),accounts,bands)) output.Add((0, reader.GetString(0), "composite", 0, reader.GetInt32(1), null, null, null, reader.GetInt32(2), null));
        }
        foreach (var type in bands.Count == 0 ? [] : FSTService.Scraping.BandInstrumentMapping.AllBandTypes)
        {
            var table = BandRankingStorageNames.QuoteIdentifier(BandRankingStorageNames.GetPublishedRankingTable(type));
            await using var cmd = new NpgsqlCommand($"SELECT team_key,adjusted_skill_rank,total_score,full_combo_count,songs_played FROM {table} WHERE ranking_scope='overall' AND combo_id='' AND band_type=@type", conn, tx);
            cmd.Parameters.AddWithValue("type", type);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = BandIdentity.CreateBandId(type, reader.GetString(0));
                if(!IsDirectorySubject(1,id,accounts,bands)) continue;
                output.Add((1, id, type, 0, reader.GetInt32(1), reader.GetInt64(2), null, reader.GetInt32(3), reader.GetInt32(4), null));
            }
        }
        await tx.CommitAsync(ct);
        return output;
    }
}
