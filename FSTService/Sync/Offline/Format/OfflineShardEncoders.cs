using System.Text.Json;
using FSTService.Persistence;
using FSTService.Scraping;

namespace FSTService.Sync.Offline.Format;

/// <summary>Canonical column tables and common typed encoders.</summary>
public static class OfflineShardEncoders
{
    public static readonly string[] Domains = ["offline-meta","offline-dir","offline-boards","offline-bandboards","offline-rankings","offline-profiles"];
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static void Array<T>(Utf8JsonWriter w, string name, IEnumerable<T> values)
    { w.WriteStartArray(name); foreach (var value in values) JsonSerializer.Serialize(w, value, Json); w.WriteEndArray(); }
    public static void String(Utf8JsonWriter w, string name, string? value) { if (value is null) w.WriteNull(name); else w.WriteString(name, value); }
    public static int[] Ints(IEnumerable<int?> values) => values.Select(x => x ?? -1).ToArray();
    public static int Pct(double? value) => value.HasValue ? (int)Math.Round(value.Value * 1_000_000) : -1;
    public static int? NullablePct(double? value) => value.HasValue && value.Value >= 0 ? (int)Math.Round(value.Value * 1_000_000) : null;
    public static int? Nullable(int value) => value <= 0 ? null : value;
    public static int? NullableRank(int value) => value > 0 ? value : null;
    public static int Accuracy(int? value) => value is >= 0 and <= 1_000_000 ? value.Value : -1;
    public static int OverflowRows(IReadOnlyList<LeaderboardEntryDto> rows, int? rawMax)
    {
        if (!rawMax.HasValue) return Math.Min(OfflineSyncLimits.SongBoardTopN, rows.Count);
        var threshold = (int)(rawMax.Value * (1.0 + -5.0 / 100.0)); var valid = 0;
        for (var i = 0; i < Math.Min(rows.Count, OfflineSyncLimits.SongBoardOverflowCap); i++)
        {
            if (rows[i].Score <= threshold) valid++;
            if (i >= OfflineSyncLimits.SongBoardTopN - 1 && valid >= OfflineSyncLimits.SongBoardTopN) return i + 1;
        }
        return Math.Min(rows.Count, OfflineSyncLimits.SongBoardOverflowCap);
    }

    public static void Meta(Utf8JsonWriter w, IEnumerable<KeyValuePair<string,string>> values)
    {
        var sorted = values.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
        w.WriteStartObject(); Array(w, "key", sorted.Select(x => x.Key)); Array(w, "value", sorted.Select(x => x.Value)); w.WriteEndObject();
    }

    public static void Accounts(Utf8JsonWriter w, IReadOnlyList<(int Ord, string Id, string Name)> values)
    {
        w.WriteStartObject(); Array(w, "ord", values.Select(x => x.Ord)); Array(w, "id", values.Select(x => x.Id));
        Array(w, "name", values.Select(x => x.Name)); Array(w, "fold", values.Select(x => NameFold.Fold(x.Name))); w.WriteEndObject();
    }

    public sealed record BandDirectory(int Ord, string Id, int Type, string TeamKey, string Fold, (int Slot,int Account)[] Members);
    public static void Bands(Utf8JsonWriter w, IReadOnlyList<BandDirectory> values)
    {
        w.WriteStartObject(); Array(w, "ord", values.Select(x => x.Ord)); Array(w, "id", values.Select(x => x.Id));
        Array(w, "type", values.Select(x => x.Type)); Array(w, "teamKey", values.Select(x => x.TeamKey));
        Array(w, "name", values.Select(_ => "")); Array(w, "fold", values.Select(x => x.Fold));
        var starts = new List<int>(); var counts = new List<int>(); var offset = 0;
        foreach (var x in values) { starts.Add(offset); counts.Add(x.Members.Length); offset += x.Members.Length; }
        Array(w, "memberStart", starts); Array(w, "memberCount", counts);
        w.WriteStartObject("member"); Array(w, "slot", values.SelectMany(x => x.Members).Select(x => x.Slot));
        Array(w, "account", values.SelectMany(x => x.Members).Select(x => x.Account)); w.WriteEndObject(); w.WriteEndObject();
    }

    public sealed record Board(string Song, int Reported, int Local, int? Raw, LeaderboardRankOffsetData? Leeway, IReadOnlyList<LeaderboardEntryDto> Rows);
    public static void Boards(Utf8JsonWriter w, IReadOnlyList<Board> boards, bool totals, Func<string,int> ordinal)
    {
        w.WriteStartObject(); Array(w,"songId",boards.Select(x=>x.Song)); Array(w,"reportedTotalEntries",boards.Select(x=>x.Reported));
        Array(w,"localEntries",boards.Select(x=>x.Local)); Array(w,"showTotals",boards.Select(_=>totals?1:0));
        Array(w,"rawMaxScore",boards.Select(x=>x.Raw)); Array(w,"leewayRemovedAbove",boards.Select(x=>LeewayBucketCodec.Removed(x.Leeway)));
        Array(w,"leewayExact",boards.Select(x=>LeewayBucketCodec.Exact(x.Leeway)));
        var starts = new List<int>(); var counts = new List<int>(); var offset=0;
        foreach(var x in boards) { starts.Add(offset); counts.Add(x.Rows.Count); offset+=x.Rows.Count; }
        Array(w,"rowStart",starts); Array(w,"rowCount",counts); var rows=boards.SelectMany(x=>x.Rows).ToArray();
        w.WriteStartObject("row"); Array(w,"account",rows.Select(x=>ordinal(x.AccountId))); Array(w,"rank",rows.Select(x=>x.Rank));
        Array(w,"apiRank",rows.Select(x=>NullableRank(x.ApiRank))); Array(w,"score",rows.Select(x=>x.Score)); Array(w,"accuracy",rows.Select(x=>x.OfflineAccuracyKnown==false||x.Accuracy<0 ? -1 : x.Accuracy));
        Array(w,"fl",rows.Select(x=>OfflineFlBits.Encode(x.OfflineFullCombo??(x.OfflineAccuracyKnown.HasValue?null:x.IsFullCombo),x.OfflineStars??(x.OfflineAccuracyKnown.HasValue?null:x.Stars),x.OfflineDifficulty??(x.OfflineAccuracyKnown.HasValue?null:x.Difficulty)))); Array(w,"season",rows.Select(x=>x.OfflineSeason??(x.OfflineAccuracyKnown.HasValue?null:Nullable(x.Season)))); Array(w,"pct",rows.Select(x=>x.OfflinePercentile.HasValue?NullablePct(x.OfflinePercentile.Value):x.OfflineAccuracyKnown.HasValue?null:NullablePct(x.Percentile)));
        w.WriteEndObject(); w.WriteEndObject();
    }

    public sealed record BandBoard(string Song, int Reported, int Local, IReadOnlyList<SongBandLeaderboardEntryDto> Rows);
    public static void BandBoards(Utf8JsonWriter w, IReadOnlyList<BandBoard> boards, bool totals, Func<string,int> band, Func<string,int> account)
    {
        w.WriteStartObject(); Array(w,"songId",boards.Select(x=>x.Song)); Array(w,"reportedTotalEntries",boards.Select(x=>x.Reported));
        Array(w,"localEntries",boards.Select(x=>x.Local)); Array(w,"showTotals",boards.Select(_=>totals?1:0));
        var starts=new List<int>(); var counts=new List<int>(); var offset=0;
        foreach(var x in boards) { starts.Add(offset); counts.Add(x.Rows.Count); offset+=x.Rows.Count; }
        Array(w,"rowStart",starts); Array(w,"rowCount",counts); var rows=boards.SelectMany(x=>x.Rows).ToArray();
        var memberStarts=new List<int>(); var memberCounts=new List<int>(); offset=0;
        foreach(var x in rows) { memberStarts.Add(offset); memberCounts.Add(x.Members.Count); offset+=x.Members.Count; }
        w.WriteStartObject("row"); Array(w,"band",rows.Select(x=>band(x.BandId))); Array(w,"rank",rows.Select(x=>x.Rank));
        Array(w,"score",rows.Select(x=>x.Score)); Array(w,"accuracy",rows.Select(x=>x.OfflineAccuracyKnown==false?-1:Accuracy(x.Accuracy))); Array(w,"fl",rows.Select(x=>OfflineFlBits.Encode(x.OfflineFullCombo??(x.OfflineAccuracyKnown.HasValue?null:x.IsFullCombo),x.OfflineStars??(x.OfflineAccuracyKnown.HasValue?null:x.Stars),x.OfflineDifficulty??(x.OfflineAccuracyKnown.HasValue?null:x.Difficulty))));
        Array(w,"season",rows.Select(x=>x.OfflineSeason??(x.OfflineAccuracyKnown.HasValue?null:Nullable(x.Season)))); Array(w,"pct",rows.Select(x=>x.OfflinePercentile.HasValue?NullablePct(x.OfflinePercentile.Value):x.OfflineAccuracyKnown.HasValue?null:NullablePct(x.Percentile))); Array(w,"memberStart",memberStarts); Array(w,"memberCount",memberCounts); w.WriteEndObject();
        var members=rows.SelectMany(x=>x.Members.Select((m,i)=>(m,i))).ToArray();
        w.WriteStartObject("member"); Array(w,"slot",members.Select(x=>x.i)); Array(w,"account",members.Select(x=>account(x.m.AccountId)));
        Array(w,"instrument",members.Select(x=>OfflineInstrumentEnum.FromCanonical(x.m.Instruments.FirstOrDefault()))); Array(w,"score",members.Select(x=>x.m.Score??-1));
        Array(w,"accuracy",members.Select(x=>Accuracy(x.m.Accuracy))); Array(w,"fl",members.Select(x=>OfflineFlBits.Encode(x.m.IsFullCombo,x.m.Stars,x.m.Difficulty)));
        Array(w,"season",members.Select(x=>x.m.Season)); w.WriteEndObject(); w.WriteEndObject();
    }

    public sealed record Stat(int Subject,int Rank,long? Score,int? Pct,int? Fc,int? Played,string? Payload,string? SubjectId = null);
    public sealed record Scope(int Kind,string Code,int Metric,int Total,Stat[] Rows);
    public static void Scopes(Utf8JsonWriter w, IReadOnlyList<Scope> scopes)
    {
        scopes=scopes.OrderBy(x=>x.Kind).ThenBy(x=>x.Code,StringComparer.Ordinal).ThenBy(x=>x.Metric).ToArray();
        w.WriteStartObject(); Array(w,"scopeKind",scopes.Select(x=>x.Kind)); Array(w,"code",scopes.Select(x=>x.Code));
        Array(w,"metric",scopes.Select(x=>x.Metric)); Array(w,"totalRanked",scopes.Select(x=>x.Total));
        var starts=new List<int>(); var counts=new List<int>(); var offset=0;
        foreach(var x in scopes) { starts.Add(offset); counts.Add(x.Rows.Length); offset+=x.Rows.Length; }
        Array(w,"rowStart",starts); Array(w,"rowCount",counts); var rows=scopes.SelectMany(x=>x.Rows).ToArray();
        w.WriteStartObject("stat"); Array(w,"subject",rows.Select(x=>x.Subject)); Array(w,"rank",rows.Select(x=>x.Rank));
        Array(w,"score",rows.Select(x=>x.Score)); Array(w,"pct",rows.Select(x=>x.Pct)); Array(w,"fc",rows.Select(x=>x.Fc));
        Array(w,"played",rows.Select(x=>x.Played)); Array(w,"payload",rows.Select(x=>x.Payload)); w.WriteEndObject(); w.WriteEndObject();
    }
}
