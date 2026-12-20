using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Offline.Format;

namespace FSTService.Tests.Unit;

public sealed class OfflineShardFormatTests
{
    [Fact]
    public void Golden_fixtures_are_byte_identical_and_ci_cannot_regenerate()
    {
        var root=Path.Combine(AppContext.BaseDirectory,"Fixtures","offline-sync");
        var repo=FindRepo();
        var regen=Environment.GetEnvironmentVariable("FST_REGEN_OFFLINE_FIXTURES")=="1";
        Assert.False(regen && (Environment.GetEnvironmentVariable("CI")=="true" || Environment.GetEnvironmentVariable("GITHUB_ACTIONS")=="true"));
        var sums=new SortedDictionary<string,string>(StringComparer.Ordinal);
        foreach(var pair in Cases())
        {
            var output=OfflineShardWriter.Write(pair.Value.Domain,pair.Value.Shard,123,1,pair.Value.Columns);
            var expected=JsonSerializer.SerializeToUtf8Bytes(pair.Value.Expected,OfflineShardEncoders.Json);
            var sha=Convert.ToHexStringLower(SHA256.HashData(output.Wire));
            sums[pair.Key+".bin"]=sha;
            if(regen)
            {
                Directory.CreateDirectory(Path.Combine(repo,"FSTService.Tests","Fixtures","offline-sync"));
                File.WriteAllBytes(Path.Combine(repo,"FSTService.Tests","Fixtures","offline-sync",pair.Key+".bin"),output.Wire);
                File.WriteAllBytes(Path.Combine(repo,"FSTService.Tests","Fixtures","offline-sync",pair.Key+".raw.json"),output.Raw);
                File.WriteAllBytes(Path.Combine(repo,"FSTService.Tests","Fixtures","offline-sync",pair.Key+".expected.json"),expected);
            }
            else
            {
                Assert.Equal(File.ReadAllBytes(Path.Combine(root,pair.Key+".raw.json")),output.Raw);
                Assert.Equal(File.ReadAllBytes(Path.Combine(root,pair.Key+".bin")),output.Wire);
                Assert.Equal(File.ReadAllBytes(Path.Combine(root,pair.Key+".expected.json")),expected);
                Assert.Equal(output.Raw,Decode(output.Wire));
            }
        }
        var sumsText=string.Join("\n",sums.Select(x=>$"{x.Value}  {x.Key}"))+"\n";
        if(regen) File.WriteAllText(Path.Combine(repo,"FSTService.Tests","Fixtures","offline-sync","SHA256SUMS"),sumsText);
        else Assert.Equal(sumsText,File.ReadAllText(Path.Combine(root,"SHA256SUMS")));
    }

    [Fact]
    public void Primitives_match_live_boundaries_and_null_sentinels()
    {
        Assert.Equal(0x811c9dc5u,Fnv1a32.Hash(""));
        Assert.Equal(0xe40c292cu,Fnv1a32.Hash("a"));
        Assert.Equal(0xbf9cf968u,Fnv1a32.Hash("foobar"));
        Assert.Equal("eclair",NameFold.Fold("Éclair"));
        Assert.Equal("abc",NameFold.Fold("ＡＢＣ"));
        Assert.Equal("a b",NameFold.Fold("  a\t\tb  "));
        Assert.Equal(6,OfflineInstrumentEnum.FromEpic(7));
        Assert.Equal(8,OfflineInstrumentEnum.FromEpic(6));
        Assert.Equal(7,OfflineInstrumentEnum.FromEpic(8));
        Assert.Equal(28,OfflineFlBits.Encode(null,null,-1));
        Assert.Equal(100099,LeaderboardRankOffsetCalculator.CalculateThreshold(100000,1));
        Assert.Equal(253749,LeaderboardRankOffsetCalculator.CalculateThreshold(250000,15));
        Assert.Equal(1,LeaderboardRankOffsetCalculator.ToLeewayTenths(.05));
        Assert.Equal(-1,LeaderboardRankOffsetCalculator.ToLeewayTenths(-.05));
        Assert.Equal(3,LeaderboardRankOffsetCalculator.ToLeewayTenths(.25));
        Assert.Equal(-3,LeaderboardRankOffsetCalculator.ToLeewayTenths(-.25));
        Assert.Equal(50,LeaderboardRankOffsetCalculator.ToLeewayTenths(7));
        Assert.Equal(-50,LeaderboardRankOffsetCalculator.ToLeewayTenths(-7));
        var removed=Enumerable.Range(0,101).Select(_=>0).ToArray(); removed[100]=-2;
        Assert.Equal(101,DecodeVarints(Convert.FromBase64String(LeewayBucketCodec.Removed(removed))).Length);
        Assert.Equal(-2,DecodeVarints(Convert.FromBase64String(LeewayBucketCodec.Removed(removed)))[100]);
        Assert.Equal(13,Convert.FromBase64String(LeewayBucketCodec.Exact(Enumerable.Range(0,101).Select(i=>i==100).ToArray())).Length);
    }

    [Fact]
    public void Zero_percentile_is_valid_and_only_null_or_negative_is_missing()
    {
        Assert.Equal(0,OfflineShardEncoders.NullablePct(0));
        Assert.Equal(0,OfflineShardEncoders.NullablePct(0.0));
        Assert.Null(OfflineShardEncoders.NullablePct(null));
        Assert.Null(OfflineShardEncoders.NullablePct(-1));
        Assert.Equal(250000,OfflineShardEncoders.NullablePct(.25));
        var rows=new[]{
            new LeaderboardEntryDto{AccountId="a",Percentile=0},
            new LeaderboardEntryDto{AccountId="b",Percentile=-1},
            new LeaderboardEntryDto{AccountId="c",OfflineAccuracyKnown=false},
        };
        using var stream=new MemoryStream(); using(var writer=new Utf8JsonWriter(stream))
            OfflineShardEncoders.Boards(writer,[new("song",0,3,null,null,rows)],false,_=>0);
        using var json=JsonDocument.Parse(stream.ToArray());
        var pct=json.RootElement.GetProperty("row").GetProperty("pct");
        Assert.Equal(0,pct[0].GetInt32()); Assert.Equal(JsonValueKind.Null,pct[1].ValueKind); Assert.Equal(JsonValueKind.Null,pct[2].ValueKind);
    }

    [Fact]
    public void Nullable_encoders_and_number_writer_preserve_nulls_and_reject_nonfinite_numbers()
    {
        Assert.Equal([1, -1, 0], OfflineShardEncoders.Ints([1, null, 0]));
        Assert.Equal(-1, OfflineShardEncoders.Pct(null));
        Assert.Equal(250000, OfflineShardEncoders.Pct(.25));

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            OfflineShardEncoders.String(writer, "missing", null);
            OfflineShardEncoders.String(writer, "present", "hello");
            OfflineShardWriter.Number(writer, "absent", null);
            OfflineShardWriter.Number(writer, "number", 1.25);
            writer.WriteEndObject();
        }
        using var doc = JsonDocument.Parse(stream.ToArray());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("missing").ValueKind);
        Assert.Equal("hello", doc.RootElement.GetProperty("present").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("absent").ValueKind);
        Assert.Equal(1.25, doc.RootElement.GetProperty("number").GetDouble());

        foreach (var value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            using var invalidStream = new MemoryStream();
            using var writer = new Utf8JsonWriter(invalidStream);
            writer.WriteStartObject();
            Assert.Throws<ArgumentException>(() => OfflineShardWriter.Number(writer, "bad", value));
        }
    }

    [Fact]
    public void Bucket_and_wire_enums_distinguish_unknown_and_known_values()
    {
        Assert.Equal((int)(Fnv1a32.Hash("foobar") % OfflineSyncLimits.BoardBuckets), Fnv1a32.Bucket("foobar"));
        Assert.Equal(-1, OfflineBandType.FromWire(null));
        Assert.Equal(-1, OfflineBandType.FromWire("unknown"));
        Assert.Equal(0, OfflineBandType.FromWire(BandInstrumentMapping.AllBandTypes[0]));
        Assert.Equal(-1, OfflineInstrumentEnum.FromCanonical(null));
        Assert.Equal(-1, OfflineInstrumentEnum.FromCanonical("unknown"));
        Assert.Equal(-1, OfflineInstrumentEnum.FromEpic(null));
        Assert.Equal(0, OfflineInstrumentEnum.FromCanonical(ComboIds.CanonicalOrder[0]));
    }

    [Fact]
    public void Board_overflow_extends_for_invalid_top_scores_but_stops_at_cap()
    {
        var top = OfflineSyncLimits.SongBoardTopN;
        var cap = OfflineSyncLimits.SongBoardOverflowCap;
        var rows = Enumerable.Range(0, cap + 1)
            .Select(i => new LeaderboardEntryDto { AccountId = i.ToString(), Score = i < 2 ? 1000 : 950 })
            .ToArray();
        Assert.Equal(top, OfflineShardEncoders.OverflowRows(rows, null));
        Assert.Equal(top + 2, OfflineShardEncoders.OverflowRows(rows, 1000));
        var overThreshold = Enumerable.Range(0, cap + 1)
            .Select(i => new LeaderboardEntryDto { AccountId = i.ToString(), Score = 1000 }).ToArray();
        Assert.Equal(cap, OfflineShardEncoders.OverflowRows(overThreshold, 1000));
    }

    internal static Dictionary<string,(string Domain,string Shard,Action<Utf8JsonWriter> Columns,object Expected)> Cases()
    {
        var all=new Dictionary<string,(string,string,Action<Utf8JsonWriter>,object)>(StringComparer.Ordinal);
        void Add(string name,string domain,string shard,Action<Utf8JsonWriter> cols,object expected)=>all.Add(name,(domain,shard,cols,expected));
        var id="00000000000000000000000000000001";
        var row=new LeaderboardEntryDto{AccountId=id,Rank=2,ApiRank=3,Score=100000,Accuracy=-1,Stars=0,Difficulty=-1,Percentile=-1};
        OfflineShardEncoders.Board Board(int reported,int local)=>new("song-1",reported,local,100000,null,[row]);
        Add("boards-reported-zero","offline-boards","inst:0:b0",w=>OfflineShardEncoders.Boards(w,[Board(0,37)],true,_=>0),new{reportedTotalEntries=0,localEntries=37,rank=2,rankSource="computed"});
        Add("boards-boundary","offline-boards","inst:0:b0",w=>OfflineShardEncoders.Boards(w,[Board(50,37)],true,_=>0),new{thresholds=new[]{100099,253749},tenths=new[]{1,-1,3,-3,50,-50}});
        var exact=Enumerable.Range(0,101).Select(x=>x%2==0).ToArray();
        var leeway=new LeaderboardRankOffsetData{Removed=Enumerable.Range(0,101).Select(x=>x/2).ToArray(),Exact=exact};
        Add("boards-leeway-inexact","offline-boards","inst:0:b0",w=>OfflineShardEncoders.Boards(w,[new("song-1",50,37,100000,leeway,[row,Row(2,0,100000)])],true,_=>0),new{exact,rankSources=new[]{"choptExact","epic","localFiltered"}});
        var overflow=Enumerable.Range(0,500).Select(i=>Row(i+1,3,i<200?100001:100000)).ToArray();
        Add("boards-overflow","offline-boards","inst:0:b0",w=>OfflineShardEncoders.Boards(w,[new("song-1",500,500,100000,null,overflow)],true,_=>0),new{rows=500,cap=500});
        Add("fl-nulls","offline-boards","inst:0:b0",w=>OfflineShardEncoders.Boards(w,[new("song-1",0,3,100000,null,[new(){AccountId=id,Rank=2,ApiRank=3,Score=100000,Accuracy=-1,OfflineAccuracyKnown=false},new(){AccountId=id,Rank=3,Score=100000,Accuracy=-1,OfflineAccuracyKnown=true,OfflinePercentile=0},new(){AccountId=id,Rank=4,Score=100000,Accuracy=-1,OfflineAccuracyKnown=true,OfflinePercentile=-1}])],true,_=>0),new{fl=OfflineFlBits.Encode(null,null,-1),accuracy=-1,pct=new int?[]{null,0,null}});
        var songs=new[]{"","a","foobar","9b468bdf-3379-4297-b1f3-41d337593ef9","1faef457-e84e-424b-b9de-65417f34f863","573fdeab-1bd8-4432-aee9-ba9c7596ace5"};
        Assert.Equal(new uint[]{895463565,2396771319,63239748},songs.Skip(3).Select(Fnv1a32.Hash));
        Add("fnv","offline-meta","meta",w=>OfflineShardEncoders.Meta(w,songs.Select(x=>new KeyValuePair<string,string>(x,Fnv1a32.Hash(x).ToString()))),songs.ToDictionary(x=>x,x=>Fnv1a32.Hash(x)));
        var band=BandIdentity.CreateBandId("Band_Duets","a:b");
        Add("band-uuid","offline-dir","band:0",w=>OfflineShardEncoders.Bands(w,[new(0,band,0,"a:b","",[])]),new{id=band,bytes=Convert.ToHexString(OfflineBandId.ToBigEndianBytes(band))});
        var names=new[]{"Éclair","ＡＢＣ","  a\t\tb  "};
        Add("name-fold","offline-dir","acct:0",w=>OfflineShardEncoders.Accounts(w,names.Select((x,i)=>(i,id,x)).ToArray()),names.Select(NameFold.Fold).ToArray());
        var zero=Enumerable.Repeat(0,101).ToArray(); var monotone=Enumerable.Range(0,101).ToArray();
        Add("leeway-codec","offline-meta","meta",w=>OfflineShardEncoders.Meta(w,[new("removed",LeewayBucketCodec.Removed(Enumerable.Range(0,101).Select(x=>x==100?-2:0).ToArray())),new("exact",LeewayBucketCodec.Exact(exact)),new("zero",LeewayBucketCodec.Removed(zero)),new("monotone",LeewayBucketCodec.Removed(monotone)),new("rawNull",LeewayBucketCodec.Removed((LeaderboardRankOffsetData?)null)??"null")]),new{removed=Enumerable.Range(0,101).Select(x=>x==100?-2:0),exact,zero,monotone,rawNull=(string?)null});
        Add("meta","offline-meta","meta",w=>OfflineShardEncoders.Meta(w,[new("topN","200")]),new{key="topN",value="200"});
        Add("dir-acct","offline-dir","acct:0",w=>OfflineShardEncoders.Accounts(w,[(0,id,"Name")]),new{ord=0,id});
        Add("dir-band","offline-dir","band:0",w=>OfflineShardEncoders.Bands(w,[new(0,band,0,"a:b","name",[(0,0)])]),new{ord=0,id=band});
        Add("boards","offline-boards","inst:0:b0",w=>OfflineShardEncoders.Boards(w,[Board(0,1)],true,_=>0),new{rows=1});
        var member=new PlayerBandMemberDto{AccountId=id,Instruments=[],Score=null,Accuracy=null,IsFullCombo=null,Stars=null,Difficulty=null};
        Add("bandboards","offline-bandboards","band:0:b0",w=>OfflineShardEncoders.BandBoards(w,[new("song-1",1,1,[new(){BandId=band,Rank=1,Score=1,Accuracy=-1,Percentile=-1,Members=[member]}])],true,_=>0,_=>0),new{instrument=-1,score=-1,accuracy=-1});
        Add("rankings","offline-rankings","solo:inst:0",w=>OfflineShardEncoders.Scopes(w,[new(0,"Solo_Guitar",0,1,[new(0,1,null,null,null,null,null)])]),new{rows=1});
        Add("profiles","offline-profiles","prof:a:0",w=>OfflineShardEncoders.Scopes(w,[new(0,"Solo_Guitar",0,1,[new(0,1,null,null,null,null,null)])]),new{rows=1});
        return all;
        LeaderboardEntryDto Row(int rank,int api,int score)=>new(){AccountId=id,Rank=rank,ApiRank=api,Score=score,Accuracy=-1,Stars=0,Difficulty=-1,Percentile=-1};
    }

    private static int[] DecodeVarints(byte[] bytes)
    {
        var result=new List<int>(); ulong value=0; int shift=0;
        foreach(var b in bytes) { value|=(ulong)(b&127)<<shift; if((b&128)!=0){shift+=7;continue;} result.Add((value&1)==0?(int)(value>>1):-(int)(value>>1)-1); value=0;shift=0; }
        return result.ToArray();
    }
    private static byte[] Decode(byte[] wire) { using var input=new MemoryStream(wire); using var gzip=new GZipStream(input,CompressionMode.Decompress); using var output=new MemoryStream(); gzip.CopyTo(output); return output.ToArray(); }
    private static string FindRepo() { var dir=new DirectoryInfo(AppContext.BaseDirectory); while(dir is not null && !Directory.Exists(Path.Combine(dir.FullName,".git"))) dir=dir.Parent; return dir?.FullName??throw new DirectoryNotFoundException(); }
}
