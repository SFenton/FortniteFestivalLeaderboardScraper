using System.Text.Json;
using FSTService.Persistence;

namespace FSTService.Sync.Offline.Format;

/// <summary>Versioned compact ranking payloads reconstructed with stat columns and directory rows.</summary>
public static class OfflineCompactRankingPayloads
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Round finite values to the wire precision and normalize non-finite values.</summary>
    public static double Number(double value) => double.IsFinite(value) ? Math.Round(value, 6, MidpointRounding.AwayFromZero) : 0;

    /// <summary>Serialize a compact ranking while preserving null omission.</summary>
    public static string Encode(object value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Encode an instrument ranking, omitting fields stored in stat columns or the directory.</summary>
    public static string Account(AccountRankingDto x) => Encode(new {
        v = 2, tcs = x.TotalChartedSongs, cov = Number(x.Coverage), rsr = Number(x.RawSkillRating), asr = Number(x.AdjustedSkillRating),
        ask = x.AdjustedSkillRank, wr = Number(x.WeightedRating), wrk = x.WeightedRank, fcr = Number(x.FcRate), fck = x.FcRateRank,
        tsk = x.TotalScoreRank, msp = Number(x.MaxScorePercent), msk = x.MaxScorePercentRank, aa = Number(x.AvgAccuracy),
        @as = Number(x.AvgStars), br = x.BestRank, ar = Number(x.AvgRank), rmp = x.RawMaxScorePercent is { } rmp ? Number(rmp) : (double?)null,
        rwr = x.RawWeightedRating is { } rwr ? Number(rwr) : (double?)null
    });

    /// <summary>Encode the cross-instrument ranking and preserve its independent composite rank.</summary>
    public static string Composite(CompositeRankingDto x) => Encode(new {
        v = 2, ip = x.InstrumentsPlayed, cr = Number(x.CompositeRating), crk = x.CompositeRank,
        g_s = Optional(x.GuitarAdjustedSkill), g_r = x.GuitarSkillRank, b_s = Optional(x.BassAdjustedSkill), b_r = x.BassSkillRank,
        d_s = Optional(x.DrumsAdjustedSkill), d_r = x.DrumsSkillRank, v_s = Optional(x.VocalsAdjustedSkill), v_r = x.VocalsSkillRank,
        pg_s = Optional(x.ProGuitarAdjustedSkill), pg_r = x.ProGuitarSkillRank, pb_s = Optional(x.ProBassAdjustedSkill), pb_r = x.ProBassSkillRank,
        pv_s = Optional(x.ProVocalsAdjustedSkill), pv_r = x.ProVocalsSkillRank, pc_s = Optional(x.ProCymbalsAdjustedSkill), pc_r = x.ProCymbalsSkillRank,
        pd_s = Optional(x.ProDrumsAdjustedSkill), pd_r = x.ProDrumsSkillRank, cw_s = Optional(x.CompositeRatingWeighted), cw_r = x.CompositeRankWeighted,
        cf_s = Optional(x.CompositeRatingFcRate), cf_r = x.CompositeRankFcRate, ct_s = Optional(x.CompositeRatingTotalScore), ct_r = x.CompositeRankTotalScore,
        cm_s = Optional(x.CompositeRatingMaxScore), cm_r = x.CompositeRankMaxScore
    });

    /// <summary>Encode a fixed solo-family ranking.</summary>
    public static string Family(SoloFamilyRankingDto x) => Encode(new {
        v = 2, tcs = x.TotalChartedSongs, cov = Number(x.Coverage), rsr = Number(x.RawSkillRating), asr = Number(x.AdjustedSkillRating),
        ask = x.AdjustedSkillRank, wr = Number(x.WeightedRating), wrk = x.WeightedRank, fcr = Number(x.FcRate), fck = x.FcRateRank,
        tsk = x.TotalScoreRank, msp = Number(x.MaxScorePercent), msk = x.MaxScorePercentRank,
        rmp = Optional(x.RawMaxScorePercent), rwr = Optional(x.RawWeightedRating)
    });

    /// <summary>Encode a combo ranking, including the combined charted song total across its instruments.</summary>
    public static string Combo(ComboLeaderboardEntry x, int totalChartedSongs = 0) => Encode(new {
        v = 2, tcs = totalChartedSongs, ar = Number(x.AdjustedRating), wr = Number(x.WeightedRating), fcr = Number(x.FcRate), msp = Number(x.MaxScorePercent)
    });

    /// <summary>Encode a band team ranking, omitting directory and stat-column values.</summary>
    public static string Band(BandTeamRankingDto x) => Encode(new {
        v = 2, tcs = x.TotalChartedSongs, cov = Number(x.Coverage), rsr = Number(x.RawSkillRating), asr = Number(x.AdjustedSkillRating),
        ask = x.AdjustedSkillRank, wr = Number(x.WeightedRating), wrk = x.WeightedRank, fcr = Number(x.FcRate), fck = x.FcRateRank,
        tsk = x.TotalScoreRank, aa = Number(x.AvgAccuracy), @as = Number(x.AvgStars), br = x.BestRank, ar = Number(x.AvgRank),
        rwr = Optional(x.RawWeightedRating)
    });

    private static double? Optional(double? value) => value is { } number ? Number(number) : null;
}
