/**
 * Types matching FSTService HTTP API responses.
 * These mirror the DTOs produced by FSTService's ApiEndpoints.
 */

/** Instrument keys as used in the FSTService API (matches C# InstrumentType mapping). */
export type ServerInstrumentKey =
  | 'Solo_Guitar'
  | 'Solo_Bass'
  | 'Solo_Drums'
  | 'Solo_Vocals'
  | 'Solo_PeripheralGuitar'
  | 'Solo_PeripheralBass'
  | 'Solo_PeripheralVocals'
  | 'Solo_PeripheralCymbals'
  | 'Solo_PeripheralDrums';

export const SERVER_INSTRUMENT_KEYS: ServerInstrumentKey[] = [
  'Solo_Guitar',
  'Solo_Bass',
  'Solo_Drums',
  'Solo_Vocals',
  'Solo_PeripheralGuitar',
  'Solo_PeripheralBass',
  'Solo_PeripheralVocals',
  'Solo_PeripheralCymbals',
  'Solo_PeripheralDrums',
];

export const SERVER_INSTRUMENT_LABELS: Record<ServerInstrumentKey, string> = {
  Solo_Guitar: 'Lead',
  Solo_Bass: 'Bass',
  Solo_Drums: 'Drums',
  Solo_Vocals: 'Tap Vocals',
  Solo_PeripheralGuitar: 'Pro Lead',
  Solo_PeripheralBass: 'Pro Bass',
  Solo_PeripheralVocals: 'Karaoke',
  Solo_PeripheralCymbals: 'Pro Drums + Cymbals',
  Solo_PeripheralDrums: 'Pro Drums',
};

export type SoloFamilyScopeId = 'pad' | 'pro_strings' | 'pro_vocals' | 'pro_drums';

export const SOLO_FAMILY_SCOPE_IDS: SoloFamilyScopeId[] = ['pad', 'pro_strings', 'pro_vocals', 'pro_drums'];

export const SOLO_FAMILY_SCOPE_LABELS: Record<SoloFamilyScopeId, string> = {
  pad: 'Pad',
  pro_strings: 'Pro Strings',
  pro_vocals: 'Pro Vocals',
  pro_drums: 'Pro Drums',
};

export function soloFamilyScopeLabel(scopeId: SoloFamilyScopeId): string {
  return SOLO_FAMILY_SCOPE_LABELS[scopeId] ?? scopeId;
}

/** Look up the display label for a server instrument key. */
export function serverInstrumentLabel(key: ServerInstrumentKey): string {
  return SERVER_INSTRUMENT_LABELS[key] ?? key;
}

// Convenience aliases used by web layer
export const INSTRUMENT_KEYS = SERVER_INSTRUMENT_KEYS;
export const INSTRUMENT_LABELS = SERVER_INSTRUMENT_LABELS;

/** The preferred default instrument when none is specified. */
export const DEFAULT_INSTRUMENT: ServerInstrumentKey = 'Solo_Guitar';

export type SongDifficulty = {
  guitar?: number;
  bass?: number;
  drums?: number;
  vocals?: number;
  proGuitar?: number;
  proBass?: number;
  proDrums?: number;
  proCymbals?: number;
  proVocals?: number;
};

export const SERVER_SONG_DIFFICULTY_KEYS: Record<ServerInstrumentKey, keyof SongDifficulty> = {
  Solo_Guitar: 'guitar',
  Solo_Bass: 'bass',
  Solo_Drums: 'drums',
  Solo_Vocals: 'vocals',
  Solo_PeripheralGuitar: 'proGuitar',
  Solo_PeripheralBass: 'proBass',
  Solo_PeripheralVocals: 'proVocals',
  Solo_PeripheralCymbals: 'proCymbals',
  Solo_PeripheralDrums: 'proDrums',
};

export function isChartedServerDifficulty(value: number | null | undefined): value is number {
  return typeof value === 'number' && Number.isFinite(value) && value >= 0 && value !== 99;
}

/** Song as returned by the FSTService /api/songs endpoint. */
export type ServerSong = {
  songId: string;
  title: string;
  artist: string;
  album?: string;
  year?: number;
  tempo?: number;
  /** Lead instrument signature: "Guitar" or "Keyboard". Controls lead/pro-lead icon variant. */
  sig?: string;
  /** Song duration in seconds, from Epic's spark-tracks `dn` field. Null when missing or 0. */
  durationSeconds?: number;
  albumArt?: string;
  genres?: string[];
  /** Chart-derived double-kick support; null/absent for unclassified generations. */
  doubleBassSupported?: boolean | null;
  difficulty?: SongDifficulty;
  maxScores?: Partial<Record<ServerInstrumentKey, number>>;
  pathsGeneratedAt?: string;
  pathArtifactGenerationId?: string;
  pathExpectedInstruments?: ServerInstrumentKey[];
  pathChoptVersion?: string;
  pathChoptBinarySha256?: string;
  pathGenerationProfile?: string;
  /**
   * Optional compatibility marker for songs whose live catalog metadata is
   * ahead of the published leaderboard state. `/api/songs` already serves
   * live metadata, album art, max scores, and generated path metadata
   * immediately; a song awaiting leaderboard publication may therefore still
   * carry `maxScores` and `pathArtifactGenerationId`.
   */
  awaitingPublication?: boolean;
  /** Population tiers per instrument for client-side filtered-total computation. */
  populationTiers?: Partial<Record<ServerInstrumentKey, PopulationTierData>> | null;
};

export function getServerSongInstrumentDifficulty(
  song: ServerSong,
  instrument: ServerInstrumentKey | null | undefined,
): number | undefined {
  if (!instrument) return undefined;

  const difficultyKey = SERVER_SONG_DIFFICULTY_KEYS[instrument];
  const difficulty = song.difficulty?.[difficultyKey];
  return isChartedServerDifficulty(difficulty) ? difficulty : undefined;
}

export function serverSongSupportsInstrument(
  song: ServerSong,
  instrument: ServerInstrumentKey | null | undefined,
): boolean {
  return getServerSongInstrumentDifficulty(song, instrument) != null;
}

/** Song as returned by the /api/shop endpoint (enriched with catalog metadata). */
export type ShopSong = {
  songId: string;
  title: string;
  artist: string;
  year?: number;
  albumArt?: string;
  shopUrl: string;
  leavingTomorrow?: boolean;
  isNew?: boolean;
};

export type ShopResponse = {
  songs: ShopSong[];
  newSongs?: string[];
  lastUpdated?: string;
};

/** Minimal song shape for display purposes (album art required). */
export type SongDisplay = Pick<ServerSong, 'title' | 'artist' | 'year'> & { albumArt: string };

/**
 * Compatibility response for songs ahead of the current publication (GET
 * /api/songs/incoming). The live `/api/songs` catalog already serves album art,
 * max scores, and generated path metadata immediately; `awaitingPublication`
 * remains optional because released clients still consume this response.
 */
export type IncomingSongsResponse = {
  count: number;
  publishedPublicationId?: number | null;
  songs: ServerSong[];
};

export type SongsResponse = {
  count: number;
  currentSeason?: number;
  songs: ServerSong[];
};

export type ArtworkSyncItem = {
  songId: string;
  raw: string;
  sha256: string;
  bytes: number;
  contentType: string;
  url: string;
};

export type ArtworkSyncDomain = {
  schemaVersion: number;
  status: 'ready' | 'partial' | 'unavailable';
  totalCount: number;
  readyCount: number;
  reset: boolean;
  items: ArtworkSyncItem[];
  removed: string[];
};

export type SyncResponse = {
  syncVersion: number;
  appVersion: string;
  cursor: string;
  domains: {
    artwork: ArtworkSyncDomain;
  } & Record<string, object>;
};

export type OfflineSyncDomainId = 'offline-meta' | 'offline-dir' | 'offline-boards' |
  'offline-bandboards' | 'offline-rankings' | 'offline-profiles';
export type OfflineShard = { key: string; sha256: string; wireBytes: number; rawBytes: number; rows: number };
export type OfflineSyncManifest = {
  schemaVersion: number;
  status: 'ready' | 'building' | 'not_registered' | 'unavailable';
  reset: boolean;
  purge: boolean;
  publicationId: number | null;
  dirEpoch: number | null;
  position: string | null;
  minIntervalSec: number;
  retryAfterSec: number | null;
  shards: OfflineShard[];
  removed: string[];
};
export type OfflineSyncResponse = {
  syncVersion: number;
  appVersion: string;
  cursor: string;
  domains: Partial<Record<OfflineSyncDomainId, OfflineSyncManifest>>;
};

export type MemberScoreFilterResponse = {
  count: number;
  songIds: string[];
  hasAccountIds?: string[];
  missingAccountIds?: string[];
  instruments?: ServerInstrumentKey[];
};

export type PathDataNote = {
  beat: number;
  seconds?: number;
  isSpNote: boolean;
  frets: {
    green?: number;
    red?: number;
    yellow?: number;
    blue?: number;
    orange?: number;
    open?: number;
  };
};

export type PathStartNote = {
  beat: number;
  seconds?: number;
  cumulativeScore: number;
  noteValue: number;
  odPercent: number;
  isSpGranting: boolean;
};

export type PathActivation = {
  startBeat: number;
  endBeat: number;
  startSeconds?: number;
  endSeconds?: number;
  scoreBeforeActivation?: number;
  /** Required by schema v2; absent on legacy artifacts. */
  instruction?: string;
  /** Required by schema v2; the chart point that triggers activation. */
  activationBeat?: number;
  activationSeconds?: number;
  /** Required by schema v2; the note anchoring the textual instruction. */
  anchorBeat?: number;
  anchorSeconds?: number;
  beatsAfterAnchor?: number;
  /** Required by schema v2 as a fraction in the inclusive range 0..1. */
  odAtActivation?: number;
  startNotes?: PathStartNote[];
};

export type PathDataResponse = {
  schemaVersion?: number;
  songName: string;
  artist: string;
  charter: string;
  difficulty: string;
  totalScore: number;
  pathSummary: string;
  activations: PathActivation[];
  notes: PathDataNote[];
  spPhrases: unknown[];
  measures: unknown[];
  bpms: unknown[];
  timeSignatures: unknown[];
};

// ─── WebSocket notification types ──────────────────────────────

export type ShopChangedMessage = {
  type: 'shop_changed';
  added: ShopSong[];
  removed: string[];
  total: number;
  leavingTomorrow: string[];
  newSongs?: string[];
};

export type ShopSnapshotMessage = {
  type: 'shop_snapshot';
  songs: ShopSong[];
  total: number;
  leavingTomorrow: string[];
  newSongs?: string[];
};

export type NotificationFeedChangedMessage = {
  type: 'notification_feed_changed';
  at: string;
};

export type SyncProgressMessage = {
  type: 'sync_progress';
  accountId: string;
  phase: 'queued' | 'backfill' | 'history' | 'rivals' | 'postscrape' | 'complete' | 'error';
  itemsCompleted: number;
  totalItems: number;
  displayItemsCompleted?: number | null;
  displayTotalItems?: number | null;
  entriesFound: number;
  currentSongName?: string;
  seasonsQueried?: number;
  rivalsFound?: number;
  elapsedSeconds?: number;
  /** Whether the adaptive limiter has significantly reduced DOP (CDN throttle). */
  isThrottled?: boolean;
  /** Status key for throttle reason (e.g. "throttle_cdn_busy"). Frontend translates locally. */
  throttleStatusKey?: string;
  /** True when sync is complete and global ranks have not yet been recalculated. */
  pendingRankUpdate?: boolean;
  /** True when this is a silent refresh for a profile that completed its initial sync previously. */
  backgroundRefresh?: boolean;
  /** Estimated minutes until next global ranking pass. */
  estimatedRankUpdateMinutes?: number;
  /** Status key for CDN probe state (e.g. "probe_retrying", "probe_waiting"). */
  probeStatusKey?: string;
  /** Seconds until next probe retry (during probe_waiting state). */
  nextRetrySeconds?: number;
  /** Current probe attempt number (1-based). */
  probeAttempt?: number;
};

export type SongsChangedMessage = {
  type: 'songs_changed';
  total: number;
  added?: number;
  removed?: number;
  changed?: number;
  publishedTotal?: number | null;
  awaitingPublication?: number | null;
  at: string;
};

export type ScoresChangedMessage = {
  type: 'scores_changed';
  scrapeId?: number;
  at: string;
};

export type WsNotificationMessage =
  | ShopChangedMessage
  | ShopSnapshotMessage
  | SyncProgressMessage
  | SongsChangedMessage
  | ScoresChangedMessage
  | NotificationFeedChangedMessage
  | { type: 'backfill_complete' }
  | { type: 'history_recon_complete' }
  | { type: 'rivals_complete' };

export type ImprovementNotificationEventPayload = {
  eventKind?: string | null;
  instrument?: ServerInstrumentKey | null;
  metric?: string | null;
  oldNumeric?: number | null;
  newNumeric?: number | null;
  oldRank?: number | null;
  newRank?: number | null;
  oldLabel?: string | null;
  newLabel?: string | null;
  oldFullCombo?: boolean | null;
  newFullCombo?: boolean | null;
  oldStars?: number | null;
  newStars?: number | null;
  comboLabel?: string | null;
  scopeLabel?: string | null;
  rankingScope?: string | null;
  scopeComboId?: string | null;
  comboId?: string | null;
  /** When this event was first detected; carried-forward events keep their original time. */
  detectedAt?: string | null;
};

export type ImprovementNotificationPayload = Record<string, unknown> & {
  coalescedGroup?: string | null;
  coalescedEventCount?: number | null;
  coalescedEventKinds?: string[] | null;
  coalescedInstruments?: ServerInstrumentKey[] | null;
  coalescedEvents?: ImprovementNotificationEventPayload[] | null;
  oldFullCombo?: boolean | null;
  newFullCombo?: boolean | null;
  oldStars?: number | null;
  newStars?: number | null;
};

export type ImprovementNotificationDto = {
  eventId: number;
  notificationGuid: string;
  runId?: number | null;
  accountId?: string | null;
  bandSubjectId?: number | null;
  bandType?: BandType | null;
  teamKey?: string | null;
  eventKind: string;
  songId?: string | null;
  instrument?: ServerInstrumentKey | null;
  rankingScope?: string | null;
  comboId?: string | null;
  metric?: string | null;
  oldNumeric?: number | null;
  newNumeric?: number | null;
  oldRank?: number | null;
  newRank?: number | null;
  payload?: ImprovementNotificationPayload | null;
  detectedAt: string;
  expiresAt: string;
};

export type ImprovementNotificationsEnvelope = {
  generatedAt: string;
  expiresAfterHours: number;
  sourceRunId?: number | null;
  sourceCompletedAt?: string | null;
  notificationsGenerated?: boolean | null;
  items: ImprovementNotificationDto[];
};

export type LeaderboardEntry = {
  accountId: string;
  displayName?: string;
  score: number;
  rank: number;
  localRank?: number | null;
  apiRank?: number | null;
  rankSource?: 'computed' | 'choptExact' | 'epic' | 'localFiltered' | 'stored' | string;
  percentile?: number;
  accuracy?: number;
  isFullCombo?: boolean;
  stars?: number;
  season?: number;
  difficulty?: number;
};

export type LeaderboardResponse = {
  songId: string;
  instrument: string;
  showLeaderboardEntryTotals?: boolean;
  count: number;
  totalEntries: number;
  localEntries: number;
  entries: LeaderboardEntry[];
};

export type LeaderboardRankOffsetsResponse = {
  songId: string;
  instrument: string;
  maxScore: number;
  minLeewayTenths: number;
  maxLeewayTenths: number;
  stepTenths: number;
  removed: number[];
  exact: boolean[];
  generatedAt?: string;
};

export type PlayerScore = {
  songId: string;
  songTitle?: string;
  songArtist?: string;
  instrument: string;
  score: number;
  rank: number;
  /** Player's position within locally-stored data (ROW_NUMBER over our DB). */
  localRank?: number;
  percentile?: number;
  accuracy?: number;
  isFullCombo?: boolean;
  stars?: number;
  season?: number;
  difficulty?: number;
  endTime?: string;
  totalEntries?: number;
  /** ISO 8601 timestamp of the most recent score_history entry (any leeway). */
  lastPlayedAt?: string;
  /** ISO 8601 timestamp of the most recent *valid* score_history entry (respects CHOpt threshold). */
  validLastPlayedAt?: string;
  /** Minimum leeway (%) at which this score is considered valid. Null if no max-score data. */
  minLeeway?: number | null;
  /** Historical valid scores sorted by score DESC, each with its own minLeeway + rankTiers. */
  validScores?: ValidScoreVariant[] | null;
  // Legacy fields (kept for backward compat with live-fallback path)
  isValid?: boolean | null;
  validScore?: number | null;
  validRank?: number | null;
  validAccuracy?: number | null;
  validIsFullCombo?: boolean | null;
  validStars?: number | null;
  validTotalEntries?: number | null;
};

export type SelectedMemberSongScore = PlayerScore & {
  accountId: string;
  displayName?: string | null;
};

export type SelectedMemberSongScoresResponse = {
  songId: string;
  scores: SelectedMemberSongScore[];
};

/** A historical valid score with metadata for client-side leeway filtering. */
export type ValidScoreVariant = {
  score: number;
  accuracy?: number | null;
  fc?: boolean | null;
  stars?: number | null;
  /** Minimum leeway (%) at which this fallback score is considered valid. */
  minLeeway: number;
  /** Rank changepoints: at each leeway threshold, what rank this score would have. */
  rankTiers?: RankTier[] | null;
};

/** A single changepoint in a fallback score's rank curve. */
export type RankTier = {
  leeway: number;
  rank: number;
};

/** Population tier data for a single (songId, instrument) pair. */
export type PopulationTierData = {
  /** Count of entries always below the threshold band (score ≤ 0.95 × maxScore). */
  baseCount: number;
  /** Changepoints where the filtered total increments as leeway increases. */
  tiers: PopulationTier[];
};

/** A single changepoint in the population tier curve. */
export type PopulationTier = {
  leeway: number;
  total: number;
};

export type PlayerResponse = {
  accountId: string;
  displayName: string;
  totalScores: number;
  scores: PlayerScore[];
  status?: 'syncing';
  notYetPublished?: boolean;
};

export type AccountSearchResult = {
  accountId: string;
  displayName: string;
};

export type AccountSearchResponse = {
  results: AccountSearchResult[];
};

export type AccountNameRefreshResponse = {
  changed: number;
  unchanged: number;
  failed: number;
  missing: number;
  names: Record<string, string>;
  changedAccountIds: string[];
};

export type ScrapeProgress = {
  isRunning: boolean;
  phase?: string;
  current?: number;
  total?: number;
  percent?: number;
};

export type FirstSeenEntry = {
  songId: string;
  firstSeenSeason: number;
  estimatedSeason?: number;
  calculationVersion?: number;
};

export type FirstSeenResponse = {
  count: number;
  songs: FirstSeenEntry[];
};

export type LeaderboardPopulationEntry = {
  songId: string;
  instrument: string;
  totalEntries: number;
};

export type TrackPlayerResponse = {
  accountId: string;
  displayName: string;
  trackingStarted: boolean;
  backfillStatus: string;
  backfillKicked: boolean;
  syncDeferred?: boolean;
  backgroundRefresh?: boolean;
  deferredReason?: string | null;
  pendingRankUpdate?: boolean;
};

export type SyncStatusResponse = {
  accountId: string;
  isTracked: boolean;
  backgroundRefresh?: boolean;
  pendingRankUpdate?: boolean;
  backfill: {
    status: string;
    songsChecked: number;
    totalSongsToCheck: number;
    displaySongsChecked?: number | null;
    displayTotalSongs?: number | null;
    entriesFound: number;
    currentSongName?: string;
    startedAt: string | null;
    completedAt: string | null;
    rankingsPending?: boolean;
    deferredReason?: string | null;
  } | null;
  historyRecon: {
    status: string;
    songsProcessed: number;
    totalSongsToProcess: number;
    seasonsQueried: number;
    historyEntriesFound: number;
    currentSongName?: string;
    startedAt: string | null;
    completedAt: string | null;
  } | null;
  rivals: {
    status: string;
    combosComputed: number;
    totalCombosToCompute: number;
    rivalsFound: number;
    startedAt: string | null;
    completedAt: string | null;
  } | null;
  postScrape?: {
    status: string;
    itemsCompleted: number;
    totalItems: number;
    entriesFound: number;
    currentSongName?: string | null;
  } | null;
};

export type BandSyncStatusResponse = {
  bandId: string;
  bandType: BandType;
  teamKey: string;
  isTracked: boolean;
  processing: {
    status: string;
    lookupsChecked: number;
    totalLookupsToCheck: number;
    entriesFound: number;
    startedAt: string | null;
    completedAt: string | null;
    lastResumedAt?: string | null;
  } | null;
};

export type PublicationResponse = {
  contractVersion: number;
  publicationId: number;
  previousPublicationId: number | null;
  publishedScrapeId: number;
  publishedAt: string | null;
  readyForPinning: boolean;
  pinningEnabled: boolean;
  unreadySurfaces: Array<{
    surface: string;
    reasons: string[];
  }>;
};

export type FeatureFlagsResponse = {
  appManual: boolean;
  feedback: boolean;
};

export type FeedbackKind = 'bug' | 'feature';

export type FeedbackPlatform =
  | 'web'
  | 'ios'
  | 'ipados'
  | 'macos'
  | 'iphone-duo'
  | 'android'
  | 'windows';

export type FeedbackSubmissionAccepted = {
  id: string;
  status: 'queued';
};

export type FeedbackSubmissionStatus = 'queued' | 'processing' | 'submitted' | 'failed';

export type FeedbackAttachmentStatus = {
  name: string;
  kind: 'image' | 'video';
  outcome: 'pending' | 'attached' | 'transcoded' | 'skipped';
  note?: string;
};

export type FeedbackStatusResponse = {
  id: string;
  status: FeedbackSubmissionStatus;
  issueNumber?: number;
  error?: string;
  attachments: FeedbackAttachmentStatus[];
};

export type FeedbackErrorResponse = {
  error: string;
  code:
    | 'invalid_form'
    | 'invalid_kind'
    | 'invalid_platform'
    | 'title_required'
    | 'description_required'
    | 'field_too_long'
    | 'too_many_attachments'
    | 'unsupported_media'
    | 'feedback_disabled'
    | 'payload_too_large'
    | 'feedback_busy'
    | string;
  maxBytes?: number;
};

export type ServiceInfoSubphaseProgress = {
  schemaVersion: number;
  id: string | null;
  epoch: number;
  sequence: number;
  kind: 'exact' | 'indeterminate' | 'not_applicable' | string;
  unitsKind?: string | null;
  unitsCompleted?: number | null;
  unitsTotal?: number | null;
  unitsTotalFinal: boolean;
  percent?: number | null;
  startedAt?: string | null;
  lastProgressAt?: string | null;
};

export type ServiceInfoPhaseAttemptProgress = {
  schemaVersion: number;
  attemptedThisPass: number;
  retryableUnavailableThisPass: number;
};

export type ServiceInfoResponse = {
  contractVersion?: 2 | number;
  phasePlan?: {
    version: string;
    subphaseCatalogVersion?: string;
    phases: ServiceInfoPhaseDescriptor[];
  };
  catalog?: {
    syncIntervalSeconds: number;
    live: {
      version?: number | null;
      songCount?: number | null;
      capturedAt?: string | null;
    };
    published: {
      publicationId?: number | null;
      version?: number | null;
      songCount?: number | null;
      capturedAt?: string | null;
    };
    working?: {
      publicationId?: number | null;
      version?: number | null;
      songCount?: number | null;
    } | null;
    awaitingPublication: number | null;
    addedAwaitingPublication: number | null;
    changedAwaitingPublication: number | null;
    removedAwaitingPublication: number | null;
    pathGenerationPending: number;
    pathGenerationReviewRequired: number;
  };
  lastCompletedUpdate: {
    scrapeId?: number;
    startedAt: string;
    completedAt: string | null;
    publishedAt?: string | null;
    bestEffortFailureCount?: number;
    bestEffortFailedPhases?: string[];
  } | null;
  currentUpdate: {
    status: 'idle' | 'updating' | 'failed' | 'stalled';
    scrapeId?: number | null;
    startedAt: string | null;
    phase: string | null;
    subOperation: string | null;
    detail?: string | null;
    updatedAt?: string | null;
    endedAt?: string | null;
    progressPercent?: number | null;
    elapsedSeconds?: number | null;
    estimatedRemainingSeconds?: number | null;
    contractVersion?: 2 | number;
    operationId?: string | null;
    phaseId?: string | null;
    phaseStatus?: string | null;
    subphaseId?: string | null;
    phasePlanVersion?: string | null;
    phaseOrdinal?: number | null;
    phaseAttempt?: number | null;
    unitsKind?: string | null;
    unitsCompleted?: number | null;
    unitsTotal?: number | null;
    unitsTotalFinal?: boolean | null;
    phasePercent?: number | null;
    overallPercentKind?: 'indeterminate' | 'historical_phase_durations' | string;
    overallPercent?: number | null;
    overallModelVersion?: string | null;
    etaLowerSeconds?: number | null;
    etaUpperSeconds?: number | null;
    etaConfidence?: 'low' | 'medium' | 'high' | string | null;
    etaSampleCount?: number | null;
    subphaseProgress?: ServiceInfoSubphaseProgress | null;
    attemptProgress?: ServiceInfoPhaseAttemptProgress | null;
    heartbeatAt?: string | null;
    lastProgressAt?: string | null;
    branches?: Array<{
      id: string;
      status: string;
      startedAtUtc?: string | null;
      completedAtUtc?: string | null;
      completed?: number | null;
      total?: number | null;
      message?: string | null;
    }> | null;
  };
  activeScrapeId?: number | null;
  publishedScrapeId?: number | null;
  publication?: {
    publishedScrapeId: number | null;
    publishedAt: string | null;
    publicReadsFrozen: boolean;
    frozenAt: string | null;
    frozenScrapeId: number | null;
    freezeReason: string | null;
  };

  workerStatus: {
    workerKey: string;
    status: 'online' | 'offline' | 'stale' | 'starting' | 'stopping' | 'unknown' | string;
    rawStatus?: string | null;
    mode?: string | null;
    instanceId?: string | null;
    startedAt?: string | null;
    lastHeartbeatAt?: string | null;
    lastStatusChangeAt?: string | null;
    heartbeatAgeSeconds?: number | null;
    staleAfterSeconds?: number | null;
    message?: string | null;
    currentOperation?: ServiceInfoWorkerOperation | null;
    lastOperation?: ServiceInfoWorkerOperation | null;
  } | null;
  rolloutReadOnlyStartup?: boolean;
  postgresDefaultTransactionReadOnly?: boolean;
  postgresConnectionTarget?: {
    host: string;
    port: number;
    database: string;
    username: string;
    defaultTransactionReadOnlyOption: boolean;
  };
  serviceInstance?: {
    nonce: string;
    hostName: string;
    processId: number;
    startedAtUtc: string;
  };
  readOnlyViolationDetected?: boolean;
  startup?: StartupPublicationReadOnlyStatus;
  nextScheduledUpdateAt: string | null;
};

export type StartupPublicationReadOnlyStatus = {
  state: 'initializing' | 'ready' | 'degraded_read_only';
  readServingReady: boolean;
  mutationReady: boolean;
  reason?: string | null;
  diagnostics: { publicationId: number; code: string }[];
  warnings: { publicationId: number; code: string }[];
};

export type ServiceReadinessResponse = {
  status: 'Healthy' | 'Degraded' | 'Unhealthy';
  startup: StartupPublicationReadOnlyStatus | null;
  checks: Record<string, {
    status: 'Healthy' | 'Degraded' | 'Unhealthy';
    description: string | null;
  }>;
};

export type ServiceInfoPhaseDescriptor = {
  id: string;
  label: string;
  legacyPhase: string;
  ordinal: number;
  defaultUnitsKind?: string | null;
  reserved?: boolean;
};

export type ServiceInfoWorkerOperation = {
  contractVersion?: 2 | number;
  operationKey: string;
  operationLabel: string;
  status: 'running' | 'completed' | 'failed' | 'cancelled' | 'skipped' | string;
  scrapeId?: number | null;
  phase?: string | null;
  subOperation?: string | null;
  detail?: string | null;
  startedAt?: string | null;
  updatedAt?: string | null;
  endedAt?: string | null;
  progressPercent?: number | null;
  elapsedSeconds?: number | null;
  estimatedRemainingSeconds?: number | null;
  operationId?: string | null;
  phaseId?: string | null;
  phaseStatus?: string | null;
  subphaseId?: string | null;
  phasePlanVersion?: string | null;
  phaseOrdinal?: number | null;
  phaseAttempt?: number | null;
  unitsKind?: string | null;
  unitsCompleted?: number | null;
  unitsTotal?: number | null;
  unitsTotalFinal?: boolean | null;
  phasePercent?: number | null;
  overallPercentKind?: 'indeterminate' | 'historical_phase_durations' | string;
  overallPercent?: number | null;
  overallModelVersion?: string | null;
  etaLowerSeconds?: number | null;
  etaUpperSeconds?: number | null;
  etaConfidence?: 'low' | 'medium' | 'high' | string | null;
  etaSampleCount?: number | null;
  heartbeatAt?: string | null;
  lastProgressAt?: string | null;
  subphaseProgress?: ServiceInfoSubphaseProgress | null;
  attemptProgress?: ServiceInfoPhaseAttemptProgress | null;
};

/** Score history entry as returned by /api/player/{id}/history. */
export type ServerScoreHistoryEntry = {
  songId: string;
  instrument: string;
  oldScore?: number;
  newScore: number;
  oldRank?: number;
  newRank: number;
  accuracy?: number;
  isFullCombo?: boolean;
  stars?: number;
  percentile?: number;
  season?: number;
  scoreAchievedAt?: string;
  seasonRank?: number;
  allTimeRank?: number;
  difficulty?: number;
  changedAt: string;
};

export type PlayerHistoryResponse = {
  accountId: string;
  count: number;
  history: ServerScoreHistoryEntry[];
  status?: 'syncing';
  notYetPublished?: boolean;
};

/** Leaderboard data for all instruments on one song. */
export type AllLeaderboardsResponse = {
  songId: string;
  showLeaderboardEntryTotals?: boolean;
  instruments: {
    instrument: string;
    count: number;
    totalEntries: number;
    localEntries: number;
    entries: LeaderboardEntry[];
  }[];
};

/** A single leeway breakpoint tier with pre-computed statistics. */
export type PlayerStatsTier = {
  minLeeway: number | null;
  songsPlayed: number;
  overThresholdCount: number;
  fcCount: number;
  fcPercent: number;
  goldStarCount: number;
  fiveStarCount: number;
  fourStarCount: number;
  threeStarCount: number;
  twoStarCount: number;
  oneStarCount: number;
  avgAccuracy: number;
  bestAccuracy: number;
  averageStars: number;
  avgScore: number;
  totalScore: number;
  completionPercent: number;
  bestRank: number;
  bestRankSongId?: string | null;
  percentileDist?: string | null;
  avgPercentile?: string | null;
  overallPercentile?: string | null;
  topSongs?: string | null;
  bottomSongs?: string | null;
  bestRankInstrument?: string | null;
};

export type PlayerStatsInstrument = {
  instrument: string;
  tiers: PlayerStatsTier[];
};

export type PlayerStatsResponse = {
  accountId: string;
  totalSongs: number;
  instruments: PlayerStatsInstrument[];
  compositeRanks?: CompositeRanks | null;
  familyRanks?: SoloFamilyRanksByScope | null;
  instrumentRanks?: InstrumentRankEntry[] | null;
  bands?: PlayerBandsResponse | null;
};

export type PlayerBandType = 'Band_Duets' | 'Band_Trios' | 'Band_Quad';

export type PlayerBandMember = {
  accountId: string;
  displayName?: string | null;
  instruments: ServerInstrumentKey[];
  score?: number | null;
  accuracy?: number | null;
  isFullCombo?: boolean | null;
  stars?: number | null;
  difficulty?: number | null;
  season?: number | null;
};

export type PlayerBandEntry = {
  bandId?: string | null;
  teamKey: string;
  bandType: PlayerBandType;
  appearanceCount?: number | null;
  members: PlayerBandMember[];
};

export type BandConfiguration = {
  rawInstrumentCombo: string;
  comboId: string;
  instruments: ServerInstrumentKey[];
  assignmentKey: string;
  appearanceCount: number;
  memberInstruments: Record<string, ServerInstrumentKey>;
};

export type SongBandLeaderboardEntry = {
  bandId: string;
  bandType: PlayerBandType;
  teamKey: string;
  comboId?: string | null;
  members: PlayerBandMember[];
  score: number;
  rank: number;
  percentile?: number;
  accuracy?: number;
  isFullCombo?: boolean;
  stars?: number;
  season?: number;
  difficulty?: number;
  endTime?: string | null;
};

export type SongBandLeaderboardResponse = {
  songId: string;
  bandType: PlayerBandType;
  showLeaderboardEntryTotals?: boolean;
  count: number;
  totalEntries: number;
  localEntries: number;
  entries: SongBandLeaderboardEntry[];
  selectedPlayerEntry?: SongBandLeaderboardEntry | null;
  selectedBandEntry?: SongBandLeaderboardEntry | null;
};

export type AllSongBandLeaderboardsResponse = {
  songId: string;
  showLeaderboardEntryTotals?: boolean;
  bands: Array<Omit<SongBandLeaderboardResponse, 'songId'>>;
};

export type PlayerBandGroup = {
  totalCount: number;
  entries: PlayerBandEntry[];
};

export type PlayerBandsResponse = {
  all: PlayerBandGroup;
  duos: PlayerBandGroup;
  trios: PlayerBandGroup;
  quads: PlayerBandGroup;
};

export type PlayerBandListGroup = keyof PlayerBandsResponse;

export type PlayerBandTypeResponse = {
  accountId: string;
  bandType: PlayerBandType;
  comboId?: string | null;
  totalCount: number;
  entries: PlayerBandEntry[];
};

export type PlayerBandListResponse = {
  accountId: string;
  group: PlayerBandListGroup;
  totalCount: number;
  entries: PlayerBandEntry[];
};

/** Flat composite rank numbers embedded in the stats response. */
export type CompositeRanks = {
  adjusted: number;
  weighted?: number | null;
  fcRate?: number | null;
  totalScore?: number | null;
  maxScore?: number | null;
};

export type SoloFamilyRanks = CompositeRanks & {
  scopeId: SoloFamilyScopeId;
  songsPlayed?: number;
  totalChartedSongs?: number;
  coverage?: number;
  fullComboCount?: number;
  totalRankedAccounts?: number;
};

export type SoloFamilyRanksByScope = Partial<Record<SoloFamilyScopeId, SoloFamilyRanks>>;

/** Canonical per-instrument ranks. `tiers` is retained as an empty compatibility field. */
export type InstrumentRankEntry = {
  ins: string;
  totalRanked: number;
  base: InstrumentRankBase;
  tiers: [];
};

/** Canonical base rank values. */
export type InstrumentRankBase = {
  adjusted: number;
  weighted: number;
  fcRate: number;
  totalScore: number;
  maxScore: number;
};

// ─── Rivals types ──────────────────────────────────────────────

export type RivalComboSummary = {
  combo: string;
  aboveCount: number;
  belowCount: number;
};

export type RivalsOverviewResponse = {
  accountId: string;
  computedAt: string | null;
  combos: RivalComboSummary[];
};

export type RivalSummary = {
  accountId: string;
  displayName: string | null;
  rivalScore: number;
  sharedSongCount: number;
  aheadCount: number;
  behindCount: number;
  avgSignedDelta: number;
};

export type RivalsListResponse = {
  combo: string;
  above: RivalSummary[];
  below: RivalSummary[];
};

// ─── Leaderboard Rivals types ──────────────────────────────────

/** A leaderboard rival — extends RivalSummary with rank context. */
export type LeaderboardRivalSummary = {
  accountId: string;
  displayName: string | null;
  sharedSongCount: number;
  aheadCount: number;
  behindCount: number;
  avgSignedDelta: number;
  /** The rival's rank on this instrument/method. */
  leaderboardRank: number;
  /** The logged-in user's rank for context. */
  userLeaderboardRank: number;
};

/** Response from GET /api/player/{accountId}/leaderboard-rivals/{instrument}. */
export type LeaderboardRivalsListResponse = {
  instrument: string;
  rankBy: string;
  userRank: number | null;
  above: LeaderboardRivalSummary[];
  below: LeaderboardRivalSummary[];
};

// ─── Rankings types ────────────────────────────────────────────

/** Ranking metric used for sorting. */
export type RankingMetric = 'adjusted' | 'weighted' | 'fcrate' | 'totalscore' | 'maxscore';

export type BandRankingMetric = Exclude<RankingMetric, 'maxscore'>;

export type BandType = 'Band_Duets' | 'Band_Trios' | 'Band_Quad';

export type BandTeamMember = {
  accountId: string;
  displayName?: string | null;
};

export type BandRankingEntry = {
  bandId: string;
  comboId?: string | null;
  teamKey: string;
  teamMembers: BandTeamMember[];
  members?: PlayerBandMember[];
  configurations?: BandConfiguration[];
  songsPlayed: number;
  totalChartedSongs: number;
  coverage: number;
  rawSkillRating: number;
  adjustedSkillRating: number;
  adjustedSkillRank: number;
  weightedRating: number;
  weightedRank: number;
  fcRate: number;
  fcRateRank: number;
  totalScore: number;
  totalScoreRank: number;
  avgAccuracy: number;
  fullComboCount: number;
  avgStars: number;
  bestRank: number;
  avgRank: number;
  rawWeightedRating: number | null;
  computedAt: string;
};

export type BandRankingsPageResponse = {
  bandType: BandType;
  comboId?: string | null;
  rankBy: BandRankingMetric;
  page: number;
  pageSize: number;
  totalTeams: number;
  entries: BandRankingEntry[];
  selectedPlayerEntry?: BandRankingEntry | null;
  selectedBandEntry?: BandRankingEntry | null;
};

export type BandRankingDto = BandRankingEntry & {
  bandType: BandType;
  comboId?: string | null;
  totalRankedTeams: number;
};

export type BandDetailResponse = {
  band: PlayerBandEntry;
  ranking?: BandRankingDto | null;
  configurations?: BandConfiguration[];
};

export type BandSearchRankBy = BandRankingMetric | 'appearance';

export type BandSearchCandidate = {
  accountId: string;
  displayName?: string | null;
};

export type BandSearchTerm = {
  text: string;
  matchKind: 'explicit' | 'exact' | 'prefix' | 'contains' | string;
  candidates: BandSearchCandidate[];
};

export type BandSearchInterpretation = {
  id: number;
  score: number;
  isExplicit: boolean;
  matchCount: number;
  terms: BandSearchTerm[];
};

export type BandSearchResult = {
  bandId: string;
  teamKey: string;
  bandType: BandType;
  appearanceCount: number;
  members: PlayerBandMember[];
  ranking?: BandRankingDto | null;
  matchedInterpretationIds: number[];
  matchedAccountIds: string[];
};

export type BandSearchResponse = {
  query: string;
  normalizedQuery: string;
  bandType?: BandType | null;
  comboId?: string | null;
  rankBy: BandSearchRankBy;
  page: number;
  pageSize: number;
  totalCount: number;
  isAmbiguous: boolean;
  needsDisambiguation: boolean;
  interpretations: BandSearchInterpretation[];
  results: BandSearchResult[];
};

export type BandRankHistoryEntry = {
  snapshotDate: string;
  snapshotTakenAt?: string | null;
  isSynthetic?: boolean;
  adjustedSkillRank: number;
  weightedRank: number;
  fcRateRank: number;
  totalScoreRank: number;
  adjustedSkillRating: number | null;
  weightedRating: number | null;
  fcRate: number | null;
  totalScore: number | null;
  songsPlayed: number | null;
  coverage: number | null;
  fullComboCount: number | null;
  totalChartedSongs: number | null;
  totalRankedTeams: number | null;
  rawWeightedRating: number | null;
  rawSkillRating: number | null;
};

export type BandRankHistoryResponse = {
  bandType: BandType;
  teamKey: string;
  comboId?: string | null;
  days: number;
  history: BandRankHistoryEntry[];
  historyStatus?: 'current' | 'catching_up' | 'stale' | 'failed' | 'disabled';
  currentRankingsComputedAt?: string | null;
  historyComputedThrough?: string | null;
  historyJobUpdatedAt?: string | null;
  historyMessage?: string | null;
};

export type BandSongPerformance = {
  songId: string;
  comboId?: string | null;
  rank: number;
  totalEntries: number;
  percentile: number;
  score: number;
  accuracy?: number | null;
  isFullCombo?: boolean | null;
  stars?: number | null;
  season?: number | null;
  endTime?: string | null;
};

export type BandSongsResponse = {
  bandType: BandType;
  teamKey: string;
  comboId?: string | null;
  limit: number;
  best: BandSongPerformance[];
  worst: BandSongPerformance[];
};

export type BandSongRowsResponse = {
  bandType: BandType;
  teamKey: string;
  comboId?: string | null;
  count: number;
  entries: BandSongPerformance[];
};

export type BandComboCatalogEntry = {
  comboId: string;
  instruments: ServerInstrumentKey[];
  teamCount: number;
};

export type BandComboCatalogResponse = {
  bandType: BandType;
  combos: BandComboCatalogEntry[];
};

/** Daily rank history snapshot as returned by /api/rankings/{instrument}/{accountId}/history. */
export type RankHistoryEntry = {
  snapshotDate: string;
  snapshotTakenAt?: string | null;
  isSynthetic?: boolean;
  adjustedSkillRank: number;
  weightedRank: number;
  fcRateRank: number;
  totalScoreRank: number;
  maxScorePercentRank: number;
  adjustedSkillRating: number | null;
  weightedRating: number | null;
  fcRate: number | null;
  totalScore: number | null;
  maxScorePercent: number | null;
  songsPlayed: number | null;
  coverage: number | null;
  fullComboCount: number | null;
  totalChartedSongs: number | null;
  rankedAccountCount: number | null;
  rawMaxScorePercent: number | null;
  rawWeightedRating: number | null;
  rawSkillRating: number | null;
};

/** Response from /api/rankings/{instrument}/{accountId}/history. */
export type RankHistoryResponse = {
  instrument: string;
  accountId: string;
  history: RankHistoryEntry[];
};

/** Per-instrument ranking entry as returned by /api/rankings/{instrument}. */
export type AccountRankingEntry = {
  accountId: string;
  displayName?: string;
  songsPlayed: number;
  totalChartedSongs: number;
  coverage: number;
  rawSkillRating: number;
  adjustedSkillRating: number;
  adjustedSkillRank: number;
  weightedRating: number;
  weightedRank: number;
  fcRate: number;
  fcRateRank: number;
  totalScore: number;
  totalScoreRank: number;
  maxScorePercent: number;
  maxScorePercentRank: number;
  avgAccuracy: number;
  fullComboCount: number;
  avgStars: number;
  bestRank: number;
  avgRank: number;
  rawMaxScorePercent: number | null;
  rawWeightedRating: number | null;
  computedAt: string;
};

/** Paginated per-instrument rankings response. */
export type RankingsPageResponse = {
  instrument: string;
  rankBy: string;
  page: number;
  pageSize: number;
  totalAccounts: number;
  leeway?: number | null;
  entries: AccountRankingEntry[];
};

/** Single account per-instrument ranking (includes totalRankedAccounts). */
export type AccountRankingDto = AccountRankingEntry & {
  instrument: string;
  totalRankedAccounts: number;
  leeway?: number | null;
};

export type SoloFamilyRankingEntry = AccountRankingEntry & {
  totalRankedAccounts?: number;
};

export type SoloFamilyPageResponse = {
  scopeId: SoloFamilyScopeId;
  rankBy: string;
  page: number;
  pageSize: number;
  totalAccounts: number;
  entries: SoloFamilyRankingEntry[];
};

export type SoloFamilyRankingDto = SoloFamilyRankingEntry & {
  scopeId: SoloFamilyScopeId;
  rankBy?: string;
  totalRankedAccounts: number;
};

export type SelectedMemberRankingsInstrumentResponse = {
  instrument: string;
  rankBy: string;
  totalAccounts: number;
  entries: AccountRankingDto[];
};

export type SelectedMemberRankingsResponse = {
  rankBy: string;
  instruments: SelectedMemberRankingsInstrumentResponse[];
};

/** Instrument skill/rank pair used in composite rankings. */
export type InstrumentSkillRank = {
  skill: number | null;
  rank: number | null;
};

/** Composite ranking instruments breakdown. */
export type CompositeInstruments = {
  guitar: InstrumentSkillRank | null;
  bass: InstrumentSkillRank | null;
  drums: InstrumentSkillRank | null;
  vocals: InstrumentSkillRank | null;
  proGuitar: InstrumentSkillRank | null;
  proBass: InstrumentSkillRank | null;
};

/** Composite ranking entry as returned by /api/rankings/composite. */
export type CompositeRankingEntry = {
  accountId: string;
  displayName?: string;
  instrumentsPlayed: number;
  totalSongsPlayed: number;
  compositeRating: number;
  compositeRank: number;
  instruments: CompositeInstruments;
  compositeRatingWeighted?: number | null;
  compositeRankWeighted?: number | null;
  compositeRatingFcRate?: number | null;
  compositeRankFcRate?: number | null;
  compositeRatingTotalScore?: number | null;
  compositeRankTotalScore?: number | null;
  compositeRatingMaxScore?: number | null;
  compositeRankMaxScore?: number | null;
  computedAt: string;
};

/** Paginated composite rankings response. */
export type CompositePageResponse = {
  page: number;
  pageSize: number;
  totalAccounts: number;
  entries: CompositeRankingEntry[];
};

/** Single account composite ranking (includes totalRankedAccounts if needed). */
export type CompositeRankingDto = CompositeRankingEntry;

/** Combo leaderboard entry as returned by /api/rankings/combo. */
export type ComboRankingEntry = {
  rank: number;
  accountId: string;
  displayName?: string;
  adjustedRating: number;
  weightedRating: number;
  fcRate: number;
  totalScore: number;
  maxScorePercent: number;
  songsPlayed: number;
  totalChartedSongs?: number;
  fullComboCount: number;
  computedAt: string;
};

/** Paginated combo rankings response. */
export type ComboPageResponse = {
  comboId: string;
  rankBy: string;
  page: number;
  pageSize: number;
  totalAccounts: number;
  entries: ComboRankingEntry[];
};

export type RivalSongComparison = {
  songId: string;
  title: string | null;
  artist: string | null;
  instrument: string;
  userInstrument?: string | null;
  rivalInstrument?: string | null;
  userRank: number;
  rivalRank: number;
  rankDelta: number;
  userScore: number | null;
  rivalScore: number | null;
};

export type RivalDetailResponse = {
  rival: { accountId: string; displayName: string | null };
  combo: string;
  source?: 'precomputed' | 'live';
  totalSongs: number;
  offset: number;
  limit: number;
  sort: string;
  songs: RivalSongComparison[];
  songsToCompete?: Array<{ songId: string; title: string | null; artist: string | null; instrument: string; score: number; rank: number }>;
  yourExclusiveSongs?: Array<{ songId: string; title: string | null; artist: string | null; instrument: string; score: number; rank: number }>;
};

export type RivalSuggestionSong = {
  songId: string;
  instrument: string;
  userRank: number;
  rivalRank: number;
  rankDelta: number;
  userScore: number | null;
  rivalScore: number | null;
};

export type RivalSuggestionEntry = {
  accountId: string;
  displayName: string | null;
  direction: string;
  sharedSongCount: number;
  aheadCount: number;
  behindCount: number;
  songs: RivalSuggestionSong[];
};

export type RivalSuggestionsResponse = {
  accountId: string;
  combo: string;
  computedAt: string | null;
  rivals: RivalSuggestionEntry[];
};

/** Song sample with indexed songId reference for rivals-all response. */
export type RivalsAllSample = {
  /** Index into the top-level songs[] array. */
  s: number;
  /** Instrument key (e.g. "Solo_Guitar"). */
  i: string;
  /** User rank on this song. */
  ur: number;
  /** Rival rank on this song. */
  rr: number;
  /** User score (null if unknown). */
  us: number | null;
  /** Rival score (null if unknown). */
  rs: number | null;
};

/** Rival entry in the rivals-all response (includes song samples). */
export type RivalsAllEntry = {
  accountId: string;
  displayName: string | null;
  direction: string;
  sharedSongCount: number;
  aheadCount: number;
  behindCount: number;
  rivalScore: number;
  samples: RivalsAllSample[];
};

/** Combo data in the rivals-all response. */
export type RivalsAllCombo = {
  combo: string;
  above: RivalsAllEntry[];
  below: RivalsAllEntry[];
};

/** Response from /api/player/{accountId}/rivals/all (precomputed, includes indexed song samples). */
export type RivalsAllResponse = {
  accountId: string;
  /** Deduplicated song ID index. Samples reference these by integer index. */
  songs: string[];
  combos: RivalsAllCombo[];
};

/** Neighbor entry in a per-instrument leaderboard neighborhood. */
export type LeaderboardNeighborEntry = {
  accountId: string;
  displayName?: string | null;
  totalScore: number;
  totalScoreRank: number;
  songsPlayed: number;
  totalChartedSongs: number;
  coverage: number;
  adjustedSkillRating: number;
  adjustedSkillRank: number;
};

/** Per-instrument leaderboard neighborhood response. */
export type LeaderboardNeighborhoodResponse = {
  instrument: string;
  accountId: string;
  rank: number;
  above: LeaderboardNeighborEntry[];
  self: LeaderboardNeighborEntry;
  below: LeaderboardNeighborEntry[];
};

/** Neighbor entry in a composite ranking neighborhood. */
export type CompositeNeighborEntry = {
  accountId: string;
  displayName?: string | null;
  compositeRating: number;
  compositeRank: number;
  instrumentsPlayed: number;
  totalSongsPlayed: number;
};

/** Composite ranking neighborhood response. */
export type CompositeNeighborhoodResponse = {
  accountId: string;
  rank: number;
  above: CompositeNeighborEntry[];
  self: CompositeNeighborEntry;
  below: CompositeNeighborEntry[];
};

// ═══════════════════════════════════════════════════════════════
// Compact wire format types & transforms
// ═══════════════════════════════════════════════════════════════
//
// The API transmits a bandwidth-optimised format with short field names,
// instrument hex codes, accuracy ÷ 1000, and leeway × 10. The functions
// below expand them back to the canonical types above so consumers need
// no changes.

/** Decode a single-instrument hex combo ID to the canonical instrument key. */
function instrumentFromHex(hex: string): ServerInstrumentKey {
  const mask = parseInt(hex, 16);
  for (let bit = 0; bit < SERVER_INSTRUMENT_KEYS.length; bit++) {
    const instrument = SERVER_INSTRUMENT_KEYS[bit];
    if (instrument && mask & (1 << bit)) return instrument;
  }
  return DEFAULT_INSTRUMENT;
}

// ─── Player wire types ───────────────────────────────────────

/** Wire format of a player score (compact keys). */
type WirePlayerScore = {
  si: string;
  ins: string;
  sc: number;
  acc: number;
  fc: boolean;
  st: number;
  dif: number;
  sn: number;
  pct: number;
  rk: number;
  lrk?: number;
  et?: string;
  te: number;
  lp?: string;
  vlp?: string;
  ml?: number | null;
  vs?: WireValidScore[] | null;
  // Legacy fallback fields (non-precomputed path only)
  isValid?: boolean | null;
  validScore?: number | null;
  validAccuracy?: number | null;
  validIsFullCombo?: boolean | null;
  validStars?: number | null;
  validRank?: number | null;
  validTotalEntries?: number | null;
};

/** Wire format of a valid score variant. */
type WireValidScore = {
  sc: number;
  acc?: number | null;
  fc?: boolean | null;
  st?: number | null;
  ml: number;
  rt?: WireRankTier[] | null;
};

/** Wire format of a rank tier changepoint. */
type WireRankTier = { l: number; r: number };

/** Wire format of the full player response. */
type WirePlayerResponse = {
  accountId: string;
  displayName: string;
  totalScores: number;
  scores: WirePlayerScore[];
  status?: 'syncing';
  notYetPublished?: boolean;
};

// ─── Population tier wire types (inside /api/songs) ─────────

/** Wire format of PopulationTierData. */
type WirePopulationTierData = { bc: number; t: WirePopulationTier[] };

/** Wire format of a single population tier changepoint. */
type WirePopulationTier = { l: number; t: number };

/** Wire format of a song (only populationTiers changes). */
type WireSong = Omit<ServerSong, 'populationTiers'> & {
  populationTiers?: Partial<Record<ServerInstrumentKey, WirePopulationTierData>> | null;
};

/** Wire format of the songs response. */
type WireSongsResponse = Omit<SongsResponse, 'songs'> & { songs: WireSong[] };

// ─── Transform: player ───────────────────────────────────────

function expandRankTier(w: WireRankTier): RankTier {
  return { leeway: w.l, rank: w.r };
}

function expandValidScore(w: WireValidScore): ValidScoreVariant {
  return {
    score: w.sc,
    accuracy: w.acc != null ? w.acc * 1000 : w.acc,
    fc: w.fc,
    stars: w.st,
    minLeeway: w.ml,
    rankTiers: w.rt?.map(expandRankTier),
  };
}

function expandPlayerScore(w: WirePlayerScore): PlayerScore {
  return {
    songId: w.si,
    instrument: instrumentFromHex(w.ins),
    score: w.sc,
    accuracy: w.acc * 1000,
    isFullCombo: w.fc,
    stars: w.st,
    difficulty: w.dif,
    season: w.sn,
    percentile: w.pct,
    rank: w.rk,
    localRank: w.lrk || undefined,
    endTime: w.et,
    totalEntries: w.te,
    lastPlayedAt: w.lp,
    validLastPlayedAt: w.vlp,
    minLeeway: w.ml,
    validScores: w.vs?.map(expandValidScore),
    // Legacy fallback fields (pass through, scaling accuracy)
    isValid: w.isValid,
    validScore: w.validScore,
    validRank: w.validRank,
    validAccuracy: w.validAccuracy != null ? w.validAccuracy * 1000 : w.validAccuracy,
    validIsFullCombo: w.validIsFullCombo,
    validStars: w.validStars,
    validTotalEntries: w.validTotalEntries,
  };
}

/** Expand a compact wire player response to the canonical PlayerResponse. */
export function expandWirePlayerResponse(wire: WirePlayerResponse): PlayerResponse {
  return {
    accountId: wire.accountId,
    displayName: wire.displayName,
    totalScores: wire.totalScores,
    scores: wire.scores.map(expandPlayerScore),
    status: wire.status,
    notYetPublished: wire.notYetPublished,
  };
}

// ─── Transform: songs (population tiers only) ────────────────

function expandPopulationTier(w: WirePopulationTier): PopulationTier {
  return { leeway: w.l, total: w.t };
}

function expandPopulationTierData(w: WirePopulationTierData): PopulationTierData {
  return { baseCount: w.bc, tiers: w.t.map(expandPopulationTier) };
}

function expandSong(w: WireSong): ServerSong {
  if (!w.populationTiers) return w as ServerSong;
  const expanded: Partial<Record<ServerInstrumentKey, PopulationTierData>> = {};
  for (const [key, val] of Object.entries(w.populationTiers)) {
    if (val) expanded[key as ServerInstrumentKey] = expandPopulationTierData(val);
  }
  return { ...w, populationTiers: expanded } as ServerSong;
}

/** Expand a compact wire songs response to the canonical SongsResponse. */
export function expandWireSongsResponse(wire: WireSongsResponse): SongsResponse {
  return {
    ...wire,
    songs: wire.songs.map(expandSong),
  };
}

// ─── Stats wire types ────────────────────────────────────────

/** Known percentile bucket values, matching server PercentileBuckets. */
const PERCENTILE_BUCKETS = [1, 2, 3, 4, 5, 10, 15, 20, 25, 30, 40, 50, 60, 70, 80, 90, 100] as const;

/** Wire format of a single stats tier. */
type WireStatsTier = {
  ml: number | null;
  sp: number;
  otc: number;
  fcc: number;
  fcp: number;
  s6: number;
  s5: number;
  s4: number;
  s3: number;
  s2: number;
  s1: number;
  aa: number; // avgAccuracy ÷1000 (0-1000)
  ba: number; // bestAccuracy ÷1000 (0-1000)
  ast: number;
  as: number;
  tsc: number;
  cp: number;
  br: number;
  brs?: string | null;
  pd?: number[] | null; // 17-element int array
  ap?: number | null;   // bucket index
  op?: number | null;   // bucket index
  ts?: string | null;   // grouped songs JSON or null (inherit)
  bs?: string | null;   // grouped songs JSON or null (inherit)
  bri?: string | null;  // instrument hex (Overall only)
};

/** Wire format of a stats instrument group. */
type WireStatsInstrument = {
  ins: string; // hex instrument code ("01", "00" for Overall)
  tiers: WireStatsTier[];
};

/** Wire format of the stats response. */
type WireStatsResponse = {
  accountId: string;
  totalSongs: number;
  instruments: WireStatsInstrument[];
  compositeRanks?: CompositeRanks | null;
  familyRanks?: SoloFamilyRanksByScope | null;
  instrumentRanks?: InstrumentRankEntry[] | null;
  bands?: PlayerBandsResponse | null;
};

function expandPercentileIndex(idx: number | null | undefined): string | null {
  if (idx == null) return null;
  return `Top ${PERCENTILE_BUCKETS[idx] ?? 100}%`;
}

function expandPercentileDist(arr: number[] | null | undefined): string | null {
  if (!arr || arr.length === 0) return null;
  const obj: Record<string, number> = {};
  for (let i = 0; i < PERCENTILE_BUCKETS.length && i < arr.length; i++) {
    const value = arr[i];
    if (value !== undefined) obj[String(PERCENTILE_BUCKETS[i])] = value;
  }
  return JSON.stringify(obj);
}

type GroupedSong = { p: number; s: string[] };

function expandGroupedSongs(json: string | null | undefined): string | null {
  if (!json) return null;
  try {
    const groups = JSON.parse(json) as GroupedSong[];
    const flat = groups.flatMap(g =>
      g.s.map(id => ({ songId: id, percentile: g.p }))
    );
    return JSON.stringify(flat);
  } catch {
    return json; // pass through if already in old format
  }
}

function expandStatsTier(w: WireStatsTier, prevTopSongs: string | null, prevBottomSongs: string | null): PlayerStatsTier {
  const topSongs = w.ts != null ? expandGroupedSongs(w.ts) : prevTopSongs;
  const bottomSongs = w.bs != null ? expandGroupedSongs(w.bs) : prevBottomSongs;
  return {
    minLeeway: w.ml,
    songsPlayed: w.sp,
    overThresholdCount: w.otc,
    fcCount: w.fcc,
    fcPercent: w.fcp,
    goldStarCount: w.s6,
    fiveStarCount: w.s5,
    fourStarCount: w.s4,
    threeStarCount: w.s3,
    twoStarCount: w.s2,
    oneStarCount: w.s1,
    avgAccuracy: w.aa * 1000, // expand 0-1000 back to 0-1,000,000 for ACCURACY_SCALE compat
    bestAccuracy: w.ba * 1000,
    averageStars: w.ast,
    avgScore: w.as,
    totalScore: w.tsc,
    completionPercent: w.cp,
    bestRank: w.br,
    bestRankSongId: w.brs,
    percentileDist: expandPercentileDist(w.pd),
    avgPercentile: expandPercentileIndex(w.ap),
    overallPercentile: expandPercentileIndex(w.op),
    topSongs,
    bottomSongs,
    bestRankInstrument: w.bri != null ? instrumentFromHex(w.bri) : w.bri,
  };
}

function expandStatsInstrument(w: WireStatsInstrument): PlayerStatsInstrument {
  const instrument = w.ins === '00' ? 'Overall' : instrumentFromHex(w.ins);
  const tiers: PlayerStatsTier[] = [];
  let prevTop: string | null = null;
  let prevBottom: string | null = null;
  for (const t of w.tiers) {
    const expanded = expandStatsTier(t, prevTop, prevBottom);
    tiers.push(expanded);
    if (expanded.topSongs != null) prevTop = expanded.topSongs;
    if (expanded.bottomSongs != null) prevBottom = expanded.bottomSongs;
  }
  return { instrument, tiers };
}

/** Expand a compact wire stats response to the canonical PlayerStatsResponse. */
export function expandWireStatsResponse(wire: WireStatsResponse): PlayerStatsResponse {
  return {
    accountId: wire.accountId,
    totalSongs: wire.totalSongs ?? 0,
    instruments: (wire.instruments ?? []).map(expandStatsInstrument),
    compositeRanks: wire.compositeRanks ?? null,
    familyRanks: wire.familyRanks ?? null,
    instrumentRanks: wire.instrumentRanks?.map(entry => ({ ...entry, tiers: [] as [] })) ?? null,
    bands: wire.bands ?? null,
  };
}
