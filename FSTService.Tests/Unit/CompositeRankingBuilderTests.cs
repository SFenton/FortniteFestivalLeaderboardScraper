using System.Reflection;
using FSTService.Persistence;
using FSTService.Scraping;
using AccountMetrics = FSTService.Scraping.RankingsCalculator.AccountMetrics;

namespace FSTService.Tests.Unit;

/// <summary>
/// Proves the compact composite builder and ranking-data loader produce the
/// same rows, in the same order, as the pre-OOM-fix implementation.
/// </summary>
public sealed class CompositeRankingBuilderTests
{
    private static readonly PropertyInfo[] DtoProperties = typeof(CompositeRankingDto)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Build_matches_legacy_composite_rankings(int seed)
    {
        var data = GenerateData(seed);

        var expected = LegacyComputeCompositeRankings(data.Instruments, data.Metrics, data.Ranks);
        var actual = CompositeRankingBuilder.Build(data.Instruments, data.Metrics, data.Ranks);

        AssertSameRows(expected, actual);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    public void Loaded_data_matches_legacy_load_and_composite(int seed)
    {
        var data = GenerateData(seed);
        var instruments = data.Instruments.Where(data.Metrics.ContainsKey).ToList();
        var distinct = instruments.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var summaries = distinct.ToDictionary(
            instrument => instrument,
            instrument => ToSummaries(data.Metrics[instrument]),
            StringComparer.OrdinalIgnoreCase);
        var rankRows = distinct.ToDictionary(
            instrument => instrument,
            instrument => data.Ranks[instrument]
                .Select(row => (row.Key, 0.0, 0, row.Value))
                .ToList(),
            StringComparer.OrdinalIgnoreCase);

        var (legacyMetrics, legacyRanks) = LegacyLoad(instruments, summaries, rankRows);
        var metrics = RankingDataLoader.LoadMetrics(instruments, instrument => summaries[instrument]);
        var ranks = RankingDataLoader.LoadCompositeSkillRanks(instruments, instrument => rankRows[instrument]);

        foreach (var instrument in instruments)
            Assert.Equal(legacyMetrics[instrument].ToList(), metrics[instrument].ToList());
        Assert.Contains(ranks.Values, rows => rows.Count > 0);
        AssertSameRows(
            LegacyComputeCompositeRankings(instruments, legacyMetrics, legacyRanks),
            CompositeRankingBuilder.Build(instruments, metrics, ranks));
    }

    [Fact]
    public void LoadMetrics_shares_one_account_id_string_across_instruments()
    {
        var guitar = new[] { Summary(new string("acct-1".AsSpan())) };
        var bass = new[] { Summary(new string("acct-1".AsSpan())) };

        var metrics = RankingDataLoader.LoadMetrics(
            ["Solo_Guitar", "Solo_Bass"],
            instrument => instrument == "Solo_Guitar" ? guitar : bass);

        Assert.Same(metrics["Solo_Guitar"].Keys.Single(), metrics["Solo_Bass"].Keys.Single());
    }

    [Fact]
    public void Build_rejects_case_variant_instruments_with_different_data()
    {
        var metrics = new Dictionary<string, Dictionary<string, AccountMetrics>>(StringComparer.Ordinal)
        {
            ["Solo_Guitar"] = new() { ["a"] = Metrics(1, 1) },
            ["solo_guitar"] = new() { ["a"] = Metrics(2, 1) },
        };

        Assert.Throws<ArgumentException>(() => CompositeRankingBuilder.Build(
            ["Solo_Guitar", "solo_guitar"],
            metrics,
            new Dictionary<string, Dictionary<string, int>>()));
    }

    private static void AssertSameRows(
        IReadOnlyList<CompositeRankingDto> expected,
        IReadOnlyList<CompositeRankingDto> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        var index = 0;
        foreach (var row in actual)
        {
            var legacy = expected[index];
            foreach (var property in DtoProperties)
            {
                var expectedValue = property.GetValue(legacy);
                var actualValue = property.GetValue(row);
                if (expectedValue is double expectedDouble && actualValue is double actualDouble)
                {
                    Assert.True(
                        BitConverter.DoubleToInt64Bits(expectedDouble) == BitConverter.DoubleToInt64Bits(actualDouble),
                        $"Row {index} ({legacy.AccountId}) {property.Name}: expected {expectedDouble:R}, got {actualDouble:R}.");
                }
                else
                {
                    Assert.True(
                        Equals(expectedValue, actualValue),
                        $"Row {index} ({legacy.AccountId}) {property.Name}: expected {expectedValue}, got {actualValue}.");
                }
            }

            index++;
        }

        Assert.Equal(expected.Count, index);
    }

    private sealed record TestData(
        List<string> Instruments,
        Dictionary<string, Dictionary<string, AccountMetrics>> Metrics,
        Dictionary<string, Dictionary<string, int>> Ranks);

    /// <summary>
    /// Random data with ties, NaN ratings, zero-song accounts, case-variant
    /// account IDs, a case-sensitive instrument map, a repeated instrument, a
    /// missing instrument, a non-skill instrument, and accounts named after
    /// instruments (the only rows the skill-rank lookup can read).
    /// </summary>
    private static TestData GenerateData(int seed)
    {
        var random = new Random(seed);
        var accounts = new List<string> { "", "Solo_Guitar", "solo_bass", "SOLO_PERIPHERALDRUMS" };
        for (var i = 0; i < 600; i++)
            accounts.Add($"acct{i:x4}");
        for (var i = 0; i < 40; i++)
            accounts.Add(accounts[random.Next(4, accounts.Count)].ToUpperInvariant());

        var instruments = CompositeRankingBuilder.SkillInstruments.Append("Solo_Custom").ToList();
        var metrics = new Dictionary<string, Dictionary<string, AccountMetrics>>(StringComparer.OrdinalIgnoreCase);
        var ranks = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var instrument in instruments)
        {
            var caseSensitive = instrument == "Solo_Drums";
            var rows = new Dictionary<string, AccountMetrics>(
                caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            var instrumentRanks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var density = random.NextDouble() * 0.7 + 0.1;
            foreach (var account in accounts.OrderBy(_ => random.Next()))
            {
                if (random.NextDouble() > density)
                    continue;

                rows[account] = RandomMetrics(random);
                instrumentRanks[account] = random.Next(1, 1000);
            }

            metrics[instrument] = rows;
            ranks[instrument] = instrumentRanks;
        }

        instruments.Insert(3, "solo_bass");
        instruments.Insert(5, "Solo_Missing");
        return new TestData(instruments, metrics, ranks);
    }

    private static AccountMetrics RandomMetrics(Random random)
    {
        double[] ratings = [0.1, 0.25, 0.5, 0.75, double.NaN];
        var songs = random.Next(0, 4);
        return new AccountMetrics(
            random.Next(10) == 0 ? random.NextDouble() : ratings[random.Next(ratings.Length - 1 + (random.Next(20) == 0 ? 1 : 0))],
            ratings[random.Next(4)],
            ratings[random.Next(4)],
            random.Next(3) * 100_000L,
            ratings[random.Next(4)],
            songs,
            random.Next(0, songs + 1));
    }

    private static AccountMetrics Metrics(double rating, int songs)
        => new(rating, rating, rating, 1, rating, songs, 0);

    private static AccountRankingSummary Summary(string accountId)
        => new(accountId, 0.5, 0.5, 0.5, 1, 0.5, 1, 0, 1, 1, 0.5, 0.5, 0.5);

    private static List<AccountRankingSummary> ToSummaries(Dictionary<string, AccountMetrics> rows)
        => rows.Select(row => new AccountRankingSummary(
                new string(row.Key.AsSpan()),
                row.Value.AdjustedRating,
                row.Value.WeightedRating,
                row.Value.FcRate,
                row.Value.TotalScore,
                row.Value.MaxScorePercent,
                row.Value.SongsPlayed,
                row.Value.FullComboCount,
                row.Value.TotalChartedSongs,
                1,
                row.Value.RawSkillRating,
                row.Value.RawWeightedRating,
                row.Value.RawMaxScorePercent))
            .ToList();

    // Pre-fix load block from RankingsCalculator.ComputeAllCoreAsync.
    private static (Dictionary<string, Dictionary<string, AccountMetrics>> Metrics, Dictionary<string, Dictionary<string, int>> Ranks) LegacyLoad(
        IReadOnlyList<string> instruments,
        Dictionary<string, List<AccountRankingSummary>> summaries,
        Dictionary<string, List<(string Key, double, int, int Value)>> rankRows)
    {
        var rankingDataFull = new Dictionary<string, Dictionary<string, AccountMetrics>>(StringComparer.OrdinalIgnoreCase);
        var rankingDataRanks = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var instrument in instruments)
        {
            var full = new Dictionary<string, AccountMetrics>(StringComparer.OrdinalIgnoreCase);
            foreach (var summary in summaries[instrument])
                full[summary.AccountId] = new AccountMetrics(
                    summary.AdjustedSkillRating,
                    summary.WeightedRating,
                    summary.FcRate,
                    summary.TotalScore,
                    summary.MaxScorePercent,
                    summary.SongsPlayed,
                    summary.FullComboCount,
                    summary.TotalChartedSongs,
                    summary.RawSkillRating,
                    summary.RawWeightedRating,
                    summary.RawMaxScorePercent);
            rankingDataFull[instrument] = full;

            var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (accountId, _, _, rank) in rankRows[instrument])
                ranks[accountId] = rank;
            rankingDataRanks[instrument] = ranks;
        }

        return (rankingDataFull, rankingDataRanks);
    }

    // Pre-fix RankingsCalculator.ComputeCompositeRankings, kept verbatim as the oracle.
    private static List<CompositeRankingDto> LegacyComputeCompositeRankings(
        IReadOnlyList<string> instruments,
        Dictionary<string, Dictionary<string, AccountMetrics>> fullData,
        Dictionary<string, Dictionary<string, int>> perAccountAdjustedRank)
    {
        int estimatedAccounts = 0;
        foreach (var instData in fullData.Values)
            if (instData.Count > estimatedAccounts) estimatedAccounts = instData.Count;
        var perAccount = new Dictionary<string, Dictionary<string, AccountMetrics>>(estimatedAccounts, StringComparer.OrdinalIgnoreCase);

        foreach (var instrument in instruments)
        {
            if (!fullData.TryGetValue(instrument, out var instData)) continue;
            foreach (var (accountId, metrics) in instData)
            {
                if (!perAccount.TryGetValue(accountId, out var dict))
                {
                    dict = new Dictionary<string, AccountMetrics>(StringComparer.OrdinalIgnoreCase);
                    perAccount[accountId] = dict;
                }
                dict[instrument] = metrics;
            }
        }

        var composites = new List<LegacyCompositeAccountData>(perAccount.Count);
        foreach (var (accountId, instrumentData) in perAccount)
        {
            int totalSongs = 0;
            double adjWeightedSum = 0;
            double wgtWeightedSum = 0;
            double fcWeightedSum = 0;
            double totalScore = 0;
            double msWeightedSum = 0;

            foreach (var (_, m) in instrumentData)
            {
                adjWeightedSum += m.AdjustedRating * m.SongsPlayed;
                wgtWeightedSum += m.WeightedRating * m.SongsPlayed;
                fcWeightedSum += m.FcRate * m.SongsPlayed;
                totalScore += m.TotalScore;
                msWeightedSum += m.MaxScorePercent * m.SongsPlayed;
                totalSongs += m.SongsPlayed;
            }

            if (totalSongs == 0) continue;

            composites.Add(new LegacyCompositeAccountData(
                accountId,
                adjWeightedSum / totalSongs,
                wgtWeightedSum / totalSongs,
                fcWeightedSum / totalSongs,
                totalScore,
                msWeightedSum / totalSongs,
                instrumentData.Count,
                totalSongs,
                instrumentData));
        }

        var adjustedRanks = LegacyRankBy(composites, c => c.AdjustedRating, ascending: true);
        var weightedRanks = LegacyRankBy(composites, c => c.WeightedRating, ascending: true);
        var fcRateRanks = LegacyRankBy(composites, c => c.FcRateRating, ascending: false);
        var totalScoreRanks = LegacyRankBy(composites, c => c.TotalScoreRating, ascending: false);
        var maxScoreRanks = LegacyRankBy(composites, c => c.MaxScoreRating, ascending: false);

        var rankings = new List<CompositeRankingDto>(composites.Count);
        for (int i = 0; i < composites.Count; i++)
        {
            var c = composites[i];
            var adjRankDict = perAccountAdjustedRank.GetValueOrDefault(c.AccountId);
            rankings.Add(new CompositeRankingDto
            {
                AccountId = c.AccountId,
                InstrumentsPlayed = c.InstrumentsPlayed,
                TotalSongsPlayed = c.TotalSongsPlayed,
                CompositeRating = c.AdjustedRating,
                CompositeRank = adjustedRanks[c.AccountId],
                GuitarAdjustedSkill = LegacyGetInstrumentSkill(c.InstrumentData, "Solo_Guitar"),
                GuitarSkillRank = adjRankDict?.GetValueOrDefault("Solo_Guitar"),
                BassAdjustedSkill = LegacyGetInstrumentSkill(c.InstrumentData, "Solo_Bass"),
                BassSkillRank = adjRankDict?.GetValueOrDefault("Solo_Bass"),
                DrumsAdjustedSkill = LegacyGetInstrumentSkill(c.InstrumentData, "Solo_Drums"),
                DrumsSkillRank = adjRankDict?.GetValueOrDefault("Solo_Drums"),
                VocalsAdjustedSkill = LegacyGetInstrumentSkill(c.InstrumentData, "Solo_Vocals"),
                VocalsSkillRank = adjRankDict?.GetValueOrDefault("Solo_Vocals"),
                ProGuitarAdjustedSkill = LegacyGetInstrumentSkill(c.InstrumentData, "Solo_PeripheralGuitar"),
                ProGuitarSkillRank = adjRankDict?.GetValueOrDefault("Solo_PeripheralGuitar"),
                ProBassAdjustedSkill = LegacyGetInstrumentSkill(c.InstrumentData, "Solo_PeripheralBass"),
                ProBassSkillRank = adjRankDict?.GetValueOrDefault("Solo_PeripheralBass"),
                ProVocalsAdjustedSkill = LegacyGetInstrumentSkill(c.InstrumentData, "Solo_PeripheralVocals"),
                ProVocalsSkillRank = adjRankDict?.GetValueOrDefault("Solo_PeripheralVocals"),
                ProCymbalsAdjustedSkill = LegacyGetInstrumentSkill(c.InstrumentData, "Solo_PeripheralCymbals"),
                ProCymbalsSkillRank = adjRankDict?.GetValueOrDefault("Solo_PeripheralCymbals"),
                ProDrumsAdjustedSkill = LegacyGetInstrumentSkill(c.InstrumentData, "Solo_PeripheralDrums"),
                ProDrumsSkillRank = adjRankDict?.GetValueOrDefault("Solo_PeripheralDrums"),
                CompositeRatingWeighted = c.WeightedRating,
                CompositeRankWeighted = weightedRanks[c.AccountId],
                CompositeRatingFcRate = c.FcRateRating,
                CompositeRankFcRate = fcRateRanks[c.AccountId],
                CompositeRatingTotalScore = c.TotalScoreRating,
                CompositeRankTotalScore = totalScoreRanks[c.AccountId],
                CompositeRatingMaxScore = c.MaxScoreRating,
                CompositeRankMaxScore = maxScoreRanks[c.AccountId],
            });
        }

        return rankings;
    }

    private static double? LegacyGetInstrumentSkill(Dictionary<string, AccountMetrics> data, string instrument)
        => data.TryGetValue(instrument, out var v) ? v.AdjustedRating : null;

    private static Dictionary<string, int> LegacyRankBy(
        List<LegacyCompositeAccountData> composites,
        Func<LegacyCompositeAccountData, double> selector,
        bool ascending)
    {
        var indices = new int[composites.Count];
        for (int i = 0; i < indices.Length; i++) indices[i] = i;

        Array.Sort(indices, (a, b) =>
        {
            int cmp = ascending
                ? selector(composites[a]).CompareTo(selector(composites[b]))
                : selector(composites[b]).CompareTo(selector(composites[a]));
            if (cmp != 0) return cmp;
            cmp = composites[b].TotalSongsPlayed.CompareTo(composites[a].TotalSongsPlayed);
            if (cmp != 0) return cmp;
            cmp = composites[b].InstrumentsPlayed.CompareTo(composites[a].InstrumentsPlayed);
            if (cmp != 0) return cmp;
            return string.Compare(composites[a].AccountId, composites[b].AccountId, StringComparison.OrdinalIgnoreCase);
        });

        var ranks = new Dictionary<string, int>(indices.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < indices.Length; i++)
            ranks[composites[indices[i]].AccountId] = i + 1;
        return ranks;
    }

    private sealed record LegacyCompositeAccountData(
        string AccountId,
        double AdjustedRating,
        double WeightedRating,
        double FcRateRating,
        double TotalScoreRating,
        double MaxScoreRating,
        int InstrumentsPlayed,
        int TotalSongsPlayed,
        Dictionary<string, AccountMetrics> InstrumentData);
}
