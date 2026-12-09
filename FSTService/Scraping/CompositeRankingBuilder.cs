using System.Collections;
using FSTService.Persistence;

namespace FSTService.Scraping;

/// <summary>
/// Builds cross-instrument composite rankings with compact per-account state.
/// </summary>
/// <remarks>
/// At production scale (about 5 million accounts and 7.8 million
/// account-instrument rows) the previous implementation kept a per-account
/// dictionary of instrument metrics, one record per account, five
/// account-keyed rank dictionaries and five million materialized DTOs. That
/// added about 5.6 GB on top of the shared ranking data and exhausted the
/// worker's GC heap limit. This builder keeps one 56-byte struct per account
/// and five <see cref="int"/> rank arrays, and returns a list view that creates
/// each <see cref="CompositeRankingDto"/> on demand, so persistence streams
/// rows instead of holding them all.
/// Results are identical to the previous implementation: sums accumulate in
/// the same instrument order, ranks use the same total-order comparison, and
/// rows keep first-seen account order.
/// </remarks>
internal static class CompositeRankingBuilder
{
    /// <summary>Instrument names read for the per-instrument DTO columns.</summary>
    internal static readonly string[] SkillInstruments =
    [
        "Solo_Guitar",
        "Solo_Bass",
        "Solo_Drums",
        "Solo_Vocals",
        "Solo_PeripheralGuitar",
        "Solo_PeripheralBass",
        "Solo_PeripheralVocals",
        "Solo_PeripheralCymbals",
        "Solo_PeripheralDrums",
    ];

    private const int AdjustedMetric = 0;
    private const int WeightedMetric = 1;
    private const int FcRateMetric = 2;
    private const int TotalScoreMetric = 3;
    private const int MaxScoreMetric = 4;

    /// <summary>
    /// True when <paramref name="accountId"/> can be returned by a
    /// per-instrument skill-rank lookup.
    /// </summary>
    /// <remarks>
    /// Skill ranks have always been read as
    /// <c>ranks[accountId]?[instrumentName]</c> although the maps are keyed
    /// <c>instrument → accountId → rank</c>. Only rank rows whose account ID is
    /// one of <see cref="SkillInstruments"/> can therefore reach the output, so
    /// loaders keep just those rows. Production has none, so every skill rank
    /// column is null. Fixing that lookup is a separate output change.
    /// </remarks>
    internal static bool IsSkillRankLookupKey(string accountId)
    {
        foreach (var instrument in SkillInstruments)
        {
            if (string.Equals(accountId, instrument, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Computes composite rankings. The returned list reads
    /// <paramref name="perInstrument"/> and <paramref name="perInstrumentAdjustedRanks"/>
    /// when rows are enumerated, so callers must not mutate them while using it.
    /// </summary>
    internal static IReadOnlyList<CompositeRankingDto> Build(
        IReadOnlyList<string> instruments,
        Dictionary<string, Dictionary<string, RankingsCalculator.AccountMetrics>> perInstrument,
        Dictionary<string, Dictionary<string, int>> perInstrumentAdjustedRanks)
    {
        ArgumentNullException.ThrowIfNull(instruments);
        ArgumentNullException.ThrowIfNull(perInstrument);
        ArgumentNullException.ThrowIfNull(perInstrumentAdjustedRanks);

        var sources = ResolveSources(instruments, perInstrument);

        long rowCount = 0;
        foreach (var (_, rows) in sources)
            rowCount += rows.Count;

        // Index accounts in first-seen order, as the per-account dictionary did.
        var accountIndex = new Dictionary<string, int>(
            (int)Math.Min(rowCount, Array.MaxLength),
            StringComparer.OrdinalIgnoreCase);
        foreach (var (_, rows) in sources)
        {
            foreach (var accountId in rows.Keys)
                accountIndex.TryAdd(accountId, accountIndex.Count);
        }

        var entries = new CompositeEntry[accountIndex.Count];
        foreach (var (accountId, index) in accountIndex)
            entries[index].AccountId = accountId;

        // Accumulate per account in instrument order, exactly as the previous
        // per-account instrument dictionaries were summed.
        foreach (var (_, rows) in sources)
        {
            foreach (var (accountId, metrics) in rows)
            {
                ref var entry = ref entries[accountIndex[accountId]];
                entry.AdjustedRating += metrics.AdjustedRating * metrics.SongsPlayed;
                entry.WeightedRating += metrics.WeightedRating * metrics.SongsPlayed;
                entry.FcRate += metrics.FcRate * metrics.SongsPlayed;
                entry.TotalScore += metrics.TotalScore;
                entry.MaxScore += metrics.MaxScorePercent * metrics.SongsPlayed;
                entry.TotalSongsPlayed += metrics.SongsPlayed;
                entry.InstrumentsPlayed++;
            }
        }

        accountIndex = null;

        // Drop accounts without played songs and turn sums into averages.
        var count = 0;
        for (var i = 0; i < entries.Length; i++)
        {
            ref var entry = ref entries[i];
            if (entry.TotalSongsPlayed == 0)
                continue;

            entry.AdjustedRating /= entry.TotalSongsPlayed;
            entry.WeightedRating /= entry.TotalSongsPlayed;
            entry.FcRate /= entry.TotalSongsPlayed;
            entry.MaxScore /= entry.TotalSongsPlayed;
            entries[count++] = entry;
        }

        // Adjusted and weighted rank ascending (lower is better); FC rate,
        // total score and max score rank descending.
        var order = new int[count];
        var ranks = new int[5][];
        ranks[AdjustedMetric] = RankBy(entries, order, AdjustedMetric, ascending: true);
        ranks[WeightedMetric] = RankBy(entries, order, WeightedMetric, ascending: true);
        ranks[FcRateMetric] = RankBy(entries, order, FcRateMetric, ascending: false);
        ranks[TotalScoreMetric] = RankBy(entries, order, TotalScoreMetric, ascending: false);
        ranks[MaxScoreMetric] = RankBy(entries, order, MaxScoreMetric, ascending: false);

        var skillRows = new Dictionary<string, RankingsCalculator.AccountMetrics>?[SkillInstruments.Length];
        for (var i = 0; i < SkillInstruments.Length; i++)
        {
            foreach (var (instrument, rows) in sources)
            {
                if (string.Equals(instrument, SkillInstruments[i], StringComparison.OrdinalIgnoreCase))
                {
                    skillRows[i] = rows;
                    break;
                }
            }
        }

        return new CompositeRankingList(entries, count, ranks, skillRows, perInstrumentAdjustedRanks);
    }

    /// <summary>
    /// Distinct instruments in first-occurrence order, with rows keyed
    /// case-insensitively as the per-account instrument dictionaries were.
    /// </summary>
    private static List<(string Instrument, Dictionary<string, RankingsCalculator.AccountMetrics> Rows)> ResolveSources(
        IReadOnlyList<string> instruments,
        Dictionary<string, Dictionary<string, RankingsCalculator.AccountMetrics>> perInstrument)
    {
        var sources = new List<(string Instrument, Dictionary<string, RankingsCalculator.AccountMetrics> Rows)>(instruments.Count);
        var original = new Dictionary<string, Dictionary<string, RankingsCalculator.AccountMetrics>>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var instrument in instruments)
        {
            if (!perInstrument.TryGetValue(instrument, out var rows))
                continue;

            if (original.TryGetValue(instrument, out var first))
            {
                // Repeating the same data is a no-op. Case variants that resolve
                // to different data would merge per account in an order that
                // compact state cannot reproduce.
                if (!ReferenceEquals(first, rows))
                {
                    throw new ArgumentException(
                        $"Instrument '{instrument}' is listed more than once with different ranking data.",
                        nameof(instruments));
                }

                continue;
            }

            original.Add(instrument, rows);
            if (!rows.Comparer.Equals(StringComparer.OrdinalIgnoreCase))
            {
                // Case-variant account keys collapse to one entry: first key, last value.
                var normalized = new Dictionary<string, RankingsCalculator.AccountMetrics>(
                    rows.Count,
                    StringComparer.OrdinalIgnoreCase);
                foreach (var (accountId, metrics) in rows)
                    normalized[accountId] = metrics;
                rows = normalized;
            }

            sources.Add((instrument, rows));
        }

        return sources;
    }

    private static int[] RankBy(CompositeEntry[] entries, int[] order, int metric, bool ascending)
    {
        for (var i = 0; i < order.Length; i++)
            order[i] = i;

        Array.Sort(order, (a, b) =>
        {
            ref readonly var left = ref entries[a];
            ref readonly var right = ref entries[b];
            var cmp = ascending
                ? left.Metric(metric).CompareTo(right.Metric(metric))
                : right.Metric(metric).CompareTo(left.Metric(metric));
            if (cmp != 0) return cmp;
            cmp = right.TotalSongsPlayed.CompareTo(left.TotalSongsPlayed);
            if (cmp != 0) return cmp;
            cmp = right.InstrumentsPlayed.CompareTo(left.InstrumentsPlayed);
            if (cmp != 0) return cmp;
            return string.Compare(left.AccountId, right.AccountId, StringComparison.OrdinalIgnoreCase);
        });

        var ranks = new int[order.Length];
        for (var position = 0; position < order.Length; position++)
            ranks[order[position]] = position + 1;
        return ranks;
    }

    private struct CompositeEntry
    {
        public string AccountId;
        public double AdjustedRating;
        public double WeightedRating;
        public double FcRate;
        public double TotalScore;
        public double MaxScore;
        public int InstrumentsPlayed;
        public int TotalSongsPlayed;

        public readonly double Metric(int metric) => metric switch
        {
            AdjustedMetric => AdjustedRating,
            WeightedMetric => WeightedRating,
            FcRateMetric => FcRate,
            TotalScoreMetric => TotalScore,
            _ => MaxScore,
        };
    }

    private sealed class CompositeRankingList(
        CompositeEntry[] entries,
        int count,
        int[][] ranks,
        Dictionary<string, RankingsCalculator.AccountMetrics>?[] skillRows,
        Dictionary<string, Dictionary<string, int>> adjustedRanks)
        : IReadOnlyList<CompositeRankingDto>
    {
        public int Count => count;

        public CompositeRankingDto this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfNegative(index);
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, count);
                return Create(entries[index], index);
            }
        }

        public IEnumerator<CompositeRankingDto> GetEnumerator()
        {
            for (var i = 0; i < count; i++)
                yield return Create(entries[i], i);
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private CompositeRankingDto Create(in CompositeEntry entry, int index)
        {
            var accountId = entry.AccountId;
            var rankDict = adjustedRanks.GetValueOrDefault(accountId);
            return new CompositeRankingDto
            {
                AccountId = accountId,
                InstrumentsPlayed = entry.InstrumentsPlayed,
                TotalSongsPlayed = entry.TotalSongsPlayed,
                CompositeRating = entry.AdjustedRating,
                CompositeRank = ranks[AdjustedMetric][index],
                GuitarAdjustedSkill = Skill(0, accountId),
                GuitarSkillRank = rankDict?.GetValueOrDefault(SkillInstruments[0]),
                BassAdjustedSkill = Skill(1, accountId),
                BassSkillRank = rankDict?.GetValueOrDefault(SkillInstruments[1]),
                DrumsAdjustedSkill = Skill(2, accountId),
                DrumsSkillRank = rankDict?.GetValueOrDefault(SkillInstruments[2]),
                VocalsAdjustedSkill = Skill(3, accountId),
                VocalsSkillRank = rankDict?.GetValueOrDefault(SkillInstruments[3]),
                ProGuitarAdjustedSkill = Skill(4, accountId),
                ProGuitarSkillRank = rankDict?.GetValueOrDefault(SkillInstruments[4]),
                ProBassAdjustedSkill = Skill(5, accountId),
                ProBassSkillRank = rankDict?.GetValueOrDefault(SkillInstruments[5]),
                ProVocalsAdjustedSkill = Skill(6, accountId),
                ProVocalsSkillRank = rankDict?.GetValueOrDefault(SkillInstruments[6]),
                ProCymbalsAdjustedSkill = Skill(7, accountId),
                ProCymbalsSkillRank = rankDict?.GetValueOrDefault(SkillInstruments[7]),
                ProDrumsAdjustedSkill = Skill(8, accountId),
                ProDrumsSkillRank = rankDict?.GetValueOrDefault(SkillInstruments[8]),
                CompositeRatingWeighted = entry.WeightedRating,
                CompositeRankWeighted = ranks[WeightedMetric][index],
                CompositeRatingFcRate = entry.FcRate,
                CompositeRankFcRate = ranks[FcRateMetric][index],
                CompositeRatingTotalScore = entry.TotalScore,
                CompositeRankTotalScore = ranks[TotalScoreMetric][index],
                CompositeRatingMaxScore = entry.MaxScore,
                CompositeRankMaxScore = ranks[MaxScoreMetric][index],
            };
        }

        private double? Skill(int skillInstrument, string accountId)
            => skillRows[skillInstrument] is { } rows && rows.TryGetValue(accountId, out var metrics)
                ? metrics.AdjustedRating
                : null;
    }
}
