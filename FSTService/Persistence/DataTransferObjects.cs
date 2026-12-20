using System.Text.Json.Serialization;

namespace FSTService.Persistence;

/// <summary>
/// DTO for a single leaderboard entry returned by the API.
/// </summary>
public sealed class LeaderboardEntryDto
{
    internal bool? OfflineAccuracyKnown { get; init; }
    internal bool? OfflineFullCombo { get; init; }
    internal int? OfflineStars { get; init; }
    internal int? OfflineSeason { get; init; }
    internal int? OfflineDifficulty { get; init; }
    internal double? OfflinePercentile { get; init; }
    public string AccountId { get; init; } = "";
    public string? DisplayName { get; init; }
    public int Score { get; init; }
    public int Rank { get; init; }
    public int Accuracy { get; init; }
    public bool IsFullCombo { get; init; }
    public int Stars { get; init; }
    public int Season { get; init; }
    /// <summary>Epic difficulty level: 0 = Easy, 1 = Medium, 2 = Hard, 3 = Expert.</summary>
    public int Difficulty { get; init; }
    public double Percentile { get; init; }
    /// <summary>ISO 8601 timestamp when the session ended (from Epic API). Null for legacy data.</summary>
    public string? EndTime { get; init; }
    /// <summary>Real rank from Epic API (backfill/lookup). 0 = not set.</summary>
    public int ApiRank { get; init; }
    /// <summary>Origin: "scrape", "backfill", or "neighbor".</summary>
    public string Source { get; init; } = "scrape";
}

/// <summary>
/// DTO for a player's score on one song/instrument, used in player profile responses.
/// </summary>
public sealed class PlayerScoreDto
{
    public string SongId { get; init; } = "";
    public string Instrument { get; init; } = "";
    public int Score { get; init; }
    public int Accuracy { get; init; }
    public bool IsFullCombo { get; init; }
    public int Stars { get; init; }
    public int Season { get; init; }
    /// <summary>Epic difficulty level: 0 = Easy, 1 = Medium, 2 = Hard, 3 = Expert.</summary>
    public int Difficulty { get; init; }
    public double Percentile { get; init; }
    /// <summary>All-time rank from Epic API (0 = not yet enriched).</summary>
    public int Rank { get; init; }
    /// <summary>Real rank from Epic API (backfill/lookup). 0 = not set.</summary>
    public int ApiRank { get; init; }
    /// <summary>ISO 8601 timestamp when the session ended (from Epic API). Null for legacy data.</summary>
    public string? EndTime { get; init; }
}

/// <summary>
/// Best valid score from ScoreHistory for a player whose leaderboard entry exceeds the max-score threshold.
/// </summary>
public sealed class ValidScoreFallback
{
    public int Score { get; init; }
    public int? Accuracy { get; init; }
    public bool? IsFullCombo { get; init; }
    public int? Stars { get; init; }
    public int? Rank { get; init; }
}

/// <summary>
/// DTO for a score history entry.
/// </summary>
public sealed class ScoreHistoryEntry
{
    public string SongId { get; init; } = "";
    public string Instrument { get; init; } = "";
    public int? OldScore { get; init; }
    public int NewScore { get; init; }
    public int? OldRank { get; init; }
    public int NewRank { get; init; }
    /// <summary>Accuracy percentage at the time of this score (snapshot).</summary>
    public int? Accuracy { get; init; }
    /// <summary>Whether a full combo was achieved (snapshot).</summary>
    public bool? IsFullCombo { get; init; }
    /// <summary>Star rating achieved (snapshot — difficulty level).</summary>
    public int? Stars { get; init; }
    /// <summary>Epic difficulty level at the time of this score: 0 = Easy, 1 = Medium, 2 = Hard, 3 = Expert.</summary>
    public int? Difficulty { get; init; }
    /// <summary>Percentile ranking at the time of this score (snapshot).</summary>
    public double? Percentile { get; init; }
    /// <summary>Season in which this score was set (snapshot).</summary>
    public int? Season { get; init; }
    /// <summary>ISO 8601 timestamp when the session ended (from Epic API). Null for legacy or live-detected entries.</summary>
    public string? ScoreAchievedAt { get; init; }
    /// <summary>Player's rank on the seasonal leaderboard at the time of this score. Populated for history-reconstructed entries.</summary>
    public int? SeasonRank { get; init; }
    /// <summary>Player's rank on the all-time leaderboard at the time of this score. Populated for live-detected and backfill entries.</summary>
    public int? AllTimeRank { get; init; }
    public string ChangedAt { get; init; } = "";
}

/// <summary>
/// DTO for backfill tracking status.
/// </summary>
public sealed class BackfillStatusInfo
{
    public string AccountId { get; init; } = "";
    public string Status { get; init; } = "pending";
    public int SongsChecked { get; init; }
    public int EntriesFound { get; init; }
    public int TotalSongsToCheck { get; init; }
    public string? StartedAt { get; init; }
    public string? CompletedAt { get; init; }
    public string? LastResumedAt { get; init; }
    public string? ErrorMessage { get; init; }
    public bool RankingsPending { get; init; }
    public string? DeferredReason { get; init; }
}

public sealed record RegistrationDrainStatusInfo(
    int RunnableBackfills,
    int RepairableHistory,
    int MissingBackfills,
    int TerminalBackfillErrors,
    int InvalidBackfills,
    int InvalidHistory)
{
    public bool HasTerminalBlocker =>
        MissingBackfills > 0
        || TerminalBackfillErrors > 0
        || InvalidBackfills > 0
        || InvalidHistory > 0;
}

/// <summary>
/// User-facing song-level progress for a backfill whose stored counters are song/instrument pairs.
/// </summary>
public sealed class BackfillSongProgressInfo
{
    public int SongsChecked { get; init; }
    public int TotalSongs { get; init; }
}

public sealed record RegistrationAdmissionResetResult(
    int RemovedNegativeBackfillPairChecks,
    int RequeuedBackfillAccountCount,
    int RemovedHistoryPairChecks,
    int RequeuedHistoryAccountCount);

/// <summary>
/// DTO for history reconstruction tracking status.
/// </summary>
public sealed class HistoryReconStatusInfo
{
    public string AccountId { get; init; } = "";
    public string Status { get; init; } = "pending";
    public int SongsProcessed { get; init; }
    public int TotalSongsToProcess { get; init; }
    public int SeasonsQueried { get; init; }
    public int HistoryEntriesFound { get; init; }
    public string? StartedAt { get; init; }
    public string? CompletedAt { get; init; }
    public string? ErrorMessage { get; init; }
    public int ReconstructionVersion { get; init; }
    public string WindowFingerprint { get; init; } = "";
    public long AdmissionRevision { get; init; }
}

public sealed record FirstSeenSeasonInfo(
    int? FirstSeenSeason,
    int EstimatedSeason,
    int? CalculationVersion,
    string WindowFingerprint,
    int MaxSeason);

public sealed record HistoryReconProgressWrite(
    string SongId,
    string Instrument);

/// <summary>
/// DTO for registered-band targeted lookup status.
/// </summary>
public sealed class RegisteredBandProcessingStatusInfo
{
    public string SourceId { get; init; } = "";
    public string BandType { get; init; } = "";
    public string TeamKey { get; init; } = "";
    public string Status { get; init; } = "pending";
    public int LookupsChecked { get; init; }
    public int EntriesFound { get; init; }
    public int TotalLookupsToCheck { get; init; }
    public string? StartedAt { get; init; }
    public string? CompletedAt { get; init; }
    public string? LastResumedAt { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record RegisteredBandLookupProgressInfo(
    string SongId,
    string Scope,
    int Season,
    bool EntryFound,
    string WindowId);

public sealed record RegisteredPlayerBandDiscoveryProgressInfo(
    string SongId,
    string BandType,
    string Scope,
    int Season,
    bool EntryFound,
    string WindowId);

/// <summary>
/// DTO for a discovered season window.
/// </summary>
public sealed class SeasonWindowInfo
{
    public int SeasonNumber { get; init; }
    public string EventId { get; init; } = "";
    public string WindowId { get; init; } = "";
    public string DiscoveredAt { get; init; } = "";
    public string SourceKind { get; init; } = "legacy";
    public bool IsFreshAuthoritative { get; init; }
}

/// <summary>
/// DTO for pre-computed player statistics (one per instrument, plus an "Overall" row).
/// </summary>
public sealed class PlayerStatsDto
{
    public string AccountId { get; init; } = "";
    public string Instrument { get; init; } = "";
    public int SongsPlayed { get; init; }
    public int FullComboCount { get; init; }
    public int GoldStarCount { get; init; }
    public double AvgAccuracy { get; init; }
    public int BestRank { get; init; }
    public string? BestRankSongId { get; init; }
    public long TotalScore { get; init; }
    /// <summary>JSON-encoded percentile distribution, e.g. {"1":5,"5":12,...}</summary>
    public string? PercentileDist { get; init; }
    /// <summary>Average percentile across songs played, e.g. "Top 3%".</summary>
    public string? AvgPercentile { get; init; }
    /// <summary>Overall percentile (unplayed songs count as 100%), e.g. "Top 15%".</summary>
    public string? OverallPercentile { get; init; }
}

/// <summary>
/// A single leeway breakpoint tier with fully precomputed statistics.
/// Each tier represents a complete stats snapshot at a specific leeway threshold.
/// The frontend picks the matching tier: <c>tiers.findLast(t =&gt; t.MinLeeway == null || t.MinLeeway &lt;= userLeeway)</c>.
/// </summary>
public sealed class PlayerStatsTier
{
    /// <summary>
    /// Minimum leeway percentage required for this tier's score set to be active.
    /// Null means the base tier (only scores at or below CHOpt max).
    /// </summary>
    [JsonPropertyName("ml")] public double? MinLeeway { get; set; }

    // ── Score-dependent aggregates ────────────────────────────
    [JsonPropertyName("sp")] public int SongsPlayed { get; set; }
    [JsonPropertyName("otc")] public int OverThresholdCount { get; set; }
    [JsonPropertyName("fcc")] public int FcCount { get; set; }
    [JsonPropertyName("fcp")] public double FcPercent { get; set; }
    [JsonPropertyName("s6")] public int GoldStarCount { get; set; }
    [JsonPropertyName("s5")] public int FiveStarCount { get; set; }
    [JsonPropertyName("s4")] public int FourStarCount { get; set; }
    [JsonPropertyName("s3")] public int ThreeStarCount { get; set; }
    [JsonPropertyName("s2")] public int TwoStarCount { get; set; }
    [JsonPropertyName("s1")] public int OneStarCount { get; set; }
    /// <summary>Average accuracy ÷1000 (0–1000 where 1000 = 100%). Client divides by 10 for display.</summary>
    [JsonPropertyName("aa")] public int AvgAccuracy { get; set; }
    /// <summary>Best accuracy ÷1000 (0–1000 where 1000 = 100%).</summary>
    [JsonPropertyName("ba")] public int BestAccuracy { get; set; }
    [JsonPropertyName("ast")] public double AverageStars { get; set; }
    [JsonPropertyName("as")] public double AvgScore { get; set; }
    [JsonPropertyName("tsc")] public long TotalScore { get; set; }
    [JsonPropertyName("cp")] public double CompletionPercent { get; set; }

    // ── Rank-dependent aggregates ─────────────────────────────
    [JsonPropertyName("br")] public int BestRank { get; set; }
    [JsonPropertyName("brs")] public string? BestRankSongId { get; set; }
    /// <summary>Percentile distribution as a 17-element int array matching bucket order [1,2,3,4,5,10,15,20,25,30,40,50,60,70,80,90,100].</summary>
    [JsonPropertyName("pd")] public int[]? PercentileDist { get; set; }
    /// <summary>Index into PercentileBuckets array, or null. Client expands to "Top N%".</summary>
    [JsonPropertyName("ap")] public int? AvgPercentile { get; set; }
    /// <summary>Index into PercentileBuckets array, or null. Client expands to "Top N%".</summary>
    [JsonPropertyName("op")] public int? OverallPercentile { get; set; }
    /// <summary>Top 5 songs grouped by percentile: [{p:0,s:["id1","id2"]}]. Null means inherit from previous tier.</summary>
    [JsonPropertyName("ts")] public string? TopSongs { get; set; }
    /// <summary>Bottom 5 songs grouped by percentile: [{p:0,s:["id1","id2"]}]. Null means inherit from previous tier.</summary>
    [JsonPropertyName("bs")] public string? BottomSongs { get; set; }

    // ── Overall-only field ────────────────────────────────────
    /// <summary>Instrument hex code of the best rank (only set on the "Overall" instrument row).</summary>
    [JsonPropertyName("bri")] public string? BestRankInstrument { get; set; }
}

/// <summary>
/// Stored per (account_id, instrument): the JSONB-serialized array of <see cref="PlayerStatsTier"/>.
/// </summary>
public sealed class PlayerStatsTiersRow
{
    public string AccountId { get; init; } = "";
    public string Instrument { get; init; } = "";
    /// <summary>JSON-serialized array of <see cref="PlayerStatsTier"/> ordered by MinLeeway ascending (null first).</summary>
    public string TiersJson { get; init; } = "[]";
    public string UpdatedAt { get; init; } = "";
}

/// <summary>
/// Grouped player band summaries embedded in the player stats response.
/// </summary>
public sealed class PlayerBandsDto
{
    public PlayerBandGroupDto All { get; init; } = new();
    public PlayerBandGroupDto Duos { get; init; } = new();
    public PlayerBandGroupDto Trios { get; init; } = new();
    public PlayerBandGroupDto Quads { get; init; } = new();
}

/// <summary>
/// Dedicated response for one player's bands within a single band type.
/// </summary>
public sealed class PlayerBandTypeResponseDto
{
    public string AccountId { get; init; } = "";
    public string BandType { get; init; } = "";
    public string? ComboId { get; init; }
    public int TotalCount { get; init; }
    public List<PlayerBandEntryDto> Entries { get; init; } = [];
}

/// <summary>
/// Flat response for one player's bands list, optionally filtered to a specific group.
/// </summary>
public sealed class PlayerBandListResponseDto
{
    public string AccountId { get; init; } = "";
    public string Group { get; init; } = "all";
    public int TotalCount { get; init; }
    public List<PlayerBandEntryDto> Entries { get; init; } = [];
}

/// <summary>
/// One grouped band section (all/duos/trios/quads) with total count and preview entries.
/// </summary>
public sealed class PlayerBandGroupDto
{
    public int TotalCount { get; init; }
    public List<PlayerBandEntryDto> Entries { get; init; } = [];
}

/// <summary>
/// A unique player band, deduped by team members.
/// </summary>
public sealed class PlayerBandEntryDto
{
    public string BandId { get; init; } = "";
    public string TeamKey { get; init; } = "";
    public string BandType { get; init; } = "";
    public int AppearanceCount { get; init; }
    public List<PlayerBandMemberDto> Members { get; init; } = [];
}

/// <summary>
/// One member within a player band, including instruments and optional score-event stats.
/// </summary>
public sealed class PlayerBandMemberDto
{
    public string AccountId { get; init; } = "";
    public string? DisplayName { get; init; }
    public List<string> Instruments { get; init; } = [];
    public int? Score { get; init; }
    public int? Accuracy { get; init; }
    public bool? IsFullCombo { get; init; }
    public int? Stars { get; init; }
    /// <summary>Epic difficulty level: 0 = Easy, 1 = Medium, 2 = Hard, 3 = Expert.</summary>
    public int? Difficulty { get; init; }
    public int? Season { get; init; }
}

/// <summary>
/// One band score on a song-scoped band leaderboard.
/// </summary>
public sealed class SongBandLeaderboardEntryDto
{
    internal bool? OfflineAccuracyKnown { get; init; }
    internal bool? OfflineFullCombo { get; init; }
    internal int? OfflineStars { get; init; }
    internal int? OfflineSeason { get; init; }
    internal int? OfflineDifficulty { get; init; }
    internal double? OfflinePercentile { get; init; }
    public string BandId { get; init; } = "";
    public string BandType { get; init; } = "";
    public string TeamKey { get; init; } = "";
    public string? ComboId { get; init; }
    public List<PlayerBandMemberDto> Members { get; init; } = [];
    public int Score { get; init; }
    public int Rank { get; init; }
    public int Accuracy { get; init; }
    public bool IsFullCombo { get; init; }
    public int Stars { get; init; }
    public int Season { get; init; }
    /// <summary>Epic difficulty level: 0 = Easy, 1 = Medium, 2 = Hard, 3 = Expert.</summary>
    public int Difficulty { get; init; }
    public double Percentile { get; init; }
    public string? EndTime { get; init; }
}

/// <summary>
/// Band detail payload returned for a stable band id.
/// </summary>
public sealed class BandDetailDto
{
    public PlayerBandEntryDto Band { get; init; } = new();
    public BandTeamRankingDto? Ranking { get; init; }
    public List<BandConfigurationDto> Configurations { get; init; } = [];
}

public sealed class BandConfigurationDto
{
    public string RawInstrumentCombo { get; init; } = "";
    public string ComboId { get; init; } = "";
    public List<string> Instruments { get; init; } = [];
    public string AssignmentKey { get; init; } = "";
    public int AppearanceCount { get; init; }
    public Dictionary<string, string> MemberInstruments { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Search response for free-text or explicit-account band lookup.
/// </summary>
public sealed class BandSearchResponseDto
{
    public string Query { get; init; } = "";
    public string NormalizedQuery { get; init; } = "";
    public string? BandType { get; init; }
    public string? ComboId { get; init; }
    public string RankBy { get; init; } = "appearance";
    public int Page { get; init; }
    public int PageSize { get; init; }
    public int TotalCount { get; init; }
    public bool IsAmbiguous { get; init; }
    public bool NeedsDisambiguation { get; init; }
    public List<BandSearchInterpretationDto> Interpretations { get; init; } = [];
    public List<BandSearchResultDto> Results { get; init; } = [];
}

/// <summary>
/// One plausible parsing of a band-search query.
/// </summary>
public sealed class BandSearchInterpretationDto
{
    public int Id { get; init; }
    public double Score { get; init; }
    public bool IsExplicit { get; init; }
    public int MatchCount { get; init; }
    public List<BandSearchTermDto> Terms { get; init; } = [];
}

/// <summary>
/// One username term within a parsed band-search interpretation.
/// </summary>
public sealed class BandSearchTermDto
{
    public string Text { get; init; } = "";
    public string MatchKind { get; init; } = "contains";
    public List<BandSearchCandidateDto> Candidates { get; init; } = [];
}

/// <summary>
/// One account candidate matched by a band-search username term.
/// </summary>
public sealed class BandSearchCandidateDto
{
    public string AccountId { get; init; } = "";
    public string? DisplayName { get; init; }
}

/// <summary>
/// One band returned by band search, with parsing provenance.
/// </summary>
public sealed class BandSearchResultDto
{
    public string BandId { get; init; } = "";
    public string TeamKey { get; init; } = "";
    public string BandType { get; init; } = "";
    public int AppearanceCount { get; init; }
    public List<PlayerBandMemberDto> Members { get; init; } = [];
    public BandTeamRankingDto? Ranking { get; init; }
    public List<int> MatchedInterpretationIds { get; init; } = [];
    public List<string> MatchedAccountIds { get; init; } = [];
}

/// <summary>Song reference in top/bottom song lists within a stats tier.</summary>
public sealed class StatsSongRef
{
    public string SongId { get; set; } = "";
    public double Percentile { get; set; }
}

/// <summary>
/// DTO for batch-inserting score changes via <see cref="MetaDatabase.InsertScoreChanges"/>.
/// </summary>
public sealed class ScoreChangeRecord
{
    public required string SongId { get; init; }
    public required string Instrument { get; init; }
    public required string AccountId { get; init; }
    public int? OldScore { get; init; }
    public required int NewScore { get; init; }
    public int? OldRank { get; init; }
    public required int NewRank { get; init; }
    public int? Accuracy { get; init; }
    public bool? IsFullCombo { get; init; }
    public int? Stars { get; init; }
    public int? Difficulty { get; init; }
    public double? Percentile { get; init; }
    public int? Season { get; init; }
    public string? ScoreAchievedAt { get; init; }
    public int? SeasonRank { get; init; }
    public int? AllTimeRank { get; init; }
}

/// <summary>
/// DTO for rivals computation status tracking.
/// </summary>
public sealed class RivalsStatusInfo
{
    public string AccountId { get; init; } = "";
    public string Status { get; init; } = "pending";
    public int CombosComputed { get; init; }
    public int TotalCombosToCompute { get; init; }
    public int RivalsFound { get; init; }
    public int AlgorithmVersion { get; init; }
    public string? StartedAt { get; init; }
    public string? CompletedAt { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Row in the <c>UserRivals</c> table — a single rival for a user on a specific instrument combo.
/// </summary>
public sealed class UserRivalRow
{
    public string UserId { get; init; } = "";
    public string RivalAccountId { get; init; } = "";
    public string InstrumentCombo { get; init; } = "";
    public string Direction { get; init; } = "";
    public double RivalScore { get; init; }
    public double AvgSignedDelta { get; init; }
    public int SharedSongCount { get; init; }
    public int AheadCount { get; init; }
    public int BehindCount { get; init; }
    public string ComputedAt { get; init; } = "";
}

/// <summary>
/// Row in the <c>RivalSongSamples</c> table — a song comparison between user and rival.
/// </summary>
public sealed class RivalSongSampleRow
{
    public string UserId { get; init; } = "";
    public string RivalAccountId { get; init; } = "";
    public string Instrument { get; init; } = "";
    public string? UserInstrument { get; init; }
    public string? RivalInstrument { get; init; }
    public string SongId { get; init; } = "";
    public int UserRank { get; init; }
    public int RivalRank { get; init; }
    public int RankDelta { get; init; }
    public int? UserScore { get; init; }
    public int? RivalScore { get; init; }
}

/// <summary>
/// A dirty song/instrument pair that may require song-rivals selection refresh.
/// </summary>
public sealed class RivalDirtySongRow
{
    public string AccountId { get; init; } = "";
    public string Instrument { get; init; } = "";
    public string SongId { get; init; } = "";
    public string DirtyReason { get; init; } = "";
    public string DetectedAt { get; init; } = "";
}

/// <summary>
/// Minimal selection fingerprint for one user/song/instrument neighborhood.
/// </summary>
public sealed class RivalSongFingerprintRow
{
    public string AccountId { get; init; } = "";
    public string Instrument { get; init; } = "";
    public string SongId { get; init; } = "";
    public int UserRank { get; init; }
    public string NeighborhoodSignature { get; init; } = "";
    public string ComputedAt { get; init; } = "";
}

/// <summary>
/// Cached instrument eligibility state used to detect threshold crossings.
/// </summary>
public sealed class RivalInstrumentStateRow
{
    public string AccountId { get; init; } = "";
    public string Instrument { get; init; } = "";
    public int SongCount { get; init; }
    public bool IsEligible { get; init; }
    public string ComputedAt { get; init; } = "";
}

/// <summary>
/// Summary of how many above/below rivals exist for a specific instrument combo.
/// </summary>
public sealed class RivalComboSummary
{
    public string InstrumentCombo { get; init; } = "";
    public int AboveCount { get; init; }
    public int BelowCount { get; init; }
}

/// <summary>
/// A song that one player has scored on but the other hasn't — used for rival song gap analysis.
/// </summary>
public sealed class SongGapEntry
{
    public string SongId { get; init; } = "";
    public string Instrument { get; init; } = "";
    public int Score { get; init; }
    public int Rank { get; init; }
}

// ─── Leaderboard Rivals DTOs ────────────────────────────────

/// <summary>
/// A precomputed leaderboard rival — a player near the user on the global ranking
/// for a given instrument and rank method, with per-song comparison aggregates.
/// </summary>
public sealed class LeaderboardRivalRow
{
    public string UserId { get; init; } = "";
    public string RivalAccountId { get; init; } = "";
    public string Instrument { get; init; } = "";
    public string RankMethod { get; init; } = "";
    public string Direction { get; init; } = "";
    public int UserRank { get; init; }
    public int RivalRank { get; init; }
    public int SharedSongCount { get; init; }
    public int AheadCount { get; init; }
    public int BehindCount { get; init; }
    public double AvgSignedDelta { get; init; }
    public string ComputedAt { get; init; } = "";
}

/// <summary>
/// Per-song comparison data for a leaderboard rival — same semantics as
/// <see cref="RivalSongSampleRow"/> but keyed by rank method.
/// </summary>
public sealed class LeaderboardRivalSongSampleRow
{
    public string UserId { get; init; } = "";
    public string RivalAccountId { get; init; } = "";
    public string Instrument { get; init; } = "";
    public string RankMethod { get; init; } = "";
    public string SongId { get; init; } = "";
    public int UserRank { get; init; }
    public int RivalRank { get; init; }
    public int RankDelta { get; init; }
    public int? UserScore { get; init; }
    public int? RivalScore { get; init; }
}

// ─── Rankings DTOs ──────────────────────────────────────────

/// <summary>
/// Per-instrument ranking data for a single account, from the <c>AccountRankings</c> table.
/// </summary>
public sealed class AccountRankingDto
{
    public string AccountId { get; init; } = "";
    public string? DisplayName { get; init; }
    public string Instrument { get; init; } = "";
    public int SongsPlayed { get; init; }
    public int TotalChartedSongs { get; init; }
    public double Coverage { get; init; }

    public double RawSkillRating { get; init; }
    public double AdjustedSkillRating { get; init; }
    public int AdjustedSkillRank { get; set; }

    public double WeightedRating { get; init; }
    public int WeightedRank { get; set; }

    public double FcRate { get; init; }
    public int FcRateRank { get; set; }

    public long TotalScore { get; init; }
    public int TotalScoreRank { get; set; }

    public double MaxScorePercent { get; init; }
    public int MaxScorePercentRank { get; set; }

    public double AvgAccuracy { get; init; }
    public int FullComboCount { get; init; }
    public double AvgStars { get; init; }
    public int BestRank { get; init; }
    public double AvgRank { get; init; }

    public double? RawMaxScorePercent { get; init; }
    public double? RawWeightedRating { get; init; }

    public string ComputedAt { get; init; } = "";
    public int TotalRankedAccounts { get; init; }
}

/// <summary>
/// Cross-instrument composite ranking for a single account, from <c>CompositeRankings</c>.
/// </summary>
public sealed class CompositeRankingDto
{
    public string AccountId { get; init; } = "";
    public string? DisplayName { get; init; }
    public int InstrumentsPlayed { get; init; }
    public int TotalSongsPlayed { get; init; }
    public double CompositeRating { get; init; }
    public int CompositeRank { get; init; }

    public double? GuitarAdjustedSkill { get; init; }
    public int? GuitarSkillRank { get; init; }
    public double? BassAdjustedSkill { get; init; }
    public int? BassSkillRank { get; init; }
    public double? DrumsAdjustedSkill { get; init; }
    public int? DrumsSkillRank { get; init; }
    public double? VocalsAdjustedSkill { get; init; }
    public int? VocalsSkillRank { get; init; }
    public double? ProGuitarAdjustedSkill { get; init; }
    public int? ProGuitarSkillRank { get; init; }
    public double? ProBassAdjustedSkill { get; init; }
    public int? ProBassSkillRank { get; init; }
    public double? ProVocalsAdjustedSkill { get; init; }
    public int? ProVocalsSkillRank { get; init; }
    public double? ProCymbalsAdjustedSkill { get; init; }
    public int? ProCymbalsSkillRank { get; init; }
    public double? ProDrumsAdjustedSkill { get; init; }
    public int? ProDrumsSkillRank { get; init; }

    // Per-metric composite ratings and ranks
    public double? CompositeRatingWeighted { get; init; }
    public int? CompositeRankWeighted { get; init; }
    public double? CompositeRatingFcRate { get; init; }
    public int? CompositeRankFcRate { get; init; }
    public double? CompositeRatingTotalScore { get; init; }
    public int? CompositeRankTotalScore { get; init; }
    public double? CompositeRatingMaxScore { get; init; }
    public int? CompositeRankMaxScore { get; init; }

    public string ComputedAt { get; init; } = "";
    public int TotalRankedAccounts { get; init; }
}

/// <summary>
/// Per-instrument ranking summary used by cross-instrument projections.
/// </summary>
public readonly record struct AccountRankingSummary(
    string AccountId,
    double AdjustedSkillRating,
    double WeightedRating,
    double FcRate,
    long TotalScore,
    double MaxScorePercent,
    int SongsPlayed,
    int FullComboCount,
    int TotalChartedSongs,
    double Coverage,
    double RawSkillRating,
    double? RawWeightedRating,
    double? RawMaxScorePercent);

/// <summary>
/// Fixed-scope solo family ranking for Statistics global rank cards.
/// </summary>
public sealed class SoloFamilyRankingDto
{
    public string ScopeId { get; init; } = "";
    public string AccountId { get; init; } = "";
    public string? DisplayName { get; init; }
    public int SongsPlayed { get; init; }
    public int TotalChartedSongs { get; init; }
    public double Coverage { get; init; }
    public double RawSkillRating { get; init; }
    public double AdjustedSkillRating { get; init; }
    public int AdjustedSkillRank { get; set; }
    public double WeightedRating { get; init; }
    public int WeightedRank { get; set; }
    public double FcRate { get; init; }
    public int FcRateRank { get; set; }
    public long TotalScore { get; init; }
    public int TotalScoreRank { get; set; }
    public double MaxScorePercent { get; init; }
    public int MaxScorePercentRank { get; set; }
    public int FullComboCount { get; init; }
    public double? RawMaxScorePercent { get; init; }
    public double? RawWeightedRating { get; init; }
    public string ComputedAt { get; init; } = "";
    public int TotalRankedAccounts { get; init; }
}

/// <summary>
/// Daily rank snapshot for history tracking.
/// </summary>
public sealed class RankHistoryDto
{
    public string SnapshotDate { get; init; } = "";
    public string? SnapshotTakenAt { get; init; }
    public int AdjustedSkillRank { get; init; }
    public int WeightedRank { get; init; }
    public int FcRateRank { get; init; }
    public int TotalScoreRank { get; init; }
    public int MaxScorePercentRank { get; init; }
    public double? AdjustedSkillRating { get; init; }
    public double? WeightedRating { get; init; }
    public double? FcRate { get; init; }
    public long? TotalScore { get; init; }
    public double? MaxScorePercent { get; init; }
    public int? SongsPlayed { get; init; }
    public double? Coverage { get; init; }
    public int? FullComboCount { get; init; }
    public int? TotalChartedSongs { get; init; }
    public int? RankedAccountCount { get; init; }
    public double? RawMaxScorePercent { get; init; }
    public double? RawWeightedRating { get; init; }
    public double? RawSkillRating { get; init; }
}

/// <summary>
/// A single entry in a combo leaderboard.
/// </summary>
public sealed class ComboLeaderboardEntry
{
    public int Rank { get; init; }
    public string AccountId { get; init; } = "";
    public string? DisplayName { get; init; }
    public double AdjustedRating { get; init; }
    public double WeightedRating { get; init; }
    public double FcRate { get; init; }
    public long TotalScore { get; init; }
    public double MaxScorePercent { get; init; }
    public int SongsPlayed { get; init; }
    public int FullComboCount { get; init; }
    public string ComputedAt { get; init; } = "";
}

/// <summary>
/// A single aggregate band-team ranking entry.
/// </summary>
public sealed class BandTeamRankingDto
{
    public string BandId { get; init; } = "";
    public string BandType { get; init; } = "";
    public string? ComboId { get; init; }
    public string TeamKey { get; init; } = "";
    public string[] TeamMembers { get; init; } = [];
    public List<PlayerBandMemberDto> Members { get; init; } = [];
    public List<BandConfigurationDto> Configurations { get; set; } = [];
    public int SongsPlayed { get; init; }
    public int TotalChartedSongs { get; init; }
    public double Coverage { get; init; }
    public double RawSkillRating { get; init; }
    public double AdjustedSkillRating { get; init; }
    public int AdjustedSkillRank { get; init; }
    public double WeightedRating { get; init; }
    public int WeightedRank { get; init; }
    public double FcRate { get; init; }
    public int FcRateRank { get; init; }
    public long TotalScore { get; init; }
    public int TotalScoreRank { get; init; }
    public double AvgAccuracy { get; init; }
    public int FullComboCount { get; init; }
    public double AvgStars { get; init; }
    public int BestRank { get; init; }
    public double AvgRank { get; init; }
    public double? RawWeightedRating { get; init; }
    public string ComputedAt { get; init; } = "";
    public int TotalRankedTeams { get; init; }
}

/// <summary>
/// Daily rank snapshot for a band-team ranking scope.
/// </summary>
public sealed class BandRankHistoryDto
{
    public string SnapshotDate { get; init; } = "";
    public string? SnapshotTakenAt { get; init; }
    public int AdjustedSkillRank { get; init; }
    public int WeightedRank { get; init; }
    public int FcRateRank { get; init; }
    public int TotalScoreRank { get; init; }
    public double? AdjustedSkillRating { get; init; }
    public double? WeightedRating { get; init; }
    public double? FcRate { get; init; }
    public long? TotalScore { get; init; }
    public int? SongsPlayed { get; init; }
    public double? Coverage { get; init; }
    public int? FullComboCount { get; init; }
    public int? TotalChartedSongs { get; init; }
    public int? TotalRankedTeams { get; init; }
    public double? RawWeightedRating { get; init; }
    public double? RawSkillRating { get; init; }
}

/// <summary>
/// Current per-song band performance for best/worst song sections.
/// </summary>
public sealed class BandSongPerformanceDto
{
    public string SongId { get; init; } = "";
    public string? ComboId { get; init; }
    public int Rank { get; init; }
    public int TotalEntries { get; init; }
    public double Percentile { get; init; }
    public int Score { get; init; }
    public int? Accuracy { get; init; }
    public bool? IsFullCombo { get; init; }
    public int? Stars { get; init; }
    public int? Season { get; init; }
    public string? EndTime { get; init; }
}

public enum BandSongPerformanceReadMode
{
    Published,
    CurrentState,
}

public sealed record BandSongPerformancesResult(
    bool IsAvailable,
    List<BandSongPerformanceDto> Entries);

public sealed record BandSongPerformanceExtremesResult(
    bool IsAvailable,
    List<BandSongPerformanceDto> Best,
    List<BandSongPerformanceDto> Worst)
{
    public void Deconstruct(
        out List<BandSongPerformanceDto> best,
        out List<BandSongPerformanceDto> worst)
    {
        best = Best;
        worst = Worst;
    }
}

/// <summary>
/// Summary row for an observed band combo ranking scope.
/// </summary>
public sealed class BandComboCatalogEntry
{
    public string ComboId { get; init; } = "";
    public int TeamCount { get; init; }
}

/// <summary>
/// Summary of a completed scrape run.
/// </summary>
public sealed class ScrapeRunInfo
{
    public long Id { get; init; }
    public string StartedAt { get; init; } = "";
    public string? CompletedAt { get; init; }
    public int SongsScraped { get; init; }
    public long TotalEntries { get; init; }
    public int TotalRequests { get; init; }
    public long TotalBytes { get; init; }
    public bool EpicReportedOver100Pages { get; init; }
    public string Status { get; init; } = "running";
    public string? FailedAt { get; init; }
    public string? FailurePhase { get; init; }
    public string? FailureMessage { get; init; }
    public int BestEffortFailureCount { get; init; }
    public IReadOnlyList<string> BestEffortFailedPhases { get; init; } = [];
}

/// <summary>
/// Structured activity published by a background worker for cross-process API visibility.
/// </summary>
public sealed class WorkerOperationInfo
{
    public int ContractVersion { get; init; } = 1;
    public string OperationKey { get; init; } = "";
    public string OperationLabel { get; init; } = "";
    public string Status { get; init; } = "running";
    public long? ScrapeId { get; init; }
    public string? Phase { get; init; }
    public string? SubOperation { get; init; }
    public string? Detail { get; init; }
    public DateTime StartedAtUtc { get; init; }
    public DateTime UpdatedAtUtc { get; init; }
    public DateTime? EndedAtUtc { get; init; }
    public double? ProgressPercent { get; init; }
    public double? ElapsedSeconds { get; init; }
    public double? EstimatedRemainingSeconds { get; init; }
    public string? OperationId { get; init; }
    public string? PhaseId { get; init; }
    public string? PhaseStatus { get; init; }
    public string? SubphaseId { get; init; }
    public string? PhasePlanVersion { get; init; }
    public int? PhaseOrdinal { get; init; }
    public int? PhaseAttempt { get; init; }
    public string? UnitsKind { get; init; }
    public long? UnitsCompleted { get; init; }
    public long? UnitsTotal { get; init; }
    public bool? UnitsTotalFinal { get; init; }
    public double? PhasePercent { get; init; }
    public string? OverallPercentKind { get; init; }
    public double? OverallPercent { get; init; }
    public string? OverallModelVersion { get; init; }
    public double? EtaLowerSeconds { get; init; }
    public double? EtaUpperSeconds { get; init; }
    public string? EtaConfidence { get; init; }
    public int? EtaSampleCount { get; init; }
    public DateTime? LastProgressAtUtc { get; init; }
    public DateTime? HeartbeatAtUtc { get; init; }
    public SubphaseProgressInfo? SubphaseProgress { get; init; }
    public PhaseAttemptProgressInfo? AttemptProgress { get; init; }
}

public sealed record PhaseAttemptProgressInfo
{
    public int SchemaVersion { get; init; } = 1;
    public long AttemptedThisPass { get; init; }
    public long RetryableUnavailableThisPass { get; init; }
}

public sealed record SubphaseProgressInfo
{
    public int SchemaVersion { get; init; } = 1;
    public string? Id { get; init; }
    public int Epoch { get; init; }
    public long Sequence { get; init; }
    public string Kind { get; init; } = "indeterminate";
    public string? UnitsKind { get; init; }
    public long? UnitsCompleted { get; init; }
    public long? UnitsTotal { get; init; }
    public bool UnitsTotalFinal { get; init; }
    public double? Percent { get; init; }
    public DateTime? StartedAtUtc { get; init; }
    public DateTime? LastProgressAtUtc { get; init; }
}

public sealed record ScrapePhaseAttemptStart(
    long ScrapeId,
    string PhaseId,
    string OperationId,
    int PhaseOrdinal,
    string PlanVersion,
    string WorkerInstanceId,
    string? CurrentSubphaseId,
    string Status,
    string? UnitsKind,
    long? UnitsCompleted,
    long? UnitsTotal,
    bool UnitsTotalFinal,
    double? PhasePercent,
    string OverallPercentKind,
    double? OverallPercent,
    string? OverallModelVersion,
    double? EtaLowerSeconds,
    double? EtaUpperSeconds,
    string? EtaConfidence,
    int? EtaSampleCount,
    DateTime StartedAtUtc,
    DateTime LastProgressAtUtc,
    DateTime HeartbeatAtUtc,
    string? BuildId,
    string? ConfigId,
    int CurrentSubphaseEpoch = 0,
    long SubphaseSequence = 0,
    string SubphaseProgressKind = "indeterminate",
    string? SubphaseUnitsKind = null,
    long? SubphaseUnitsCompleted = null,
    long? SubphaseUnitsTotal = null,
    bool SubphaseUnitsTotalFinal = false,
    double? SubphasePercent = null,
    DateTime? SubphaseStartedAtUtc = null,
    DateTime? SubphaseLastProgressAtUtc = null);

public sealed record ScrapePhaseAttemptProgress(
    long ScrapeId,
    string PhaseId,
    int Attempt,
    string? CurrentSubphaseId,
    string? UnitsKind,
    long? UnitsCompleted,
    long? UnitsTotal,
    bool UnitsTotalFinal,
    double? PhasePercent,
    string OverallPercentKind,
    double? OverallPercent,
    string? OverallModelVersion,
    double? EtaLowerSeconds,
    double? EtaUpperSeconds,
    string? EtaConfidence,
    int? EtaSampleCount,
    DateTime LastProgressAtUtc,
    DateTime HeartbeatAtUtc,
    string WorkerInstanceId = "",
    int CurrentSubphaseEpoch = 0,
    long SubphaseSequence = 0,
    string SubphaseProgressKind = "indeterminate",
    string? SubphaseUnitsKind = null,
    long? SubphaseUnitsCompleted = null,
    long? SubphaseUnitsTotal = null,
    bool SubphaseUnitsTotalFinal = false,
    double? SubphasePercent = null,
    DateTime? SubphaseStartedAtUtc = null,
    DateTime? SubphaseLastProgressAtUtc = null);

public sealed record ScrapePhaseAttemptCompletion(
    long ScrapeId,
    string PhaseId,
    int Attempt,
    string Status,
    DateTime LastProgressAtUtc,
    DateTime HeartbeatAtUtc,
    DateTime CompletedAtUtc,
    string? WarningMessage,
    string? ErrorMessage);

public sealed record PhaseDurationSample(
    long DurationMs,
    string? UnitsKind,
    long? UnitsTotal,
    bool UnitsTotalFinal);

public sealed class ScrapePhaseAttemptInfo
{
    public long ScrapeId { get; init; }
    public string PhaseId { get; init; } = "";
    public int Attempt { get; init; }
    public string OperationId { get; init; } = "";
    public int PhaseOrdinal { get; init; }
    public string PlanVersion { get; init; } = "";
    public string WorkerInstanceId { get; init; } = "";
    public string? CurrentSubphaseId { get; init; }
    public string Status { get; init; } = "running";
    public string? UnitsKind { get; init; }
    public long? UnitsCompleted { get; init; }
    public long? UnitsTotal { get; init; }
    public bool UnitsTotalFinal { get; init; }
    public double? PhasePercent { get; init; }
    public string OverallPercentKind { get; init; } = "indeterminate";
    public double? OverallPercent { get; init; }
    public string? OverallModelVersion { get; init; }
    public double? EtaLowerSeconds { get; init; }
    public double? EtaUpperSeconds { get; init; }
    public string? EtaConfidence { get; init; }
    public int? EtaSampleCount { get; init; }
    public int CurrentSubphaseEpoch { get; init; }
    public long SubphaseSequence { get; init; }
    public string SubphaseProgressKind { get; init; } = "indeterminate";
    public string? SubphaseUnitsKind { get; init; }
    public long? SubphaseUnitsCompleted { get; init; }
    public long? SubphaseUnitsTotal { get; init; }
    public bool SubphaseUnitsTotalFinal { get; init; }
    public double? SubphasePercent { get; init; }
    public DateTime? SubphaseStartedAtUtc { get; init; }
    public DateTime? SubphaseLastProgressAtUtc { get; init; }
    public DateTime StartedAtUtc { get; init; }
    public DateTime LastProgressAtUtc { get; init; }
    public DateTime HeartbeatAtUtc { get; init; }
    public DateTime? CompletedAtUtc { get; init; }
    public string? BuildId { get; init; }
    public string? ConfigId { get; init; }
    public string? WarningMessage { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Last known liveness and activity for a background worker process.
/// </summary>
public sealed class WorkerStatusInfo
{
    public string WorkerKey { get; init; } = "";
    public string Status { get; init; } = "unknown";
    public string? Mode { get; init; }
    public string? InstanceId { get; init; }
    public DateTime? StartedAtUtc { get; init; }
    public DateTime? LastHeartbeatAtUtc { get; init; }
    public DateTime LastStatusChangeAtUtc { get; init; }
    public string? Message { get; init; }
    public WorkerOperationInfo? CurrentOperation { get; init; }
    public WorkerOperationInfo? LastOperation { get; init; }
}

/// <summary>
/// Atomic database snapshot used to derive public service update and publication status.
/// </summary>
public sealed class ServiceRuntimeState
{
    public ScrapeRunInfo? LatestScrape { get; init; }
    public ScrapeRunInfo? PublishedScrape { get; init; }
    public DateTime? PublishedAtUtc { get; init; }
    public PublicReadFreezeState PublicReadFreeze { get; init; } = PublicReadFreezeState.NotFrozen;
    public WorkerStatusInfo? WorkerStatus { get; init; }
    public ScrapePhaseAttemptInfo? CurrentPhaseAttempt { get; init; }
    public CatalogPublicationLagState CatalogLag { get; init; } = new();
}

/// <summary>
/// Songs present in the exact live provider catalog but absent from the
/// current publication's catalog snapshot: ingested, not yet published.
/// </summary>
public sealed record CatalogAdditionsAwaitingPublication(
    long? PublishedPublicationId,
    long? LiveCatalogVersion,
    string? LiveContentHash,
    IReadOnlyList<FortniteFestival.Core.Song> Songs)
{
    public static CatalogAdditionsAwaitingPublication Empty { get; } =
        new(null, null, null, Array.Empty<FortniteFestival.Core.Song>());
}

public sealed class CatalogPublicationLagState
{
    public long? LiveCatalogVersion { get; init; }
    public int? LiveSongCount { get; init; }
    public DateTime? LiveCapturedAtUtc { get; init; }
    public long? PublishedPublicationId { get; init; }
    public long? PublishedCatalogVersion { get; init; }
    public int? PublishedSongCount { get; init; }
    public DateTime? PublishedCatalogCapturedAtUtc { get; init; }
    public long? WorkingPublicationId { get; init; }
    public long? WorkingCatalogVersion { get; init; }
    public int? WorkingSongCount { get; init; }
    public int? AddedAwaitingPublication { get; init; }
    public int? ChangedAwaitingPublication { get; init; }
    public int? RemovedAwaitingPublication { get; init; }
    public int? AwaitingPublication { get; init; }
    public int PathGenerationPending { get; init; }
    public int PathGenerationReviewRequired { get; init; }
}

/// <summary>
/// Max attainable scores for a song, one per instrument.
/// </summary>
public sealed class SongMaxScores
{
    public int? MaxLeadScore { get; set; }
    public int? MaxBassScore { get; set; }
    public int? MaxDrumsScore { get; set; }
    public int? MaxVocalsScore { get; set; }
    public int? MaxProLeadScore { get; set; }
    public int? MaxProBassScore { get; set; }
    public int? MaxProCymbalsScore { get; set; }
    public int? MaxProDrumsScore { get; set; }
    public bool? DoubleBassSupported { get; set; }
    public string? GeneratedAt { get; set; }
    public string? CHOptVersion { get; set; }
    public string? CHOptBinarySha256 { get; set; }
    public string? GenerationProfile { get; set; }
    public string? ArtifactGenerationId { get; set; }
    public IReadOnlyList<string> ExpectedInstruments { get; set; } = [];

    /// <summary>
    /// Get max score by instrument DB name (e.g., "Solo_Guitar").
    /// </summary>
    public int? GetByInstrument(string instrument) => instrument switch
    {
        "Solo_Guitar" => MaxLeadScore,
        "Solo_Bass" => MaxBassScore,
        "Solo_Drums" => MaxDrumsScore,
        "Solo_Vocals" => MaxVocalsScore,
        "Solo_PeripheralGuitar" => MaxProLeadScore,
        "Solo_PeripheralBass" => MaxProBassScore,
        "Solo_PeripheralCymbals" => MaxProCymbalsScore,
        "Solo_PeripheralDrums" => MaxProDrumsScore,
        _ => null,
    };

    /// <summary>
    /// Set max score by instrument DB name.
    /// </summary>
    public void SetByInstrument(string instrument, int? score)
    {
        switch (instrument)
        {
            case "Solo_Guitar": MaxLeadScore = score; break;
            case "Solo_Bass": MaxBassScore = score; break;
            case "Solo_Drums": MaxDrumsScore = score; break;
            case "Solo_Vocals": MaxVocalsScore = score; break;
            case "Solo_PeripheralGuitar": MaxProLeadScore = score; break;
            case "Solo_PeripheralBass": MaxProBassScore = score; break;
            case "Solo_PeripheralCymbals": MaxProCymbalsScore = score; break;
            case "Solo_PeripheralDrums": MaxProDrumsScore = score; break;
        }
    }
}

// ─── Leaderboard staging DTOs ─────────────────────────────────────────

/// <summary>
/// Metadata for updating the per-leaderboard staging state.
/// All fields are additive/overwrite — callers accumulate locally and flush.
/// </summary>
public sealed class StagingMetaUpdate
{
    public required int ReportedPages { get; init; }
    public required int PagesScraped { get; init; }
    public required int EntriesStaged { get; init; }
    public int? ValidEntryCount { get; init; }
    public required int Requests { get; init; }
    public required long BytesReceived { get; init; }
    /// <summary>"none", "eligible", "running", or "complete".</summary>
    public string? DeepScrapeStatus { get; init; }
}

/// <summary>
/// Row from the <c>leaderboard_staging_meta</c> table.
/// </summary>
public sealed class StagingMetaRow
{
    public long ScrapeId { get; init; }
    public string SongId { get; init; } = "";
    public string Instrument { get; init; } = "";
    public int ReportedPages { get; init; }
    public int PagesScraped { get; init; }
    public int EntriesStaged { get; init; }
    public int? ValidEntryCount { get; init; }
    public int Requests { get; init; }
    public long BytesReceived { get; init; }
    public string? DeepScrapeStatus { get; init; }
    public DateTime? Wave1FinalizedAt { get; init; }
    public DateTime? Wave2FinalizedAt { get; init; }
}

/// <summary>
/// Parameters for enqueuing a deep-scrape job.
/// </summary>
public sealed class DeepScrapeJobInfo
{
    public required long ScrapeId { get; init; }
    public required string SongId { get; init; }
    public required string Instrument { get; init; }
    public string? Label { get; init; }
    public required int ValidCutoff { get; init; }
    public required int ValidEntryTarget { get; init; }
    public required int Wave2StartPage { get; init; }
    public required int ReportedPages { get; init; }
    public required int InitialValidCount { get; init; }
}

/// <summary>
/// Row from the <c>deep_scrape_queue</c> table.
/// </summary>
public sealed class DeepScrapeQueueRow
{
    public long ScrapeId { get; init; }
    public string SongId { get; init; } = "";
    public string Instrument { get; init; } = "";
    public string? Label { get; init; }
    public int ValidCutoff { get; init; }
    public int ValidEntryTarget { get; init; }
    public int Wave2StartPage { get; init; }
    public int ReportedPages { get; init; }
    public int InitialValidCount { get; init; }
    public string Status { get; init; } = "pending";
    public int? CursorPage { get; init; }
    public int? CurrentValidCount { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? CompletedAt { get; init; }
}
