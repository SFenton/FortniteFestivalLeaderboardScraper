using FSTService.Persistence;

namespace FSTService.Scraping;

/// <summary>
/// Loads the per-instrument ranking data shared by the composite, solo family
/// and combo phases of a rankings pass.
/// </summary>
/// <remarks>
/// About 7.8 million account-instrument rows stay resident for the whole pass,
/// so the loader sizes each dictionary to its row count (growth by doubling
/// left up to 70% unused slots) and gives every account one shared ID string
/// across instruments instead of one per row.
/// </remarks>
internal static class RankingDataLoader
{
    internal static Dictionary<string, Dictionary<string, RankingsCalculator.AccountMetrics>> LoadMetrics(
        IReadOnlyList<string> instruments,
        Func<string, IReadOnlyList<AccountRankingSummary>> loadSummaries,
        Action<string, IReadOnlyList<AccountRankingSummary>>? validate = null)
    {
        var result = new Dictionary<string, Dictionary<string, RankingsCalculator.AccountMetrics>>(
            StringComparer.OrdinalIgnoreCase);
        var accountIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var instrument in instruments)
        {
            var summaries = loadSummaries(instrument);
            validate?.Invoke(instrument, summaries);

            var rows = new Dictionary<string, RankingsCalculator.AccountMetrics>(
                summaries.Count,
                StringComparer.OrdinalIgnoreCase);
            foreach (var summary in summaries)
            {
                rows[Intern(accountIds, summary.AccountId)] = new RankingsCalculator.AccountMetrics(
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
            }

            result[instrument] = rows;
        }

        return result;
    }

    /// <summary>
    /// Loads the adjusted-rank rows composite rankings can read. See
    /// <see cref="CompositeRankingBuilder.IsSkillRankLookupKey"/>: only rows
    /// whose account ID is a skill instrument name can affect the output.
    /// </summary>
    internal static Dictionary<string, Dictionary<string, int>> LoadCompositeSkillRanks(
        IReadOnlyList<string> instruments,
        Func<string, IEnumerable<(string AccountId, double AdjustedSkillRating, int SongsPlayed, int AdjustedSkillRank)>> loadRanks)
    {
        var result = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var instrument in instruments)
        {
            var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (accountId, _, _, rank) in loadRanks(instrument))
            {
                if (CompositeRankingBuilder.IsSkillRankLookupKey(accountId))
                    ranks[accountId] = rank;
            }

            result[instrument] = ranks;
        }

        return result;
    }

    private static string Intern(HashSet<string> pool, string value)
    {
        if (pool.TryGetValue(value, out var existing))
            return existing;

        pool.Add(value);
        return value;
    }
}
