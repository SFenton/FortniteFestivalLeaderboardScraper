using FSTService.Persistence;

namespace FSTService.Api;

/// <summary>Verbatim live artifact builders shared with registered subject sync.</summary>
public static class SubjectArtifactResponses
{
    public static object? AccountRanking(GlobalLeaderboardPersistence persistence, IMetaDatabase metaDb, string instrument, string accountId, double? leeway = null)
    {
        var db = persistence.GetOrCreateInstrumentDb(instrument);
        var ranking = db.GetAccountRanking(accountId);
        if (ranking is null) return null;
        var totalRanked = db.GetRankedAccountCount();
        return new
        {
            ranking.AccountId, displayName = metaDb.GetDisplayName(accountId), ranking.Instrument,
            ranking.SongsPlayed, ranking.TotalChartedSongs, ranking.Coverage, ranking.RawSkillRating,
            ranking.AdjustedSkillRating, ranking.AdjustedSkillRank, ranking.WeightedRating, ranking.WeightedRank,
            ranking.FcRate, ranking.FcRateRank, ranking.TotalScore, ranking.TotalScoreRank, ranking.MaxScorePercent,
            ranking.MaxScorePercentRank, ranking.AvgAccuracy, ranking.FullComboCount, ranking.AvgStars, ranking.BestRank,
            ranking.AvgRank, ranking.RawMaxScorePercent, ranking.RawWeightedRating, ranking.ComputedAt,
            totalRankedAccounts = totalRanked, leeway,
        };
    }

    public static object RankHistory(GlobalLeaderboardPersistence persistence, string instrument, string accountId, int days = 30)
    {
        var db = persistence.GetOrCreateInstrumentDb(instrument);
        var history = db.GetRankHistory(accountId, days);
        return new { instrument, accountId, history };
    }

    public static object BandRankHistory(IMetaDatabase metaDb, string bandType, string teamKey, string? comboId, int days = 30)
    {
        var history = metaDb.GetBandRankHistory(bandType, teamKey, comboId, days);
        var freshness = metaDb.GetBandRankHistoryStatus(bandType, comboId);
        return new
        {
            bandType, teamKey, comboId, days, history, historyStatus = freshness.HistoryStatus,
            currentRankingsComputedAt = freshness.CurrentRankingsComputedAt, historyComputedThrough = freshness.HistoryComputedThrough,
            historyJobUpdatedAt = freshness.HistoryJobUpdatedAt, historyMessage = freshness.HistoryMessage,
        };
    }

    public static object? BandExtremes(IMetaDatabase metaDb, string bandType, string teamKey, string? comboId, int limit = 5, bool includeUnavailable = false)
    {
        var extremes = metaDb.GetBandSongPerformanceExtremes(bandType, teamKey, comboId, limit, BandSongPerformanceReadMode.Published);
        return extremes.IsAvailable || includeUnavailable ? BandExtremesPayload(bandType, teamKey, comboId, limit, extremes) : null;
    }

    public static object? BandSongRows(IMetaDatabase metaDb, string bandType, string teamKey, string? comboId, bool includeUnavailable = false)
    {
        var published = metaDb.GetPublishedBandSongPerformances(bandType, teamKey, comboId);
        return published.IsAvailable || includeUnavailable ? BandSongRowsPayload(bandType, teamKey, comboId, published) : null;
    }

    public static object BandExtremesPayload(string bandType, string teamKey, string? comboId, int limit, BandSongPerformanceExtremesResult extremes)
    {
        if (!extremes.IsAvailable) return new { bandType, teamKey, comboId, limit, best = Array.Empty<object>(), worst = Array.Empty<object>() };
        return new { bandType, teamKey, comboId, limit, extremes.Best, extremes.Worst };
    }
    public static object BandSongRowsPayload(string bandType, string teamKey, string? comboId, BandSongPerformancesResult published)
    {
        if (!published.IsAvailable) return new { bandType, teamKey, comboId, count = 0, entries = Array.Empty<object>() };
        return new { bandType, teamKey, comboId, count = published.Entries.Count, entries = published.Entries };
    }

    public static object? BandProfile(IMetaDatabase metaDb, GlobalLeaderboardPersistence persistence, string bandType, string teamKey,
        string? comboId, string rankBy = "adjusted", bool usePublishedSnapshot = false, bool requirePublicationUnfrozen = false)
    {
        var ranking = metaDb.GetBandTeamRanking(bandType, teamKey, comboId, usePublishedSnapshot: usePublishedSnapshot);
        if (ranking is null) return null;
        ranking.Configurations.AddRange(persistence.GetBandConfigurations(bandType, teamKey, requirePublicationUnfrozen));
        var names = metaDb.GetDisplayNames(ranking.TeamMembers);
        return new
        {
            ranking.BandId, bandType, comboId, rankBy, ranking.TeamKey,
            teamMembers = ranking.TeamMembers.Select(accountId => new { accountId, displayName = names.GetValueOrDefault(accountId) }).ToList(),
            members = ranking.Members.Select(member => new { member.AccountId, displayName = names.GetValueOrDefault(member.AccountId), member.Instruments }).ToList(),
            configurations = MapBandConfigurations(ranking), ranking.SongsPlayed, ranking.TotalChartedSongs, ranking.Coverage,
            ranking.RawSkillRating, ranking.AdjustedSkillRating, ranking.AdjustedSkillRank, ranking.WeightedRating, ranking.WeightedRank,
            ranking.FcRate, ranking.FcRateRank, ranking.TotalScore, ranking.TotalScoreRank, ranking.AvgAccuracy,
            ranking.FullComboCount, ranking.AvgStars, ranking.BestRank, ranking.AvgRank, ranking.RawWeightedRating,
            totalRankedTeams = ranking.TotalRankedTeams, ranking.ComputedAt,
        };
    }

    internal static List<object> MapBandConfigurations(BandTeamRankingDto ranking) => ranking.Configurations.Select(configuration => (object)new
    {
        configuration.RawInstrumentCombo, configuration.ComboId, configuration.Instruments, configuration.AssignmentKey,
        configuration.AppearanceCount, configuration.MemberInstruments,
    }).ToList();
}
