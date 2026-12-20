using FortniteFestival.Core.Persistence;
using FSTService.Scraping;
using Npgsql;

namespace FSTService.Persistence;

/// <summary>
/// Abstraction over the central metadata database.
/// </summary>
public interface IMetaDatabase : IDisposable
{
    void EnsureSchema();
    Task PublishRetentionWorkerConfigurationAsync(
        string instanceId, bool reportOnlyEnabled, string workerCodeSha256,
        CancellationToken ct = default);

    // ── Scrape log ───────────────────────────────────────────────────
    long StartScrapeRun();
    long StartScrapeRun(SongCatalogPersistenceToken expectedCatalog);
    void RecordScrapeAcquisitionCheckpoint(
        long scrapeId,
        int songsScraped,
        long totalEntries,
        int totalRequests,
        long totalBytes,
        IReadOnlyCollection<(string SongId, string Instrument)>
            expectedSoloLeaderboardPairs,
        bool epicReportedOver100Pages = false,
        ScrapeWireSendTelemetry? wireSendTelemetry = null);
    void RecordScrapeAcquisitionTelemetry(
        long scrapeId,
        ScrapeWireSendTelemetry wireSendTelemetry);
    void CompleteScrapeRun(
        long scrapeId,
        int songsScraped,
        long totalEntries,
        int totalRequests,
        long totalBytes,
        bool epicReportedOver100Pages = false,
        IReadOnlyCollection<(string SongId, string Instrument)>?
            expectedSoloLeaderboardPairs = null);
    void FailScrapeRun(
        long scrapeId,
        string phase,
        string message,
        PublicationCommitIntentHandle? existingCommitIntent = null);
    void RecordScrapeWriterFailures(long scrapeId, IReadOnlyList<WriterDrainResult> results);
    void RecordScrapePhaseOutcome(ScrapePhaseOutcomeRecord outcome);
    ScrapeResumeState? GetScrapeResumeState(long scrapeId);
    ScrapeRunInfo? GetLastCompletedScrapeRun();
    ScrapeRunInfo? GetPublishedScrapeRun();
    void PublishScrapeRun(
        long scrapeId,
        bool promoteCachedResponses = true,
        int? expectedPublishedScopeCount = null,
        bool queueImprovementNotifications = false,
        IReadOnlyCollection<SoloCurrentProjectionScopeKey>? improvementNotificationProjectionScopes = null);
    PublicationPreparationResult PrepareScrapePublication(
        long scrapeId,
        bool promoteCachedResponses = true,
        int? expectedPublishedScopeCount = null,
        bool queueImprovementNotifications = false,
        IReadOnlyCollection<SoloCurrentProjectionScopeKey>? improvementNotificationProjectionScopes = null,
        DateTime? rankingsInputCutoffUtc = null);
    PublicationPreparationResult?
        GetDeferredPublicationPreparation();
    /// <summary>
    /// Re-runs preparation's impossible-ranking-row checks outside the
    /// cutover, for a ready publication committed without re-preparation.
    /// </summary>
    void VerifyPublishableRankings(long scrapeId);
    PublicationCommitResult CommitPreparedScrapePublication(
        PublicationPreparationResult preparation,
        PublicationCommitIntentHandle? commitIntent = null);
    void CleanupPublishedScrapePublication(
        PublicationPreparationResult preparation,
        PublicationCommitResult commit);
    BandProjectionPruneResult PruneSupersededBandProjectionEntries(
        CancellationToken ct = default);
    PublicationCommitIntentHandle BeginPublicationCommitIntent(
        long scrapeId);
    void HeartbeatPublicationCommitIntent(
        PublicationCommitIntentHandle commitIntent);
    void TransitionPublicationCommitIntentToDeferred(
        PublicationCommitIntentHandle commitIntent);
    void TransitionPublicationCommitIntentToIsolationPending(
        PublicationCommitIntentHandle commitIntent);
    void ClearPublicationCommitIntentAfterIsolation(
        PublicationCommitIntentHandle commitIntent);
    void RestorePublicationCommitIntent(
        PublicationCommitIntentHandle commitIntent,
        PublicReadFreezeState previousState);
    PublicationCommitIntentReconciliationResult
        ReconcileStalePublicationCommitIntent(TimeSpan staleAfter);
    PublicationCommitIntentReconciliationResult
        ReconcileAbandonedWorkingPublication(
            TimeSpan readyGrace,
            TimeSpan workerHeartbeatFreshness);
    ActiveScrapeFailureIsolationReadiness
        GetActiveScrapeFailureIsolationReadiness(
            long scrapeId,
            long expectedPublishedScrapeId);
    ActiveScrapeFailureIsolationExecutionResult
        ExecuteActiveScrapeFailureIsolation(
            long scrapeId,
            long expectedPublishedScrapeId,
            string failurePhase,
            string failureMessage);
    PublicationBandOrphanSweepResult
        SweepPublicationBandTableOrphans();
    void SetPublicReadFreeze(bool frozen, long? scrapeId = null, string? reason = null);
    PublicReadFreezeState GetPublicReadFreezeState();
    StartupFrozenAcquisitionRecoveryResult RecoverInterruptedFrozenAcquisitionOnStartup(
        string currentWorkerInstanceId,
        DateTime currentWorkerStartedAtUtc,
        TimeSpan minimumStaleness);
    PublicReadFreezeState GetFailedCandidateReadIsolationState();
    PublicReadCacheDatabaseState?
        GetPublicReadCacheDatabaseState();
    PublicationPointerState GetPublicationPointerState();
    PublicationPointerState GetPublicationPointerState(
        int commandTimeoutSeconds);
    PublicationGenerationInfo? GetPublicationGeneration(long publicationId);
    PublicationGenerationInfo? GetPublicationGenerationForScrape(long scrapeId);
    PublicationSongCatalogInfo? GetPublicationSongCatalogForScrape(long scrapeId);
    IReadOnlyList<PublicationSurfaceBinding> GetPublicationSurfaceBindings(long publicationId);
    PublicationSurfaceSourceEvidence? GetPublicationSurfaceSourceEvidence(
        long publicationId,
        string surfaceName,
        int commandTimeoutSeconds = 0);
    PublicationPathPromotionOutcome
        ApplyWorkingPublicationPathPromotion(
            PublicationPathPromotionRequest request);
    IReadOnlyList<PublicationPathPromotionRow>
        GetPublicationPathPromotions(long publicationId);
    bool HasPendingStagedPathPromotions(long publicationId);
    bool IsPathArtifactGenerationReferenced(
        string songId,
        string generationId);
    bool IsBandCurrentProjectionGloballyPublished();
    bool ShouldShowLeaderboardEntryTotals();
    void RecordScrapePhaseTiming(ScrapePhaseTimingRecord timing);

    // ── Worker status ────────────────────────────────────────────────
    void UpsertWorkerHeartbeat(string workerKey, string status, string mode, string instanceId,
        DateTime startedAtUtc, DateTime heartbeatAtUtc, string? message = null,
        WorkerOperationInfo? currentOperation = null);
    void UpdateWorkerActivity(string workerKey, WorkerOperationInfo? currentOperation,
        WorkerOperationInfo? lastOperation = null, string? status = null, string? message = null,
        DateTime? updatedAtUtc = null, string? instanceId = null);
    WorkerStatusInfo? GetWorkerStatus(string workerKey);
    ServiceRuntimeState GetServiceRuntimeState(
        string workerKey,
        int commandTimeoutSeconds = 0);
    CatalogPublicationLagState GetCatalogPublicationLagState(
        int commandTimeoutSeconds = 0);
    CatalogAdditionsAwaitingPublication GetCatalogAdditionsAwaitingPublication(
        int commandTimeoutSeconds = 0);
    int InterruptOrphanedScrapePhaseAttempts(
        string workerInstanceId,
        DateTime interruptedAtUtc,
        string reason);
    int StartScrapePhaseAttempt(ScrapePhaseAttemptStart attempt);
    bool UpdateScrapePhaseAttemptProgress(ScrapePhaseAttemptProgress progress);
    int HeartbeatScrapePhaseAttempts(
        long scrapeId,
        string workerInstanceId,
        DateTime heartbeatAtUtc);
    bool CompleteScrapePhaseAttempt(ScrapePhaseAttemptCompletion completion);
    IReadOnlyList<PhaseDurationSample> GetSuccessfulPhaseDurationSamples(
        string phaseId,
        string planVersion,
        string? configId,
        int limit);

    // ── Score history ────────────────────────────────────────────────
    void InsertScoreChange(string songId, string instrument, string accountId,
        int? oldScore, int newScore, int? oldRank, int newRank,
        int? accuracy = null, bool? isFullCombo = null, int? stars = null,
        double? percentile = null, int? season = null, string? scoreAchievedAt = null,
        int? seasonRank = null, int? allTimeRank = null, int? difficulty = null);
    void BackfillScoreHistoryDifficulty(string accountId, string songId, string instrument, int score, int difficulty);
    int InsertScoreChanges(IReadOnlyList<ScoreChangeRecord> changes);
    List<ScoreHistoryEntry> GetScoreHistory(string accountId, int limit = 100, string? songId = null, string? instrument = null);
    Dictionary<(string SongId, string Instrument), ValidScoreFallback> GetBestValidScores(
        string accountId, Dictionary<(string SongId, string Instrument), int> thresholds);
    Dictionary<(string AccountId, string SongId), ValidScoreFallback> GetBulkBestValidScores(
        string instrument, Dictionary<(string AccountId, string SongId), int> entries);
    Dictionary<(string AccountId, string SongId), ValidScoreFallback>
        GetBulkBestValidScores(
            string instrument,
            Dictionary<(string AccountId, string SongId), int> entries,
            Npgsql.NpgsqlConnection connection,
            Npgsql.NpgsqlTransaction transaction);

    /// <summary>
    /// Returns ALL distinct historical scores per (songId, instrument) for a given account
    /// that are at or below the specified threshold, ordered by score descending.
    /// Used for precomputing validity tiers.
    /// </summary>
    Dictionary<(string SongId, string Instrument), List<ValidScoreFallback>> GetAllValidScoreTiers(
        string accountId, Dictionary<(string SongId, string Instrument), int> maxThresholds);

    /// <summary>
    /// Returns the most recent score_achieved_at per (songId, instrument) from score_history.
    /// </summary>
    Dictionary<(string SongId, string Instrument), string> GetLastPlayedDates(string accountId);

    /// <summary>
    /// Returns the most recent score_achieved_at per (songId, instrument) from score_history,
    /// limited to entries where new_score &lt;= the per-song threshold (CHOpt leeway-filtered).
    /// </summary>
    Dictionary<(string SongId, string Instrument), string> GetLastPlayedDates(
        string accountId, Dictionary<(string SongId, string Instrument), int> maxThresholds);

    // ── Account names ────────────────────────────────────────────────
    int InsertAccountIds(IEnumerable<string> accountIds);
    List<string> GetUnresolvedAccountIds();
    int GetUnresolvedAccountCount();
    int InsertAccountNames(IReadOnlyList<(string AccountId, string? DisplayName)> accounts);
    string? GetDisplayName(string accountId);
    List<(string AccountId, string DisplayName)> SearchAccountNames(string query, int limit = 10);
    Dictionary<string, string> GetDisplayNames(IEnumerable<string> accountIds);

    // ── Registered users ─────────────────────────────────────────────
    HashSet<string> GetRegisteredAccountIds();
    IReadOnlyList<string> GetRegisteredUserRefreshSongOrder(
        IReadOnlyCollection<string> songIds,
        IReadOnlyCollection<string> instruments);
    /// <summary>
    /// Persist successful recurring-refresh scopes. A positive scrape ID records
    /// scrape provenance; zero records an explicit phase-only checkpoint.
    /// </summary>
    int UpsertRegisteredUserRefreshScopes(
        long scrapeId,
        IReadOnlyCollection<SoloCurrentProjectionScopeKey> scopes,
        DateTime checkedAtUtc);
    RegisteredUserRefreshCoverageInfo GetRegisteredUserRefreshCoverage(
        IReadOnlyCollection<string> songIds,
        IReadOnlyCollection<string> instruments,
        long currentScrapeId,
        DateTime observedAtUtc);
    List<string> GetRegisteredAccountIdsForBandDiscovery();
    bool AreRegistrationMutationsBlocked();
    IRegistrationMutationLease AcquireRegistrationMutationLease();
    Task<IRegistrationMutationLease>
        AcquireRegistrationMutationLeaseAsync(
            CancellationToken ct = default);
    Task<IRegistrationMutationLease>
        TryAcquireRegistrationMutationLeaseAsync(
            CancellationToken ct = default);
    bool IsAccountRegistered(string accountId);
    bool RegisterUser(string deviceId, string accountId);
    bool UnregisterUser(string deviceId, string accountId);
    void TouchWebRegistrationActivity(string accountId);
    SelectedBandRegistrationResult RegisterSelectedBandActivity(string bandType, string teamKey, string? bandId = null);
    int RegisterKnownBandsForAccountActivity(string accountId);
    int RegisterKnownBandsForAccountActivities(IEnumerable<string> accountIds);
    void RegisterDiscoveredBandActivity(string bandType, string teamKey, IReadOnlyList<string> memberAccountIds);
    List<RegisteredBandInfo> GetRegisteredBands();
    void EnsureRegisteredBandProcessingStatus(string sourceId, string bandType, string teamKey, int totalLookupsToCheck);
    RegisteredBandProcessingStatusInfo? GetRegisteredBandProcessingStatus(string sourceId, string bandType, string teamKey);
    void StartRegisteredBandProcessing(string sourceId, string bandType, string teamKey);
    void CompleteRegisteredBandProcessing(string sourceId, string bandType, string teamKey, int lookupsChecked, int entriesFound);
    void FailRegisteredBandProcessing(string sourceId, string bandType, string teamKey, string errorMessage);
    void UpdateRegisteredBandProcessingProgress(string sourceId, string bandType, string teamKey, int lookupsChecked, int entriesFound, int totalLookupsToCheck);
    void MarkRegisteredBandLookupChecked(string sourceId, string bandType, string teamKey, string songId, string scope, int season, bool entryFound, string? windowId = null);
    List<RegisteredBandLookupProgressInfo> GetCheckedRegisteredBandLookups(string sourceId, string bandType, string teamKey);
    void MarkRegisteredPlayerBandDiscoveryChecked(string accountId, string songId, string bandType, string scope, int season, bool entryFound, string? windowId = null);
    void MarkRegisteredPlayerBandDiscoveryAttempted(string accountId, string songId, string bandType, string scope, int season, string? windowId = null);
    List<RegisteredPlayerBandDiscoveryProgressInfo> GetCheckedRegisteredPlayerBandDiscoveryLookups(string accountId);
    int PruneStaleWebRegistrations(DateTime staleBeforeUtc);
    string? GetAccountIdForUsername(string username);

    // ── Backfill ─────────────────────────────────────────────────────
    void EnqueueBackfill(string accountId, int totalSongsToCheck);
    void DeferBackfill(string accountId, int totalSongsToCheck, string reason);
    List<BackfillStatusInfo> GetPendingBackfills();
    List<BackfillStatusInfo> GetDeferredBackfills();
    BackfillStatusInfo? GetBackfillStatus(string accountId);
    Task<RegistrationDrainStatusInfo>
        GetRegistrationDrainStatusAsync(
            int commandTimeoutSeconds = 5,
            CancellationToken ct = default);
    void StartBackfill(string accountId);
    void CompleteBackfill(string accountId, bool rankingsPending = false);
    IReadOnlyList<SoloCurrentProjectionScopeKey> GetBackfillProjectionScopesCompletedBefore(
        IEnumerable<string> accountIds,
        DateTime completedBeforeUtc);
    void ClearBackfillRankingsPending(IEnumerable<string> accountIds, DateTime completedBeforeUtc);
    void FailBackfill(string accountId, string errorMessage);
    void UpdateBackfillProgress(string accountId, int songsChecked, int entriesFound);
    void MarkBackfillSongChecked(string accountId, string songId, string instrument, bool entryFound);
    void MarkBackfillSongsChecked(string accountId, IReadOnlyCollection<(string SongId, string Instrument, bool EntryFound)> checks);
    HashSet<(string SongId, string Instrument)> GetCheckedBackfillPairs(string accountId);
    RegistrationAdmissionResetResult ResetRegistrationProgressForAdmittedPairs(
        IReadOnlyCollection<SoloCurrentProjectionScopeKey> pairs,
        string requiredMaxScoreFreezeReason,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction);
    BackfillSongProgressInfo? GetBackfillSongProgress(string accountId, int checkedPairs, int totalPairs);

    // ── History reconstruction ───────────────────────────────────────
    void EnqueueHistoryRecon(string accountId, int totalSongsToProcess);
    void EnqueueHistoryRecon(string accountId, int totalSongsToProcess, int reconstructionVersion, string windowFingerprint);
    long AdmitHistoryRecon(string accountId, int totalSongsToProcess, int reconstructionVersion, string windowFingerprint);
    List<HistoryReconStatusInfo> GetPendingHistoryRecons();
    HistoryReconStatusInfo? GetHistoryReconStatus(string accountId);
    void StartHistoryRecon(string accountId);
    void StartHistoryRecon(string accountId, int reconstructionVersion, string windowFingerprint);
    void StartHistoryRecon(string accountId, int reconstructionVersion, string windowFingerprint, long admissionRevision);
    void CompleteHistoryRecon(string accountId);
    void CompleteHistoryRecon(string accountId, int reconstructionVersion, string windowFingerprint);
    void CompleteHistoryRecon(string accountId, int reconstructionVersion, string windowFingerprint, long admissionRevision);
    void FailHistoryRecon(string accountId, string errorMessage);
    void FailHistoryRecon(string accountId, string errorMessage, int reconstructionVersion, string windowFingerprint);
    void FailHistoryRecon(string accountId, string errorMessage, int reconstructionVersion, string windowFingerprint, long admissionRevision);
    void UpdateHistoryReconProgress(string accountId, int songsProcessed, int seasonsQueried, int historyEntriesFound);
    void UpdateHistoryReconProgress(string accountId, int songsProcessed, int seasonsQueried, int historyEntriesFound, int reconstructionVersion, string windowFingerprint);
    void UpdateHistoryReconProgress(string accountId, int songsProcessed, int seasonsQueried, int historyEntriesFound, int reconstructionVersion, string windowFingerprint, long admissionRevision);
    void MarkHistoryReconSongProcessed(string accountId, string songId, string instrument);
    void MarkHistoryReconSongProcessed(string accountId, string songId, string instrument, int reconstructionVersion, string windowFingerprint);
    void MarkHistoryReconSongProcessed(string accountId, string songId, string instrument, int reconstructionVersion, string windowFingerprint, long admissionRevision);
    HashSet<(string SongId, string Instrument)> GetProcessedHistoryReconPairs(string accountId);
    HashSet<(string SongId, string Instrument)> GetProcessedHistoryReconPairs(string accountId, int reconstructionVersion, string windowFingerprint);
    HashSet<(string SongId, string Instrument)> GetProcessedHistoryReconPairs(string accountId, int reconstructionVersion, string windowFingerprint, long admissionRevision);
    bool CommitStagedHistoryData(string accountId, IReadOnlyList<ScoreChangeRecord> scoreChanges, IReadOnlyList<HistoryReconProgressWrite> historyProgress, int reconstructionVersion, string windowFingerprint, long admissionRevision);

    // ── Season windows ───────────────────────────────────────────────
    void UpsertSeasonWindow(int seasonNumber, string eventId, string windowId, string sourceKind = "legacy");
    List<SeasonWindowInfo> GetSeasonWindows();
    int GetCurrentSeason();


    // ── Player stats ─────────────────────────────────────────────────
    void UpsertPlayerStats(PlayerStatsDto stats);
    List<PlayerStatsDto> GetPlayerStats(string accountId);

    // ── Player stats tiers (leeway breakpoint system) ────────────────
    void UpsertPlayerStatsTiers(string accountId, string instrument, string tiersJson);
    void UpsertPlayerStatsTiersBatch(IReadOnlyList<PlayerStatsTiersRow> rows);
    void UpsertPlayerStatsTiersBatch(
        IReadOnlyList<PlayerStatsTiersRow> rows,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction);
    void ReplacePlayerStatsTiersForMaxScoreMaintenance(
        IReadOnlyCollection<string> accountIds,
        IReadOnlyCollection<string> publishedInstruments,
        IReadOnlyList<PlayerStatsTiersRow> rows,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction);
    List<PlayerStatsTiersRow> GetPlayerStatsTiers(string accountId);

    // ── First seen season ────────────────────────────────────────────
    HashSet<string> GetSongIdsWithFirstSeenVersion(int currentVersion);
    HashSet<string> GetSongIdsWithFirstSeenVersion(int currentVersion, string windowFingerprint, int maxSeason);
    void UpsertFirstSeenSeason(string songId, int? firstSeenSeason, int? minObservedSeason, int estimatedSeason, string? probeResult, int calculationVersion, string windowFingerprint = "", int maxSeason = 0);
    Dictionary<string, FirstSeenSeasonInfo> GetAllFirstSeenSeasons();

    // ── Leaderboard population ───────────────────────────────────────
    void RaiseLeaderboardPopulationFloor(string songId, string instrument, long floor);
    void UpsertLeaderboardPopulation(IReadOnlyList<(string SongId, string Instrument, long TotalEntries)> items);
    long GetLeaderboardPopulation(string songId, string instrument);
    Dictionary<(string SongId, string Instrument), long> GetAllLeaderboardPopulation();

    // ── Rivals ───────────────────────────────────────────────────────
    void EnsureRivalsStatus(string accountId);
    void QueueRivalsRecompute(string accountId);
    void StartRivals(string accountId, int totalCombosToCompute = 0);
    bool CompleteRivals(string accountId, int combosComputed, int rivalsFound);
    void FailRivals(string accountId, string errorMessage);
    RivalsStatusInfo? GetRivalsStatus(string accountId);
    List<string> GetPendingRivalsAccounts();
    int ResetStaleRivals();
    void UpsertDirtyRivalSongs(IReadOnlyList<RivalDirtySongRow> dirtySongs);
    List<string> GetDirtyRivalAccounts();
    List<RivalDirtySongRow> GetDirtyRivalSongs(string accountId);
    void ClearDirtyRivalSongs(string accountId, string instrument, IReadOnlyCollection<string> songIds);
    void ClearAllDirtyRivalSongs(string accountId);
    Dictionary<string, RivalSongFingerprintRow> GetRivalSongFingerprints(string accountId, string instrument, IReadOnlyCollection<string> songIds);
    Dictionary<string, RivalInstrumentStateRow> GetRivalInstrumentStates(string accountId);
    void ReplaceRivalSelectionState(string accountId, IReadOnlyList<RivalSongFingerprintRow> fingerprints, IReadOnlyList<RivalInstrumentStateRow> instrumentStates);
    void ReplaceRivalsData(string userId, IReadOnlyList<UserRivalRow> rivals, IReadOnlyList<RivalSongSampleRow> samples);
    List<UserRivalRow> GetUserRivals(string userId, string? instrumentCombo = null, string? direction = null);
    List<RivalComboSummary> GetRivalCombos(string userId);
    List<RivalSongSampleRow> GetRivalSongSamples(string userId, string rivalAccountId, string? instrument = null);
    Dictionary<string, List<RivalSongSampleRow>> GetAllRivalSongSamplesForUser(string userId);

    // ── Leaderboard Rivals ───────────────────────────────────────
    void ReplaceLeaderboardRivalsData(string userId, string instrument,
        IReadOnlyList<LeaderboardRivalRow> rivals,
        IReadOnlyList<LeaderboardRivalSongSampleRow> samples,
        IReadOnlyCollection<string>? completedRankMethods = null,
        IReadOnlyDictionary<string, int>? userRanks = null);
    void ReplaceLeaderboardRivalsData(
        string userId,
        string instrument,
        IReadOnlyList<LeaderboardRivalRow> rivals,
        IReadOnlyList<LeaderboardRivalSongSampleRow> samples,
        IReadOnlyCollection<string>? completedRankMethods,
        IReadOnlyDictionary<string, int>? userRanks,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction);
    List<LeaderboardRivalRow> GetLeaderboardRivals(string userId, string? instrument = null, string? rankMethod = null, string? direction = null);
    Dictionary<string, int?> GetLeaderboardRivalUserRanks(
        string userId,
        string instrument);
    List<LeaderboardRivalSongSampleRow> GetLeaderboardRivalSongSamples(string userId, string rivalAccountId, string instrument, string rankMethod);

    // ── Item shop ────────────────────────────────────────────────────
    void SaveItemShopTracks(IReadOnlySet<string> songIds, IReadOnlySet<string> leavingTomorrow, IReadOnlySet<string> newSongIds, DateTime scrapedAt);
    (HashSet<string> InShop, HashSet<string> LeavingTomorrow, HashSet<string> NewSongIds) LoadItemShopTracks();

    // ── Composite rankings ───────────────────────────────────────────
    void ReplaceCompositeRankings(IReadOnlyList<CompositeRankingDto> rankings);
    void ReplaceCompositeRankings(
        IReadOnlyList<CompositeRankingDto> rankings,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction);
    (List<CompositeRankingDto> Entries, int TotalCount) GetCompositeRankings(int page = 1, int pageSize = 50);
    (List<CompositeRankingDto> Entries, int TotalCount) GetCompositeRankings(string rankBy, int page = 1, int pageSize = 50);
    CompositeRankingDto? GetCompositeRanking(string accountId);
    (List<CompositeRankingDto> Above, CompositeRankingDto? Self, List<CompositeRankingDto> Below) GetCompositeRankingNeighborhood(string accountId, int radius = 5);
    void SnapshotCompositeRankHistory(int retentionDays = DatabaseMaintenanceOptions.DefaultRankHistoryRetentionDays, bool cleanupRetention = true, bool useLatestState = false);
    int CleanupCompositeRankHistoryRetention(int retentionDays = DatabaseMaintenanceOptions.DefaultRankHistoryRetentionDays, int commandTimeoutSeconds = 0, CancellationToken ct = default);

    // ── Solo family rankings ────────────────────────────────────────
    void ReplaceSoloFamilyRankings(
        IReadOnlyList<SoloFamilyRankingDto> rankings,
        int lockTimeoutSeconds = 0);
    void ReplaceSoloFamilyRankings(
        IReadOnlyList<SoloFamilyRankingDto> rankings,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction);
    (List<SoloFamilyRankingDto> Entries, int TotalCount) GetSoloFamilyRankings(string scopeId, string rankBy = "adjusted", int page = 1, int pageSize = 50);
    SoloFamilyRankingDto? GetSoloFamilyRanking(string scopeId, string accountId);
    Dictionary<string, SoloFamilyRankingDto> GetSoloFamilyRankingsForAccount(string accountId);

    // ── Combo leaderboard ────────────────────────────────────────────
    void ReplaceComboLeaderboard(string comboId,
        IReadOnlyList<(string AccountId, double AdjustedRating, double WeightedRating, double FcRate, long TotalScore, double MaxScorePercent, int SongsPlayed, int FullComboCount)> entries,
        int totalAccounts);
    void ReplaceComboLeaderboard(
        string comboId,
        IReadOnlyList<(string AccountId, double AdjustedRating, double WeightedRating, double FcRate, long TotalScore, double MaxScorePercent, int SongsPlayed, int FullComboCount)> entries,
        int totalAccounts,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction);
    (List<ComboLeaderboardEntry> Entries, int TotalAccounts) GetComboLeaderboard(string comboId, string rankBy = "adjusted", int page = 1, int pageSize = 50);
    ComboLeaderboardEntry? GetComboRank(string comboId, string accountId, string rankBy = "adjusted");
    int GetComboTotalAccounts(string comboId);

    // ── Band team rankings ──────────────────────────────────────────
    void RebuildBandTeamRankings(string bandType, int totalChartedSongs, int credibilityThreshold = 50, double populationMedian = 0.5, BandTeamRankingRebuildOptions? options = null);
    BandTeamRankingRebuildMetrics RebuildBandTeamRankingsMeasured(string bandType, int totalChartedSongs, int credibilityThreshold = 50, double populationMedian = 0.5, BandTeamRankingRebuildOptions? options = null);
    BandTeamRankingRebuildMetrics RebuildBandTeamRankingsMeasured(
        string bandType,
        int totalChartedSongs,
        int credibilityThreshold,
        double populationMedian,
        BandTeamRankingRebuildOptions? options,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction);
    void PublishCurrentBandTeamRankings();
    void SnapshotBandRankHistory(string bandType, int retentionDays = 365);
    BandRankHistorySnapshotResult SnapshotBandRankHistoryChunked(string bandType, BandRankHistorySnapshotOptions options, long? jobId = null, CancellationToken ct = default);
    BandRankHistoryWideNarrowParitySummary GetBandRankHistoryWideNarrowParity(string bandType, DateOnly snapshotDate, string? rankingScope = null, string? comboId = null, int sampleLimit = 10, bool ensureSchema = true);
    BandRankHistoryV2ParitySummary GetBandRankHistoryV2Parity(string bandType, DateOnly snapshotDate, string? rankingScope = null, string? comboId = null, int sampleLimit = 10, bool ensureSchema = true);
    BandRankHistoryV2LatestParitySummary GetBandRankHistoryV2LatestParity(string bandType, DateOnly snapshotDate, string? rankingScope = null, string? comboId = null, int sampleLimit = 10, bool ensureSchema = true);
    BandRankHistoryV2ReadPreview GetBandRankHistoryV2ReadPreview(string bandType, string teamKey, string? comboId = null, int days = 30, bool ensureSchema = true);
    BandRankHistoryV2BackfillResult BackfillBandRankHistoryV2FromLegacy(string bandType, BandRankHistoryV2BackfillOptions options, CancellationToken ct = default);
    int CleanupBandRankHistoryRetention(string bandType, int retentionDays = 365, int commandTimeoutSeconds = 0, CancellationToken ct = default, int batchSize = 5000, int maxBatches = 1);
    BandRankHistoryJobInfo EnqueueBandRankHistoryJob(long scrapeId, string bandType, DateOnly snapshotDate, string mode, bool coalesceSameDay = true);
    BandRankHistoryJobInfo? GetNextBandRankHistoryJob(
        int maxAttempts = int.MaxValue,
        TimeSpan? retryDelay = null,
        bool requirePublishedScrape = false);
    int RecoverStaleBandRankHistoryJobs(TimeSpan staleAfter, TimeSpan maxCatchupAge);
    bool TryStartBandRankHistoryJob(long jobId, int maxAttempts = int.MaxValue);
    void CompleteBandRankHistoryJob(long jobId, BandRankHistorySnapshotResult result);
    void PauseBandRankHistoryJob(long jobId, string? reason = null);
    void FailBandRankHistoryJob(long jobId, string error);
    BandRankHistoryStatusDto GetBandRankHistoryStatus(string bandType, string? comboId = null);
    (List<BandTeamRankingDto> Entries, int TotalTeams) GetBandTeamRankings(string bandType, string? comboId = null, string rankBy = "adjusted", int page = 1, int pageSize = 50, bool usePublishedSnapshot = false);
    BandTeamRankingDto? GetBandTeamRanking(string bandType, string teamKey, string? comboId = null, bool usePublishedSnapshot = false);
    IReadOnlyList<string> GetBandTeamScopeCombos(string bandType, string teamKey);
    BandTeamRankingDto? GetBandTeamRankingForAccount(string bandType, string accountId, string? comboId = null, string rankBy = "adjusted", bool usePublishedSnapshot = false);
    List<BandRankHistoryDto> GetBandRankHistory(string bandType, string teamKey, string? comboId = null, int days = 30);
    BandRankHistoryDailyWriteResult WriteBandRankHistoryCompactDaily(string bandType, long scrapeId, DateOnly snapshotDate, int commandTimeoutSeconds = 0, CancellationToken ct = default);
    BandRankHistoryPartitionRetentionResult DropExpiredBandRankHistoryPartitions(string bandType, DateOnly today, int retentionDays, CancellationToken ct = default);
    BandSongPerformancesResult GetPublishedBandSongPerformances(string bandType, string teamKey, string? comboId = null);
    BandSongPerformanceExtremesResult GetBandSongPerformanceExtremes(string bandType, string teamKey, string? comboId = null, int limit = 5, BandSongPerformanceReadMode readMode = BandSongPerformanceReadMode.Published);
    (List<SongBandLeaderboardEntryDto> Entries, int TotalEntries) GetSongBandLeaderboard(string songId, string bandType, int limit = 25, int offset = 0, string? comboId = null, bool requireCurrentProjection = false);
    SongBandLeaderboardEntryDto? GetSongBandLeaderboardEntryForAccount(string songId, string bandType, string accountId, string? comboId = null, bool requireCurrentProjection = false);
    Dictionary<string, Dictionary<string, SongBandLeaderboardEntryDto>> GetAllSongBandLeaderboardEntriesForAccount(string accountId) => new(StringComparer.Ordinal);
    SongBandLeaderboardEntryDto? GetSongBandLeaderboardEntryForTeam(string songId, string bandType, string teamKey, string? comboId = null, bool requireCurrentProjection = false);
    IReadOnlyList<string> GetBandLeaderboardSongIds();
    List<BandComboCatalogEntry> GetBandRankingCombos(string bandType, bool usePublishedSnapshot = false);

    // ── API response cache ───────────────────────────────────────────
    PublicationCacheLookup GetCurrentCacheLookup(string cacheKey);
    int PurgeApiResponseCacheKeysWithPrefix(string cacheKeyPrefix);
    PublicationCachedResponse? GetCurrentCachedResponse(string cacheKey);
    (byte[] Json, string ETag)? GetCachedResponse(string cacheKey);
    (byte[] Json, string ETag)? GetCachedResponse(long publicationId, string cacheKey);
    PublicationCachedResponse? GetCachedResponseEntry(
        long publicationId,
        string cacheKey);
    PublicationCachedResponse? TrySetCurrentCachedResponse(
        long expectedPublicationId,
        string cacheKey,
        byte[] json,
        string etag);
    IDisposable AcquirePublicationCacheBuildLease(
        long publicationId,
        bool requireCurrentPublication);
    IDisposable AcquireCurrentPublicationMaintenanceLease(
        long publicationId);
    Task<IMaxScoreMaintenanceLease>
        AcquireMaxScoreMaintenanceLeaseAsync(
            long publicationId,
            CancellationToken ct = default)
        => Task.FromException<IMaxScoreMaintenanceLease>(
            new NotSupportedException(
                "Max-score maintenance leases are not supported by this metadata store."));
    Task<IMaxScoreMaintenanceLease>
        AcquireMaxScoreMaintenanceRollbackLeaseAsync(
            long publicationId,
            CancellationToken ct = default)
        => Task.FromException<IMaxScoreMaintenanceLease>(
            new NotSupportedException(
                "Max-score maintenance rollback leases are not supported by this metadata store."));
    Task<IMaxScoreMaintenanceLease>
        AcquireMaxScoreMaintenanceResumeLeaseAsync(
            long publicationId,
            CancellationToken ct = default)
        => Task.FromException<IMaxScoreMaintenanceLease>(
            new NotSupportedException(
                "Max-score maintenance resume leases are not supported by this metadata store."));
    void BulkSetCachedResponses(
        IEnumerable<(string Key, byte[] Json, string ETag)> entries,
        long? publicationId = null);
    void ClearCachedResponses();

    /// <summary>
    /// Bulk-insert precomputed responses into the staging table
    /// (api_response_cache_staging) without touching the live table.
    /// </summary>
    void BulkSetCachedResponsesStaging(
        IEnumerable<(string Key, byte[] Json, string ETag)> entries,
        long? publicationId = null);
    void BulkSetCachedResponsesStaging(
        IEnumerable<(string Key, byte[] Json, string ETag)> entries,
        long? publicationId,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction);

    /// <summary>
    /// Atomically swap the staging table into the live api_response_cache table.
    /// Runs TRUNCATE live → INSERT INTO live SELECT * FROM staging → TRUNCATE staging
    /// inside a single transaction so the API never sees an empty cache.
    /// </summary>
    void SwapCachedResponsesFromStaging(long? publicationId = null);

    // ── Leaderboard staging ──────────────────────────────────────────

    /// <summary>Stage a chunk of leaderboard entries for later finalization.</summary>
    void StageChunk(long scrapeId, string songId, string instrument,
        IReadOnlyList<(int PageNum, LeaderboardEntry Entry)> entries);

    /// <summary>Insert or update per-leaderboard staging metadata.</summary>
    void UpsertStagingMeta(long scrapeId, string songId, string instrument, StagingMetaUpdate update);

    /// <summary>Get all staging metadata rows for a scrape run.</summary>
    List<StagingMetaRow> GetStagingMeta(long scrapeId);

    /// <summary>Mark a leaderboard's wave 1 or wave 2 as finalized.</summary>
    void MarkWaveFinalized(long scrapeId, string songId, string instrument, int wave);

    /// <summary>Enqueue a deep-scrape job for wave 2 scheduling.</summary>
    void EnqueueDeepScrapeJob(DeepScrapeJobInfo job);

    /// <summary>Get all pending deep-scrape jobs for a scrape run.</summary>
    List<DeepScrapeQueueRow> GetDeepScrapeJobs(long scrapeId, string? status = null);

    /// <summary>Update a deep-scrape job's cursor state.</summary>
    void UpdateDeepScrapeJobCursor(long scrapeId, string songId, string instrument,
        int cursorPage, int currentValidCount);

    /// <summary>Mark a deep-scrape job as complete or failed.</summary>
    void CompleteDeepScrapeJob(long scrapeId, string songId, string instrument, string status);

    /// <summary>Delete old staging/deep-scrape work and abandoned running scrape logs while retaining durable failed candidates.</summary>
    int CleanupAbandonedStaging(long currentScrapeId);

    /// <summary>Delete staged entries for one leaderboard combo.</summary>
    int DeleteStagedEntries(long scrapeId, string songId, string instrument);

    /// <summary>Delete all staged entries for an instrument in one scrape run.</summary>
    int DeleteStagedEntriesForInstrument(long scrapeId, string instrument);

    /// <summary>Mark all songs for an instrument's wave as finalized.</summary>
    void MarkWaveFinalizedForInstrument(long scrapeId, string instrument, int wave);

    /// <summary>Count staged entries for one leaderboard combo.</summary>
    int GetStagedEntryCount(long scrapeId, string songId, string instrument);
}

public sealed record RegisteredBandInfo(
    string SourceId,
    string BandType,
    string TeamKey,
    string BandId,
    DateTime RegisteredAt,
    DateTime? LastActivityAt,
    DateTime? LastMemberSyncAt);

public sealed record SelectedBandRegistrationResult(
    bool Registered,
    string BandId,
    IReadOnlyList<string> MemberAccountIds);

public sealed record RegisteredUserRefreshCoverageInfo(
    int ExpectedScopes,
    int CheckedScopes,
    int MissingScopes,
    DateTime? OldestCheckedAtUtc,
    TimeSpan? OldestCheckedAge,
    int CurrentScrapeCompletions);
