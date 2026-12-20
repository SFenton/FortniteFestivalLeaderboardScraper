using System.Text.Json;
using System.IO.Compression;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Offline.Format;

namespace FSTService.Sync.Offline;

/// <summary>Builds all global offline shards from isolated read-only publication sources.</summary>
public sealed class OfflineGlobalSyncBuilder(OfflineSyncSourceFactory sources, OfflineSyncRepository repository, IOfflineShardBlobStore store)
{
    public const int FormatVersion = 3;
    public static readonly string[] Metrics=["adjusted","weighted","totalscore","fcrate","maxscore"];
    public static readonly string[] BandMetrics=["adjusted","weighted","totalscore","fcrate"];

    internal static string?[] BandRankingScopeCodes(IEnumerable<string> comboIds, int maxCombos = OfflineSyncLimits.MaxBandCombosPerType) =>
        maxCombos > 0 ? [null, ..comboIds.Take(maxCombos)] : [null];

    internal static IReadOnlyDictionary<string,string[]> RankingMetricScopes() =>
        Enumerable.Range(0,9).ToDictionary(i=>$"solo:inst:{i}",_=>Metrics,StringComparer.Ordinal)
            .Concat(new Dictionary<string,string[]> { ["solo:composite"]=Metrics,["solo:family"]=Metrics })
            .Concat(Enumerable.Range(0,3).ToDictionary(i=>$"band:{i}",_=>BandMetrics,StringComparer.Ordinal))
            .Concat(Enumerable.Range(0,2).ToDictionary(i=>$"band:combos:{i}",_=>Metrics,StringComparer.Ordinal))
            .ToDictionary(x=>x.Key,x=>x.Value,StringComparer.Ordinal);

    public async Task<bool> BuildAsync(long publication, long? scrapeId, bool profilesDue, DateTimeOffset? startFreeze, int generation,
        Func<int, bool> stillValid, CancellationToken ct)
    {
        var plan = await repository.ReadPlanAsync(ct);
        var prior=await repository.ReadSnapshotAsync(ct);
        var active=await repository.GetActiveBlobsAsync(ct);
        var missingProfileBlob=active.Any(x=>x.Key.Domain=="offline-profiles"&&!store.TryVerifyExists(x.Value.Shard.Sha256));
        profilesDue |= plan.FormatVersion != FormatVersion || missingProfileBlob;
        var meta = sources.Meta; var global = sources.Global;
        var accounts = new HashSet<string>(StringComparer.Ordinal); var bandInfo = new Dictionary<string, (string Type,string Team,string[] Members)>(StringComparer.Ordinal);
        var boards = new Dictionary<(int,string),List<OfflineShardEncoders.Board>>();
        var bandBoards = new Dictionary<(int,string),List<OfflineShardEncoders.BandBoard>>();
        var scopes = RankingMetricScopes().ToDictionary(x=>x.Key,_=>new List<OfflineShardEncoders.Scope>(),StringComparer.Ordinal);
        var max = new Dictionary<string,SongMaxScores>(StringComparer.Ordinal);
        using (sources.Paths.BeginPublicationRead(publication)) max = sources.Paths.GetAllMaxScores();
        var songs = new HashSet<string>(max.Keys, StringComparer.Ordinal);
        var populations = global.GetCurrentStateLeaderboardPopulation();
        var soloInstrumentResults = new System.Collections.Concurrent.ConcurrentBag<(int Index, List<string> SongIds, List<(string Key, OfflineShardEncoders.Board Board)> Boards, HashSet<string> Accounts)>();
        await Parallel.ForEachAsync(ComboIds.CanonicalOrder, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, (instrument, token) =>
        {
            var db = global.GetOrCreateInstrumentDb(instrument);
            var ids = populations.Keys
                .Where(k => string.Equals(k.Instrument, instrument, StringComparison.OrdinalIgnoreCase))
                .Select(k => k.SongId)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            if (ids.Count == 0)
                ids = db.GetCurrentStateAllSongCounts().Keys.Order(StringComparer.Ordinal).ToList();
            var index = OfflineInstrumentEnum.FromCanonical(instrument);
            var localBoards = new List<(string Key, OfflineShardEncoders.Board Board)>(ids.Count);
            var localAccounts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var song in ids)
            {
                token.ThrowIfCancellationRequested();
                var data = db.GetCurrentStateLeaderboardWithCount(song, OfflineSyncLimits.SongBoardOverflowCap);
                var raw = max.TryGetValue(song, out var value) ? value.GetByInstrument(instrument) : null;
                var selected = data.Entries.Take(OfflineShardEncoders.OverflowRows(data.Entries, raw)).ToArray();
                foreach (var row in selected) localAccounts.Add(row.AccountId);
                var pop = populations.GetValueOrDefault((song, instrument));
                var leeway = raw.HasValue ? LeaderboardRankOffsetCalculator.Compute(song, instrument, raw.Value, db) : null;
                localBoards.Add(($"inst:{index}:b{Fnv1a32.Bucket(song)}", new(song, pop > 0 ? (int)pop : 0, data.TotalCount, raw, leeway, selected)));
            }
            soloInstrumentResults.Add((index, ids, localBoards, localAccounts));
            return ValueTask.CompletedTask;
        });
        foreach (var result in soloInstrumentResults.OrderBy(x => x.Index))
        {
            foreach (var id in result.SongIds) songs.Add(id);
            foreach (var account in result.Accounts) accounts.Add(account);
            foreach (var (bucketKey, board) in result.Boards)
            {
                var key = (result.Index, bucketKey);
                if (!boards.TryGetValue(key, out var list)) boards[key] = list = [];
                list.Add(board);
            }
        }
        var bandSongs = meta.GetBandLeaderboardSongIds().Order(StringComparer.Ordinal).ToArray();
        var bandWork = BandInstrumentMapping.AllBandTypes
            .SelectMany(type => bandSongs.Select(song => (Type: type, TypeIndex: OfflineBandType.FromWire(type), Song: song)))
            .ToArray();
        var bandResults = new System.Collections.Concurrent.ConcurrentBag<(int TypeIndex, string Type, string Song, (List<SongBandLeaderboardEntryDto> Entries, int TotalEntries) Data)>();
        await Parallel.ForEachAsync(bandWork, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, (work, token) =>
        {
            token.ThrowIfCancellationRequested();
            var data = meta.GetSongBandLeaderboard(work.Song, work.Type, OfflineSyncLimits.SongBandBoardTopN, requireCurrentProjection: true);
            bandResults.Add((work.TypeIndex, work.Type, work.Song, data));
            return ValueTask.CompletedTask;
        });
        foreach (var result in bandResults.OrderBy(x => x.TypeIndex).ThenBy(x => x.Song, StringComparer.Ordinal))
        {
            var key = (result.TypeIndex, $"band:{result.TypeIndex}:b{Fnv1a32.Bucket(result.Song)}");
            if (!bandBoards.TryGetValue(key, out var list)) bandBoards[key] = list = [];
            list.Add(new(result.Song, result.Data.TotalEntries, result.Data.TotalEntries, result.Data.Entries));
            foreach (var row in result.Data.Entries) AddBand(row.BandId, result.Type, row.TeamKey, row.Members.Select(x => x.AccountId).ToArray());
        }
        foreach (var instrument in ComboIds.CanonicalOrder)
        {
            ct.ThrowIfCancellationRequested();
            var index=OfflineInstrumentEnum.FromCanonical(instrument);
            foreach(var metric in Metrics.Select((x,i)=>(x,i)))
            {
                var data=global.GetOrCreateInstrumentDb(instrument).GetAccountRankings(metric.x,1,OfflineSyncLimits.GlobalRankingsTopN,cacheRankedCount:false);
                foreach(var row in data.Entries) accounts.Add(row.AccountId);
                scopes[$"solo:inst:{index}"].Add(new(0,instrument,metric.i,data.TotalCount,data.Entries.Select(x=>new OfflineShardEncoders.Stat(0,AccountRank(x,metric.i),x.TotalScore,null,x.FullComboCount,x.SongsPlayed,OfflineCompactRankingPayloads.Account(x),x.AccountId)).ToArray()));
            }
        }
        foreach(var metric in Metrics.Select((x,i)=>(x,i)))
        {
            ct.ThrowIfCancellationRequested();
            var composite=meta.GetCompositeRankings(metric.x,1,OfflineSyncLimits.GlobalRankingsTopN);
            foreach(var row in composite.Entries) accounts.Add(row.AccountId);
            scopes["solo:composite"].Add(new(0,"composite",metric.i,composite.TotalCount,composite.Entries.Select(x=>new OfflineShardEncoders.Stat(0,CompositeRank(x,metric.i),null,null,null,x.TotalSongsPlayed,OfflineCompactRankingPayloads.Composite(x),x.AccountId)).ToArray()));
        }
        foreach(var family in SoloFamilyRankingScopes.All)
        {
            ct.ThrowIfCancellationRequested();
            foreach(var metric in Metrics.Select((x,i)=>(x,i)))
            {
                var data=meta.GetSoloFamilyRankings(family.ScopeId,metric.x,1,OfflineSyncLimits.GlobalRankingsTopN);
                foreach(var row in data.Entries) accounts.Add(row.AccountId);
                if(!scopes.TryGetValue("solo:family",out var list)) scopes["solo:family"]=list=[];
                list.Add(new(0,family.ScopeId,metric.i,data.TotalCount,data.Entries.Select(x=>new OfflineShardEncoders.Stat(0,FamilyRank(x,metric.i),x.TotalScore,null,x.FullComboCount,x.SongsPlayed,OfflineCompactRankingPayloads.Family(x),x.AccountId)).ToArray()));
            }
        }
        foreach(var type in BandInstrumentMapping.AllBandTypes)
        {
            ct.ThrowIfCancellationRequested();
            var index=OfflineBandType.FromWire(type);
            var codes=OfflineSyncLimits.MaxBandCombosPerType > 0
                ? BandRankingScopeCodes(meta.GetBandRankingCombos(type,usePublishedSnapshot:true).Select(x=>x.ComboId))
                : [null];
            foreach(var combo in codes)
            {
                ct.ThrowIfCancellationRequested();
                foreach(var metric in BandMetrics.Select((x,i)=>(x,i)))
                {
                    ct.ThrowIfCancellationRequested();
                    var data=meta.GetBandTeamRankings(type,combo,metric.x,1,OfflineSyncLimits.GlobalRankingsTopN,usePublishedSnapshot:true);
                    foreach(var row in data.Entries) AddBand(row.BandId,type,row.TeamKey,row.TeamMembers);
                    if(!scopes.TryGetValue($"band:{index}",out var list)) scopes[$"band:{index}"]=list=[];
                    list.Add(new(1,combo??type,metric.i,data.TotalTeams,data.Entries.Select(x=>new OfflineShardEncoders.Stat(0,BandRank(x,metric.i),x.TotalScore,null,x.FullComboCount,x.SongsPlayed,OfflineCompactRankingPayloads.Band(x),OfflineBandId.Canonical(x.BandId))).ToArray()));
                }
            }
        }
        foreach(var group in ComboIds.InstrumentGroups.Select((v,i)=>(v,i)))
        {
            var comboId=ComboIds.FromMask(group.v);
            var totalChartedSongs=ComboIds.ToInstruments(comboId).Sum(i=>global.GetOrCreateInstrumentDb(i).GetTotalChartedSongs());
            foreach(var metric in Metrics.Select((x,i)=>(x,i)))
            {
                var data=meta.GetComboLeaderboard(comboId,metric.x,1,OfflineSyncLimits.GlobalRankingsTopN);
                foreach(var row in data.Entries) accounts.Add(row.AccountId);
                scopes[$"band:combos:{group.i}"].Add(new(0,comboId,metric.i,data.TotalAccounts,data.Entries.Select(x=>new OfflineShardEncoders.Stat(0,x.Rank,x.TotalScore,null,x.FullComboCount,x.SongsPlayed,OfflineCompactRankingPayloads.Combo(x,totalChartedSongs),x.AccountId)).ToArray()));
            }
        }
        // Live directory subjects are strictly accounts/bands appearing on synced Top-N leaderboards and rankings (plus band members), per WS-1 §2.1.
        var liveAccounts=accounts.ToHashSet(StringComparer.Ordinal); var liveBands=bandInfo.Keys.ToHashSet(StringComparer.Ordinal);
        var priorBands=ReadPriorBands(active,plan.Ordinals);
        var dormantBands=plan.Ordinals.Where(x=>x.Key.Kind==1 && !bandInfo.ContainsKey(x.Key.Id)).Select(x=>x.Key.Id).ToHashSet(StringComparer.Ordinal);
        var dormantBandInfo=new Dictionary<string,(string Type,string Team,string[] Members)>(StringComparer.Ordinal);
        foreach(var pair in priorBands)
            if(dormantBands.Remove(pair.Key)) dormantBandInfo[pair.Key]=pair.Value;
        if(dormantBands.Count>0)
            foreach(var pair in await sources.Profiles.ReadBandsAsync(dormantBands,ct))
                if(dormantBands.Remove(pair.Key)) dormantBandInfo[pair.Key]=pair.Value;
        var hasUnhydratedDormantBand=dormantBands.Count>0;
        if(hasUnhydratedDormantBand) profilesDue=true;
        var profilesBuiltAt=profilesDue
            ? TruncateToMicrosecond(DateTimeOffset.UtcNow)
            : (prior.State?.ProfilesBuiltAt is { } prevBuilt ? TruncateToMicrosecond(prevBuilt) : (DateTimeOffset?)null);
        var profileRows=profilesDue ? await sources.Profiles.ReadAsync(liveAccounts,liveBands,ct) : [];
        var (compact,deadRatio,targetEpoch,targetDir,ordinals,additions)=PlanDirectoryOrdinals(
            plan.FormatVersion,plan.Epoch,plan.DirEpoch,plan.Watermarks,plan.Ordinals,liveAccounts,liveBands,profilesDue,
            forceCompact:hasUnhydratedDormantBand);
        if(!compact)
        {
            foreach(var pair in dormantBandInfo)
            { bandInfo[pair.Key]=pair.Value; foreach(var member in pair.Value.Members) accounts.Add(member); }
            var nextAccount=Math.Max(plan.Watermarks[0],ordinals.Where(x=>x.Key.Kind==0).Select(x=>x.Value).DefaultIfEmpty(-1).Max())+1;
            foreach(var member in accounts.Where(id=>!ordinals.ContainsKey((0,id))).Order(StringComparer.Ordinal))
            { ordinals[(0,member)]=nextAccount; additions.Add((0,member,nextAccount++)); }
        }
        int Account(string id) { accounts.Add(id); return ordinals[(0,id)]; }
        int Band(string id) => ordinals[(1,id)];
        var names=meta.GetDisplayNames(accounts.Concat(ordinals.Where(x=>x.Key.Kind==0).Select(x=>x.Key.Id)));
        var shards=new List<(string Domain,string Key,byte[] Raw,string Cols)>();
        void Add(string domain,string key,Action<Utf8JsonWriter> columns)
        {
            var encoded=OfflineShardWriter.Write(domain,key,publication,targetDir,columns);
            shards.Add((domain,key,encoded.Raw,encoded.ColsSha256));
        }
        var catalog=scrapeId.HasValue?meta.GetPublicationSongCatalogForScrape(scrapeId.Value):null;
        var metadata=new Dictionary<string,string>(StringComparer.Ordinal) {
            ["currentSeason"]=meta.GetCurrentSeason().ToString(),["dirEpoch"]=targetDir.ToString(),["leewayMaxTenths"]="50",["leewayMinTenths"]="-50",
            ["maxScores"]=JsonSerializer.Serialize(max.ToDictionary(x=>x.Key,x=>ComboIds.CanonicalOrder.Select(i=>x.Value.GetByInstrument(i)).ToArray(),StringComparer.Ordinal),OfflineShardEncoders.Json),
            ["songTopN"]=OfflineSyncLimits.SongBoardTopN.ToString(),["songOverflowCap"]=OfflineSyncLimits.SongBoardOverflowCap.ToString(),["profilesPubId"]=(profilesDue?publication:prior.State?.ProfilesPublicationId??0).ToString(),
            ["profilesBuiltAt"]=profilesBuiltAt?.ToString("O")??"",
            ["publicationId"]=publication.ToString(),["rankMetrics"]=JsonSerializer.Serialize(Metrics,OfflineShardEncoders.Json),
            ["seasons"]=JsonSerializer.Serialize(meta.GetSeasonWindows(),OfflineShardEncoders.Json),["showEntryTotals"]=meta.ShouldShowLeaderboardEntryTotals().ToString().ToLowerInvariant(),
            ["soloComboGroups"]=JsonSerializer.Serialize(ComboIds.InstrumentGroups,OfflineShardEncoders.Json),["songsCatalogSha256"]=catalog?.ContentHash??"",["topN"]=OfflineSyncLimits.GlobalRankingsTopN.ToString(),
            ["bandCombos"]=JsonSerializer.Serialize(BandInstrumentMapping.AllBandTypes.ToDictionary(x=>x,x=>meta.GetBandRankingCombos(x,usePublishedSnapshot:true),StringComparer.Ordinal),OfflineShardEncoders.Json),
            ["familyScopes"]=JsonSerializer.Serialize(SoloFamilyRankingScopes.All,OfflineShardEncoders.Json)};
        Add("offline-meta","meta",w=>OfflineShardEncoders.Meta(w,metadata));
        shards.AddRange(EncodeDirectoryShards(publication,targetDir,ordinals,names,bandInfo));
        foreach(var i in Enumerable.Range(0,9)) foreach(var b in Enumerable.Range(0,8))
        { var key=$"inst:{i}:b{b}"; var list=boards.GetValueOrDefault((i,key),[]); Add("offline-boards",key,w=>OfflineShardEncoders.Boards(w,list.OrderBy(x=>x.Song,StringComparer.Ordinal).ToArray(),meta.ShouldShowLeaderboardEntryTotals(),Account)); }
        boards.Clear();
        foreach(var i in Enumerable.Range(0,3)) foreach(var b in Enumerable.Range(0,8))
        { var key=$"band:{i}:b{b}"; var list=bandBoards.GetValueOrDefault((i,key),[]); Add("offline-bandboards",key,w=>OfflineShardEncoders.BandBoards(w,list.OrderBy(x=>x.Song,StringComparer.Ordinal).ToArray(),meta.ShouldShowLeaderboardEntryTotals(),Band,Account)); }
        bandBoards.Clear();
        foreach(var pair in scopes)
        {
            var resolved=pair.Value.Select(x=>x with { Rows=x.Rows.Select(r=>r with { Subject=x.Kind==0?Account(r.SubjectId??""):Band(r.SubjectId??"") }).ToArray() }).ToArray();
            shards.AddRange(EncodeScopeShards("offline-rankings",pair.Key,publication,targetDir,resolved));
        }
        scopes.Clear();
        if(profilesDue)
        {
            var grouped=profileRows.GroupBy(x=>(x.Kind,x.Kind==0?ordinals[(0,x.Id)]%16:ordinals[(1,x.Id)]%4)).ToDictionary(x=>x.Key,x=>x.ToArray());
            profileRows.Clear();
            foreach(var kind in new[]{0,1}) foreach(var index in Enumerable.Range(0,kind==0?16:4))
            {
                var key=kind==0?$"prof:a:{index}":$"prof:b:{index}";
                var group=grouped.GetValueOrDefault((kind,index),[]);
                var profileScopes=group.GroupBy(x=>(x.Code,x.Metric)).Select(g=>new OfflineShardEncoders.Scope(kind,g.Key.Code,g.Key.Metric,g.Count(),g.Select(x=>new OfflineShardEncoders.Stat(ordinals[(x.Kind,x.Id)],x.Rank,x.Score,x.Pct,x.Fc,x.Played,x.Payload)).ToArray())).ToArray();
                shards.AddRange(EncodeScopeShards("offline-profiles",key,publication,targetDir,profileScopes));
            }
        }
        var fingerprintInputs=shards.Select(x=>(x.Domain,x.Key,x.Cols))
            .Concat(profilesDue?[]:active.Where(x=>x.Key.Domain=="offline-profiles").Select(x=>(x.Key.Domain,x.Key.Key,x.Value.Cols)))
            .OrderBy(x=>x.Domain,StringComparer.Ordinal).ThenBy(x=>x.Key,StringComparer.Ordinal)
            .Select(x=>new{x.Domain,x.Key,x.Cols});
        var fingerprint=OfflineShardWriter.Hash(JsonSerializer.SerializeToUtf8Bytes(fingerprintInputs));
        if(IsNoOpMaintenance(prior.State,prior.Manifests.Count,publication,fingerprint,profilesDue,compact,AllActiveBlobsExist(active,store)))
            return stillValid(generation);
        await using var lease=await store.AcquireSharedWriteLeaseAsync(ct);
        var blobs=new List<(string Domain,string Key,OfflineShard Shard,string ColsSha)>();
        foreach(var shard in shards)
        {
            ct.ThrowIfCancellationRequested();
            using var doc=JsonDocument.Parse(shard.Raw);
            var cols=doc.RootElement.GetProperty("cols");
            var rows=cols.TryGetProperty("row",out var row)?row.EnumerateObject().First().Value.GetArrayLength():cols.TryGetProperty("stat",out var stat)?stat.EnumerateObject().First().Value.GetArrayLength():cols.EnumerateObject().First().Value.GetArrayLength();
            if(!compact && active.TryGetValue((shard.Domain,shard.Key),out var old) && old.Cols==shard.Cols && store.TryVerifyExists(old.Shard.Sha256))
            { blobs.Add((shard.Domain,shard.Key,old.Shard,shard.Cols)); continue; }
            var refs=await store.WriteRawFstcAsync(shard.Raw,ct);
            blobs.Add((shard.Domain,shard.Key,new(shard.Key,refs.Sha256,refs.WireBytes,refs.RawBytes,rows),shard.Cols));
        }
        if(!profilesDue)
            foreach(var pair in active.Where(x=>x.Key.Domain=="offline-profiles"))
                blobs.Add((pair.Key.Domain,pair.Key.Key,pair.Value.Shard,pair.Value.Cols));
        if(!stillValid(generation)) return false;
        return await repository.CommitAsync(plan.Epoch,plan.DirEpoch,plan.FormatVersion,targetEpoch,targetDir,compact,plan.Watermarks,additions,publication,fingerprint,profilesDue,profilesBuiltAt,deadRatio,blobs,store,startFreeze,stillValid,generation,ct,targetFormatVersion:FormatVersion);

        void AddBand(string id,string type,string team,string[] members)
        {
            id=OfflineBandId.Canonical(id); bandInfo[id]=(type,team,members); foreach(var m in members) accounts.Add(m);
        }
    }

    internal static (string Domain,string Key,byte[] Raw,string Cols)[] EncodeScopeShards(
        string domain,string baseKey,long publication,int dirEpoch,IReadOnlyList<OfflineShardEncoders.Scope> scopes,int maxRawBytes=8_388_608)
    {
        var ordered=scopes.OrderBy(x=>x.Kind).ThenBy(x=>x.Code,StringComparer.Ordinal).ThenBy(x=>x.Metric).ToArray();
        var single=OfflineShardWriter.Write(domain,baseKey,publication,dirEpoch,w=>OfflineShardEncoders.Scopes(w,ordered));
        if(single.Raw.Length<=maxRawBytes) return [(domain,baseKey,single.Raw,single.ColsSha256)];
        var chunks=new List<OfflineShardEncoders.Scope[]>();
        SplitScopes(ordered,chunks,domain,baseKey,publication,dirEpoch,maxRawBytes);
        var output=new (string Domain,string Key,byte[] Raw,string Cols)[chunks.Count];
        for(var i=0;i<chunks.Count;i++)
        {
            var key=$"{baseKey}:p{i}";
            var encoded=OfflineShardWriter.Write(domain,key,publication,dirEpoch,w=>OfflineShardEncoders.Scopes(w,chunks[i]));
            output[i]=(domain,key,encoded.Raw,encoded.ColsSha256);
        }
        return output;
    }

    private static void SplitScopes(OfflineShardEncoders.Scope[] slice,List<OfflineShardEncoders.Scope[]> output,
        string domain,string baseKey,long publication,int dirEpoch,int maxRawBytes)
    {
        var probe=OfflineShardWriter.Write(domain,baseKey,publication,dirEpoch,w=>OfflineShardEncoders.Scopes(w,slice));
        if(probe.Raw.Length<=maxRawBytes) { output.Add(slice); return; }
        if(slice.Length>1)
        {
            var mid=slice.Length/2;
            SplitScopes(slice[..mid],output,domain,baseKey,publication,dirEpoch,maxRawBytes);
            SplitScopes(slice[mid..],output,domain,baseKey,publication,dirEpoch,maxRawBytes);
            return;
        }
        var only=slice[0];
        if(only.Rows.Length<=1)
            throw new InvalidOperationException($"Single scope row in {domain}/{baseKey} exceeds max raw bytes ({probe.Raw.Length} > {maxRawBytes}).");
        var half=only.Rows.Length/2;
        SplitScopes([only with { Rows=only.Rows[..half] }],output,domain,baseKey,publication,dirEpoch,maxRawBytes);
        SplitScopes([only with { Rows=only.Rows[half..] }],output,domain,baseKey,publication,dirEpoch,maxRawBytes);
    }

    internal static DateTimeOffset TruncateToMicrosecond(DateTimeOffset value)
    {
        var utc=value.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks-(utc.Ticks%10),TimeSpan.Zero);
    }

    internal static bool AllActiveBlobsExist(
        IReadOnlyDictionary<(string Domain,string Key),(OfflineShard Shard,string Cols)> active,
        IOfflineShardBlobStore blobStore) =>
        active.Count>0 && active.Values.All(x=>blobStore.TryVerifyExists(x.Shard.Sha256));

    internal static (bool Compact,double DeadRatio,int TargetEpoch,int TargetDir,Dictionary<(int Kind,string Id),int> Ordinals,List<(int Kind,string Id,int Ordinal)> Additions)
        PlanDirectoryOrdinals(int formatVersion,int epoch,int dirEpoch,int[] watermarks,IReadOnlyDictionary<(int Kind,string Id),int> priorOrdinals,
            IReadOnlySet<string> liveAccounts,IReadOnlySet<string> liveBands,bool profilesDue,int compactionMinOrdinals=50_000,bool forceCompact=false)
    {
        var deadRatio=priorOrdinals.Count==0?0:priorOrdinals.Count(x=>x.Key.Kind==0?!liveAccounts.Contains(x.Key.Id):!liveBands.Contains(x.Key.Id))/(double)priorOrdinals.Count;
        var compact=forceCompact || formatVersion!=FormatVersion || (profilesDue && priorOrdinals.Count>=compactionMinOrdinals && deadRatio>=.5);
        var targetDir=compact?dirEpoch+1:dirEpoch;
        var targetEpoch=compact?epoch+1:epoch;
        var ordinals=compact?new Dictionary<(int Kind,string Id),int>():new Dictionary<(int Kind,string Id),int>(priorOrdinals);
        var additions=new List<(int Kind,string Id,int Ordinal)>();
        foreach(var kind in new[]{0,1})
        {
            var ids=kind==0?liveAccounts:liveBands;
            var next=compact?0:watermarks[kind]+1;
            var existing=ordinals.Where(x=>x.Key.Kind==kind).Select(x=>x.Key.Id).ToHashSet(StringComparer.Ordinal);
            foreach(var id in ids.Where(x=>!existing.Contains(x)).Order(StringComparer.Ordinal))
            { ordinals[(kind,id)]=next; additions.Add((kind,id,next++)); }
        }
        return (compact,deadRatio,targetEpoch,targetDir,ordinals,additions);
    }

    internal static (string Domain,string Key,byte[] Raw,string Cols)[] EncodeDirectoryShards(
        long publication,int targetDir,IReadOnlyDictionary<(int Kind,string Id),int> ordinals,
        IReadOnlyDictionary<string,string> names,IReadOnlyDictionary<string,(string Type,string Team,string[] Members)> bandInfo)
    {
        var result=new List<(string Domain,string Key,byte[] Raw,string Cols)>();
        void Add(string key,Action<Utf8JsonWriter> columns)
        {
            var encoded=OfflineShardWriter.Write("offline-dir",key,publication,targetDir,columns);
            result.Add(("offline-dir",key,encoded.Raw,encoded.ColsSha256));
        }
        var accountGroups=ordinals.Where(x=>x.Key.Kind==0).GroupBy(x=>x.Value/4096).OrderBy(x=>x.Key).ToArray();
        if(accountGroups.Length==0)
            Add("acct:0",w=>OfflineShardEncoders.Accounts(w,[]));
        else
            foreach(var group in accountGroups)
                Add($"acct:{group.Key}",w=>OfflineShardEncoders.Accounts(w,group.OrderBy(x=>x.Value).Select(x=>(x.Value,x.Key.Id,names.GetValueOrDefault(x.Key.Id,""))).ToArray()));
        var bandGroups=ordinals.Where(x=>x.Key.Kind==1).GroupBy(x=>x.Value/4096).OrderBy(x=>x.Key).ToArray();
        if(bandGroups.Length==0)
            Add("band:0",w=>OfflineShardEncoders.Bands(w,[]));
        else
            foreach(var group in bandGroups)
                Add($"band:{group.Key}",w=>OfflineShardEncoders.Bands(w,group.OrderBy(x=>x.Value).Select(x=>{
                    if(!bandInfo.TryGetValue(x.Key.Id,out var info))
                        throw new InvalidOperationException($"Missing band directory metadata for ordinal {x.Value} ({x.Key.Id}).");
                    return new OfflineShardEncoders.BandDirectory(x.Value,x.Key.Id,OfflineBandType.FromWire(info.Type),info.Team,NameFold.Fold(string.Join(" ",info.Members.Select(m=>names.GetValueOrDefault(m,"")))),info.Members.Select((m,i)=>(i,ordinals[(0,m)])).ToArray());
                }).ToArray()));
        return result.ToArray();
    }

    internal static bool IsNoOpMaintenance(OfflineSyncState? state,int manifestCount,long publication,string fingerprint,bool profilesDue,bool compact,bool allBlobsExist) =>
        allBlobsExist && !compact && !profilesDue && manifestCount==6 && state?.LastBuildPublicationId==publication &&
        string.Equals(state.LastBuildFingerprint,fingerprint,StringComparison.Ordinal);

    private Dictionary<string,(string Type,string Team,string[] Members)> ReadPriorBands(Dictionary<(string Domain,string Key),(OfflineShard Shard,string Cols)> active,Dictionary<(int Kind,string Id),int> ordinals)
    {
        var result=new Dictionary<string,(string,string,string[])>(StringComparer.Ordinal);
        var accounts=ordinals.Where(x=>x.Key.Kind==0).ToDictionary(x=>x.Value,x=>x.Key.Id);
        foreach(var pair in active.Where(x=>x.Key.Domain=="offline-dir"&&x.Key.Key.StartsWith("band:",StringComparison.Ordinal)))
        {
            if(!store.TryOpenRead(pair.Value.Shard.Sha256,out var stream,out _)||stream is null) continue;
            using(stream) using(var gzip=new GZipStream(stream,CompressionMode.Decompress)) using(var doc=JsonDocument.Parse(gzip))
            {
                var cols=doc.RootElement.GetProperty("cols");
                var ids=cols.GetProperty("id"); var types=cols.GetProperty("type"); var teams=cols.GetProperty("teamKey");
                var starts=cols.GetProperty("memberStart"); var counts=cols.GetProperty("memberCount"); var members=cols.GetProperty("member").GetProperty("account");
                for(var i=0;i<ids.GetArrayLength();i++)
                {
                    var id=ids[i].GetString()!; var list=new List<string>();
                    for(var j=starts[i].GetInt32();j<starts[i].GetInt32()+counts[i].GetInt32();j++)
                        if(accounts.TryGetValue(members[j].GetInt32(),out var account)) list.Add(account);
                    result[id]=(BandInstrumentMapping.AllBandTypes[types[i].GetInt32()],teams[i].GetString()!,list.ToArray());
                }
            }
        }
        return result;
    }
    private static int AccountRank(AccountRankingDto x,int metric)=>metric switch{1=>x.WeightedRank,2=>x.TotalScoreRank,3=>x.FcRateRank,4=>x.MaxScorePercentRank,_=>x.AdjustedSkillRank};
    private static int CompositeRank(CompositeRankingDto x,int metric)=>metric switch{1=>x.CompositeRankWeighted??0,2=>x.CompositeRankTotalScore??0,3=>x.CompositeRankFcRate??0,4=>x.CompositeRankMaxScore??0,_=>x.CompositeRank};
    private static int FamilyRank(SoloFamilyRankingDto x,int metric)=>metric switch{1=>x.WeightedRank,2=>x.TotalScoreRank,3=>x.FcRateRank,4=>x.MaxScorePercentRank,_=>x.AdjustedSkillRank};
    private static int BandRank(BandTeamRankingDto x,int metric)=>metric switch{1=>x.WeightedRank,2=>x.TotalScoreRank,3=>x.FcRateRank,_=>x.AdjustedSkillRank};
}
