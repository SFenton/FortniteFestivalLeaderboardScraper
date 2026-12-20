using System.Text.Json;
using FSTService.Persistence;
using FSTService.Sync.Offline;
using FSTService.Sync.Offline.Format;

namespace FSTService.Tests.Unit;

public sealed class OfflineCompactRankingTests
{
    [Fact]
    public void Golden_compact_payloads_match_all_five_dtos_and_omit_nulls()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !Directory.Exists(Path.Combine(root.FullName, "FSTService"))) root = root.Parent;
        Assert.NotNull(root);
        using var golden = JsonDocument.Parse(File.ReadAllText(Path.Combine(root!.FullName, "FSTService/Sync/Offline/Format/compact-ranking-payload-v2.json")));
        Assert.Equal(5, golden.RootElement.GetArrayLength());
        foreach (var sample in golden.RootElement.EnumerateArray())
        {
            var expected = sample.GetProperty("expected").GetRawText();
            var input = sample.GetProperty("input").GetRawText();
            if (sample.GetProperty("kind").GetString() == "band") {
                var band = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(expected)!;
                band["teamMembers"] = JsonSerializer.SerializeToElement(Array.Empty<string>());
                expected = JsonSerializer.Serialize(band);
            }
            var encoded = sample.GetProperty("kind").GetString() switch {
                "account" => OfflineCompactRankingPayloads.Account(JsonSerializer.Deserialize<AccountRankingDto>(expected, OfflineShardEncoders.Json)!),
                "composite" => OfflineCompactRankingPayloads.Composite(JsonSerializer.Deserialize<CompositeRankingDto>(expected, OfflineShardEncoders.Json)!),
                "family" => OfflineCompactRankingPayloads.Family(JsonSerializer.Deserialize<SoloFamilyRankingDto>(expected, OfflineShardEncoders.Json)!),
                "combo" => OfflineCompactRankingPayloads.Combo(
                    JsonSerializer.Deserialize<ComboLeaderboardEntry>(expected, OfflineShardEncoders.Json)!,
                    sample.GetProperty("expected").GetProperty("totalChartedSongs").GetInt32()),
                "band" => OfflineCompactRankingPayloads.Band(JsonSerializer.Deserialize<BandTeamRankingDto>(expected, OfflineShardEncoders.Json)!),
                _ => throw new InvalidOperationException()
            };
            using var inputDoc=JsonDocument.Parse(input); using var encodedDoc=JsonDocument.Parse(encoded);
            var left=inputDoc.RootElement.EnumerateObject().ToDictionary(x=>x.Name,x=>x.Value.ToString());
            var right=encodedDoc.RootElement.EnumerateObject().ToDictionary(x=>x.Name,x=>x.Value.ToString());
            Assert.Equal(left.Count,right.Count);
            foreach(var pair in left) Assert.Equal(pair.Value,right[pair.Key]);
        }
    }

    [Fact]
    public void Song_limits_overflow_threshold_and_format_are_explicit()
    {
        Assert.Equal(3, OfflineGlobalSyncBuilder.FormatVersion);
        Assert.Equal(200, OfflineSyncLimits.GlobalRankingsTopN);
        Assert.Equal(10, OfflineSyncLimits.SongBandBoardTopN);
        Assert.Equal(0, OfflineSyncLimits.MaxBandCombosPerType);
        Assert.Equal<string?>((IEnumerable<string?>)[null], OfflineGlobalSyncBuilder.BandRankingScopeCodes(["c1", "c2"]));
        Assert.Equal<string?>((IEnumerable<string?>)[null, "c1"], OfflineGlobalSyncBuilder.BandRankingScopeCodes(["c1", "c2"], maxCombos: 1));
        var rows = Enumerable.Range(0, 500).Select(i => new LeaderboardEntryDto { Score = i < 20 ? 100001 : 95000 }).ToArray();
        Assert.Equal(30, OfflineShardEncoders.OverflowRows(rows, 100000));
        Assert.Equal(10, OfflineShardEncoders.OverflowRows(rows, null));
        var valid = Enumerable.Range(0, 500).Select(i => new LeaderboardEntryDto { Score = i < 9 ? 100001 : 95000 }).ToArray();
        Assert.Equal(19, OfflineShardEncoders.OverflowRows(valid, 100000));
        Assert.Equal(0.123457, OfflineCompactRankingPayloads.Number(0.1234567));
        Assert.Equal(0, OfflineCompactRankingPayloads.Number(double.NaN));
    }

    [Fact]
    public void Explicit_subject_ids_preserve_account_ids_and_canonicalize_band_ids()
    {
        var account = new OfflineShardEncoders.Stat(0, 1, null, null, null, null, null, "account-a");
        var id = OfflineBandId.Canonical("ABCDEFAB-1234-5678-90AB-CDEF12345678");
        var band = new OfflineShardEncoders.Stat(0, 1, null, null, null, null, null, id);
        Assert.Equal("account-a", account.SubjectId);
        Assert.Equal("abcdefab-1234-5678-90ab-cdef12345678", band.SubjectId);
    }
}
