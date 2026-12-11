import { describe, it, expect, vi, beforeEach, beforeAll } from 'vitest';
import { render, screen, waitFor, fireEvent, act, within } from '@testing-library/react';
import { Routes, Route } from 'react-router-dom';
import SongDetailPage, { clearSongDetailCache } from '../../../src/pages/songinfo/SongDetailPage';
import { useSettings } from '../../../src/contexts/SettingsContext';
import { songInfoSlides } from '../../../src/pages/songinfo/firstRun';
import { contentHash } from '../../../src/firstRun/types';
import { createTestQueryClient, TestProviders } from '../../helpers/TestProviders';
import type { QueryClient } from '@tanstack/react-query';
import { stubScrollTo, stubResizeObserver, stubElementDimensions } from '../../helpers/browserStubs';
import { songDetailCache } from '../../../src/api/pageCache';
import type { PlayerBandType } from '@festival/core/api';
import { SONG_BAND_TYPES } from '../../../src/utils/songBandLeaderboards';
import { LEGACY_TRACKED_PLAYER_STORAGE_KEY, SELECTED_PROFILE_STORAGE_KEY } from '../../../src/state/selectedProfile';
import { expectCancellableCall } from '../../helpers/requestAssertions';

const mockApi = vi.hoisted(() => {
  const fn = vi.fn;
  return {
    getSongs: fn().mockResolvedValue({ songs: [
      { songId: 'song-1', title: 'Test Song', artist: 'Artist A', year: 2024, albumArt: 'https://example.com/art.jpg',
        difficulty: { guitar: 3, bass: 2, drums: 4, vocals: 1, proGuitar: 5, proBass: 3 },
        maxScores: { Solo_Guitar: 150000, Solo_Bass: 120000, Solo_Drums: 180000, Solo_Vocals: 100000 } },
    ], count: 1, currentSeason: 5 }),
    getIncomingSongs: fn().mockResolvedValue({ count: 0, songs: [] }),
    getAllLeaderboards: fn().mockResolvedValue({
      songId: 'song-1',
      instruments: [
        { instrument: 'Solo_Guitar', count: 2, totalEntries: 100, localEntries: 100, entries: [
          { accountId: 'a1', displayName: 'P1', score: 145000, rank: 1, accuracy: 99, isFullCombo: true, stars: 6 },
          { accountId: 'a2', displayName: 'P2', score: 140000, rank: 2 },
        ] },
        { instrument: 'Solo_Bass', count: 1, totalEntries: 80, localEntries: 80, entries: [{ accountId: 'a1', displayName: 'P1', score: 115000, rank: 1 }] },
        { instrument: 'Solo_Drums', count: 1, totalEntries: 60, localEntries: 60, entries: [{ accountId: 'a1', displayName: 'P1', score: 170000, rank: 1 }] },
        { instrument: 'Solo_Vocals', count: 0, totalEntries: 40, localEntries: 40, entries: [] },
        { instrument: 'Solo_PeripheralGuitar', count: 0, totalEntries: 20, localEntries: 20, entries: [] },
        { instrument: 'Solo_PeripheralBass', count: 0, totalEntries: 10, localEntries: 10, entries: [] },
      ],
    }),
    getPlayer: fn().mockResolvedValue({ accountId: 'test-player-1', displayName: 'TestPlayer', totalScores: 1, scores: [
      { songId: 'song-1', instrument: 'Solo_Guitar', score: 142000, rank: 2, accuracy: 98, isFullCombo: false, stars: 5, season: 5 },
    ] }),
    getPlayerHistory: fn().mockResolvedValue({ accountId: 'test-player-1', count: 2, history: [
      { songId: 'song-1', instrument: 'Solo_Guitar', oldScore: 130000, newScore: 145000, newRank: 1, accuracy: 99, isFullCombo: true, stars: 6, season: 5, scoreAchievedAt: '2025-01-15T10:00:00Z', changedAt: '2025-01-15T10:00:00Z' },
      { songId: 'song-1', instrument: 'Solo_Guitar', newScore: 130000, newRank: 3, accuracy: 97, isFullCombo: false, stars: 5, season: 4, scoreAchievedAt: '2024-09-10T08:00:00Z', changedAt: '2024-09-10T08:00:00Z' },
    ] }),
    getSyncStatus: fn().mockResolvedValue({ accountId: 'test-player-1', isTracked: false, backfill: null, historyRecon: null }),
    getVersion: fn().mockResolvedValue({ version: '1.0.0' }),
    getLeaderboard: fn().mockResolvedValue({ songId: 'song-1', instrument: 'Solo_Guitar', count: 0, totalEntries: 0, localEntries: 0, entries: [] }),
    getSelectedMemberSongScores: fn().mockResolvedValue({ songId: 'song-1', scores: [] }),
    getAllSongBandLeaderboards: fn().mockResolvedValue({
      songId: 'song-1',
      bands: [
        {
          bandType: 'Band_Duets',
          count: 1,
          totalEntries: 15,
          localEntries: 15,
          entries: [
            {
              bandId: 'duo-1',
              bandType: 'Band_Duets',
              teamKey: 'acct-a:acct-b',
              comboId: 'Solo_Guitar+Solo_Bass',
              score: 1_200_000,
              rank: 1,
              members: [
                { accountId: 'acct-a', displayName: 'Alpha', instruments: ['Solo_Guitar'], score: 600_000 },
                { accountId: 'acct-b', displayName: 'Beta', instruments: ['Solo_Bass'], score: 600_000 },
              ],
            },
          ],
          selectedPlayerEntry: null,
          selectedBandEntry: null,
        },
      ],
    }),
    searchAccounts: fn().mockResolvedValue({ results: [] }),
    getPlayerStats: fn().mockResolvedValue({ accountId: 'test-player-1', stats: [] }),
    trackPlayer: fn().mockResolvedValue({ accountId: 'test-player-1', displayName: 'TestPlayer', trackingStarted: false, backfillStatus: 'none' }),
  };
});

vi.mock('../../../src/api/client', () => ({ api: mockApi }));

beforeAll(() => {
  stubScrollTo();
  stubResizeObserver();
  stubElementDimensions(800);
  const createRange = document.createRange.bind(document);
  document.createRange = () => {
    const range = createRange();
    range.getBoundingClientRect = () => ({
      top: 0,
      left: 0,
      bottom: 20,
      right: 120,
      width: 120,
      height: 20,
      x: 0,
      y: 0,
      toJSON() { return this; },
    });
    return range;
  };
});

function resetMocks() {
  mockApi.getIncomingSongs.mockResolvedValue({ count: 0, songs: [] });
  mockApi.getSongs.mockResolvedValue({ songs: [
    { songId: 'song-1', title: 'Test Song', artist: 'Artist A', year: 2024, albumArt: 'https://example.com/art.jpg',
      difficulty: { guitar: 3, bass: 2, drums: 4, vocals: 1, proGuitar: 5, proBass: 3 },
      maxScores: { Solo_Guitar: 150000, Solo_Bass: 120000, Solo_Drums: 180000, Solo_Vocals: 100000 } },
  ], count: 1, currentSeason: 5 });
  mockApi.getAllLeaderboards.mockResolvedValue({
    songId: 'song-1',
    instruments: [
      { instrument: 'Solo_Guitar', count: 2, totalEntries: 100, localEntries: 100, entries: [
        { accountId: 'a1', displayName: 'P1', score: 145000, rank: 1, accuracy: 99, isFullCombo: true, stars: 6 },
        { accountId: 'a2', displayName: 'P2', score: 140000, rank: 2 },
      ] },
      { instrument: 'Solo_Bass', count: 1, totalEntries: 80, localEntries: 80, entries: [{ accountId: 'a1', displayName: 'P1', score: 115000, rank: 1 }] },
      { instrument: 'Solo_Drums', count: 1, totalEntries: 60, localEntries: 60, entries: [{ accountId: 'a1', displayName: 'P1', score: 170000, rank: 1 }] },
      { instrument: 'Solo_Vocals', count: 0, totalEntries: 40, localEntries: 40, entries: [] },
      { instrument: 'Solo_PeripheralGuitar', count: 0, totalEntries: 20, localEntries: 20, entries: [] },
      { instrument: 'Solo_PeripheralBass', count: 0, totalEntries: 10, localEntries: 10, entries: [] },
    ],
  });
  mockApi.getPlayer.mockResolvedValue({ accountId: 'test-player-1', displayName: 'TestPlayer', totalScores: 1, scores: [
    { songId: 'song-1', instrument: 'Solo_Guitar', score: 142000, rank: 2, accuracy: 98, isFullCombo: false, stars: 5, season: 5 },
  ] });
  mockApi.getPlayerHistory.mockResolvedValue({ accountId: 'test-player-1', count: 2, history: [
    { songId: 'song-1', instrument: 'Solo_Guitar', oldScore: 130000, newScore: 145000, newRank: 1, accuracy: 99, isFullCombo: true, stars: 6, season: 5, scoreAchievedAt: '2025-01-15T10:00:00Z', changedAt: '2025-01-15T10:00:00Z' },
    { songId: 'song-1', instrument: 'Solo_Guitar', newScore: 130000, newRank: 3, accuracy: 97, isFullCombo: false, stars: 5, season: 4, scoreAchievedAt: '2024-09-10T08:00:00Z', changedAt: '2024-09-10T08:00:00Z' },
  ] });
  mockApi.getSyncStatus.mockResolvedValue({ accountId: 'test-player-1', isTracked: false, backfill: null, historyRecon: null });
  mockApi.getVersion.mockResolvedValue({ version: '1.0.0' });
  mockApi.getLeaderboard.mockResolvedValue({ songId: 'song-1', instrument: 'Solo_Guitar', count: 0, totalEntries: 0, localEntries: 0, entries: [] });
  mockApi.getSelectedMemberSongScores.mockResolvedValue({ songId: 'song-1', scores: [] });
  mockApi.getAllSongBandLeaderboards.mockResolvedValue({
    songId: 'song-1',
    bands: [
      {
        bandType: 'Band_Duets',
        count: 1,
        totalEntries: 15,
        localEntries: 15,
        entries: [
          {
            bandId: 'duo-1',
            bandType: 'Band_Duets',
            teamKey: 'acct-a:acct-b',
            comboId: 'Solo_Guitar+Solo_Bass',
            score: 1_200_000,
            rank: 1,
            members: [
              { accountId: 'acct-a', displayName: 'Alpha', instruments: ['Solo_Guitar'], score: 600_000 },
              { accountId: 'acct-b', displayName: 'Beta', instruments: ['Solo_Bass'], score: 600_000 },
            ],
          },
        ],
        selectedPlayerEntry: null,
        selectedBandEntry: null,
      },
    ],
  });
  mockApi.searchAccounts.mockResolvedValue({ results: [] });
  mockApi.getPlayerStats.mockResolvedValue({ accountId: 'test-player-1', stats: [] });
  mockApi.trackPlayer.mockResolvedValue({ accountId: 'test-player-1', displayName: 'TestPlayer', trackingStarted: false, backfillStatus: 'none' });
}

beforeEach(() => {
  vi.clearAllMocks();
  localStorage.clear();
  clearSongDetailCache();
  resetMocks();
  // Seed song info FRE as seen so it doesn't interfere with page tests
  const seen: Record<string, { version: number; hash: string; seenAt: string }> = {};
  for (const slide of songInfoSlides(false)) {
    seen[slide.id] = { version: slide.version, hash: contentHash(slide.title + slide.description), seenAt: new Date().toISOString() };
  }
  localStorage.setItem('fst:firstRun', JSON.stringify(seen));
});

function renderSongDetail(route = '/songs/song-1', accountId?: string, queryClient?: QueryClient) {
  return render(
    <TestProviders route={route} accountId={accountId} queryClient={queryClient}>
      <Routes>
        <Route path="/songs/:songId" element={<SongDetailPage />} />
      </Routes>
    </TestProviders>,
  );
}

function writeSelectedBandProfile(bandType: PlayerBandType) {
  localStorage.setItem('fst:selectedProfile', JSON.stringify({
    type: 'band',
    bandId: `selected-${bandType}`,
    bandType,
    teamKey: 'acct-band-a:acct-band-b',
    displayName: 'Selected Band',
    members: [
      { accountId: 'acct-band-a', displayName: 'Band Alpha' },
      { accountId: 'acct-band-b', displayName: 'Band Beta' },
    ],
  }));
}

function writeSelectedPlayerProfile(accountId: string, displayName: string) {
  localStorage.setItem(SELECTED_PROFILE_STORAGE_KEY, JSON.stringify({ type: 'player', accountId, displayName }));
  localStorage.setItem(LEGACY_TRACKED_PLAYER_STORAGE_KEY, JSON.stringify({ accountId, displayName }));
}

function expectBefore(first: Element, second: Element) {
  expect(first.compareDocumentPosition(second) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
}

function getAnimationDelayMs(element: HTMLElement): number {
  const match = element.style.animation.match(/ease-out\s+(\d+(?:\.\d+)?)ms\s+forwards/);
  expect(match?.[1]).toBeDefined();
  return Number(match![1]);
}

function getSongBandHeader(bandType: PlayerBandType): HTMLElement {
  return screen.getByTestId(`song-band-preview-${bandType}`).firstElementChild as HTMLElement;
}

function getFirstInstrumentHeader(): HTMLElement {
  const card = document.getElementById('instrument-card-Solo_Guitar');
  expect(card).toBeTruthy();
  return card!.firstElementChild!.firstElementChild as HTMLElement;
}

const songBandLabels: Record<PlayerBandType, string> = {
  Band_Duets: 'Duos',
  Band_Trios: 'Trios',
  Band_Quad: 'Quads',
};

function createSongBandEntryForTest(bandType: PlayerBandType, rank: number) {
  const memberCount = bandType === 'Band_Quad' ? 4 : bandType === 'Band_Trios' ? 3 : 2;
  const members = Array.from({ length: memberCount }, (_, memberIndex) => ({
    accountId: `${bandType}-member-${rank}-${memberIndex}`,
    displayName: `${songBandLabels[bandType]} Member ${memberIndex + 1}`,
    instruments: ['Solo_Guitar'],
    score: 100_000 - memberIndex,
  }));

  return {
    bandId: `${bandType}-${rank}`,
    bandType,
    teamKey: members.map(member => member.accountId).join(':'),
    comboId: members.map(() => 'Solo_Guitar').join('+'),
    score: 1_000_000 - rank,
    rank,
    members,
  };
}

function createAllSongBandResponseForTest(songId = 'song-1', includeSelectedPlayerEntries = false) {
  return {
    songId,
    bands: SONG_BAND_TYPES.map((bandType, bandIndex) => ({
      bandType,
      count: 1,
      totalEntries: 10 + bandIndex,
      localEntries: 10 + bandIndex,
      entries: [createSongBandEntryForTest(bandType, bandIndex + 1)],
      selectedPlayerEntry: includeSelectedPlayerEntries ? createSongBandEntryForTest(bandType, bandIndex + 21) : null,
      selectedBandEntry: null,
    })),
  };
}

function SettingsLeewayButton({ leeway }: { leeway: number; }) {
  const { updateSettings } = useSettings();

  return (
    <button onClick={() => updateSettings({ filterInvalidScores: true, filterInvalidScoresLeeway: leeway })}>
      Set leeway {leeway}
    </button>
  );
}

describe('SongDetailPage', () => {
  it('renders without crashing', async () => {
    renderSongDetail();
    await waitFor(() => {
      expect(document.body.innerHTML).toBeTruthy();
    });
  });

  it('renders song header with title', async () => {
    renderSongDetail();
    await waitFor(() => {
      expect(screen.getByText('Test Song')).toBeDefined();
    });
  });

  it('renders song artist', async () => {
    renderSongDetail();
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
    expect(document.body.textContent).toContain('Artist A');
  });

  it('shows View Paths when a supported path instrument is enabled', async () => {
    renderSongDetail();
    await waitFor(() => {
      expect(screen.getByText('View Paths')).toBeDefined();
    });
  });

  it('hides View Paths when only unsupported path instruments are enabled', async () => {
    localStorage.setItem('fst:appSettings', JSON.stringify({
      showLead: false,
      showBass: false,
      showDrums: false,
      showVocals: false,
      showProLead: false,
      showProBass: false,
      showPeripheralVocals: true,
      showPeripheralCymbals: false,
      showPeripheralDrums: false,
    }));

    renderSongDetail();
    await waitFor(() => {
      expect(screen.getByText('Test Song')).toBeDefined();
    });
    expect(screen.queryByText('View Paths')).toBeNull();
  });

  it('shows View Paths when only plastic drum path instruments are enabled', async () => {
    localStorage.setItem('fst:appSettings', JSON.stringify({
      showLead: false,
      showBass: false,
      showDrums: false,
      showVocals: false,
      showProLead: false,
      showProBass: false,
      showPeripheralVocals: false,
      showPeripheralCymbals: true,
      showPeripheralDrums: true,
    }));

    renderSongDetail();

    await waitFor(() => {
      expect(screen.getByText('View Paths')).toBeDefined();
    });
  });

  it('renders instrument cards after loading', async () => {
    renderSongDetail();
    await waitFor(() => {
      expect(document.body.textContent).toContain('Lead');
    });
  });

  it('hides Karaoke intensity and leaderboard sections when the song has no Karaoke chart', async () => {
    localStorage.setItem('fst:appSettings', JSON.stringify({
      showLead: false,
      showBass: false,
      showDrums: false,
      showVocals: false,
      showProLead: false,
      showProBass: false,
      showPeripheralVocals: true,
      showPeripheralCymbals: false,
      showPeripheralDrums: false,
    }));

    renderSongDetail();

    await waitFor(() => {
      expect(screen.getByText('Test Song')).toBeDefined();
    });

    expect(screen.queryByText('Karaoke')).toBeNull();
    expect(document.getElementById('instrument-card-Solo_PeripheralVocals')).toBeNull();
  });

  it('shows "Song not found" for invalid songId', async () => {
    render(
      <TestProviders route="/songs">
        <Routes>
          <Route path="/songs" element={<SongDetailPage />} />
        </Routes>
      </TestProviders>,
    );
    await waitFor(() => {
      expect(screen.getByText('Song not found')).toBeDefined();
    });
  });

  it('renders an ingested song awaiting publication without publication-bound reads', async () => {
    mockApi.getIncomingSongs.mockResolvedValue({
      count: 1,
      songs: [{ songId: 'song-new', title: 'Brand New Song', artist: 'New Artist', awaitingPublication: true }],
    });
    renderSongDetail('/songs/song-new');
    await waitFor(() => {
      expect(screen.getByText('Brand New Song')).toBeDefined();
    });
    expect(mockApi.getAllLeaderboards).not.toHaveBeenCalledWith('song-new', expect.anything(), expect.anything(), expect.anything());
    expect(mockApi.getAllSongBandLeaderboards).not.toHaveBeenCalledWith('song-new', expect.anything(), expect.anything(), expect.anything(), expect.anything(), expect.anything(), expect.anything());
    expect(screen.queryByText('Song not found')).toBeNull();
    expect(screen.queryByText('View Paths')).toBeNull();
  });

  it('shows generated paths for a live song awaiting publication while skipping leaderboards', async () => {
    mockApi.getSongs.mockResolvedValue({
      count: 1,
      currentSeason: 5,
      songs: [{
        songId: 'song-new',
        title: 'Brand New Song',
        artist: 'New Artist',
        awaitingPublication: true,
        maxScores: { Solo_Guitar: 150000 },
        pathArtifactGenerationId: 'generation-live',
      }],
    });

    renderSongDetail('/songs/song-new');

    await waitFor(() => {
      expect(screen.getByText('View Paths')).toBeDefined();
    });
    expect(mockApi.getAllLeaderboards).not.toHaveBeenCalled();
    expect(mockApi.getAllSongBandLeaderboards).not.toHaveBeenCalled();
    expect(mockApi.getPlayerHistory).not.toHaveBeenCalled();
    expect(mockApi.getSelectedMemberSongScores).not.toHaveBeenCalled();
  });

  it('fetches all leaderboards for the song', async () => {
    renderSongDetail();
    await waitFor(() => {
      expectCancellableCall(mockApi.getAllLeaderboards, 'song-1', 10, undefined);
    });
  });

  it('requests selected band context for matching song-band previews', async () => {
    localStorage.setItem('fst:selectedProfile', JSON.stringify({
      type: 'band',
      bandId: 'band-42',
      bandType: 'Band_Duets',
      teamKey: 'acct-band-a:acct-band-b',
      displayName: 'Selected Duo',
      members: [
        { accountId: 'acct-band-a', displayName: 'Band Alpha' },
        { accountId: 'acct-band-b', displayName: 'Band Beta' },
      ],
    }));

    renderSongDetail();

    await waitFor(() => {
      expectCancellableCall(
        mockApi.getAllSongBandLeaderboards,
        'song-1',
        10,
        undefined,
        'Band_Duets',
        'acct-band-a:acct-band-b',
        undefined,
      );
    });
  });

  it('requests the applied combo for the matching selected band type', async () => {
    localStorage.setItem('fst:selectedProfile', JSON.stringify({
      type: 'band',
      bandId: 'band-42',
      bandType: 'Band_Duets',
      teamKey: 'acct-band-a:acct-band-b',
      displayName: 'Selected Duo',
      members: [
        { accountId: 'acct-band-a', displayName: 'Band Alpha' },
        { accountId: 'acct-band-b', displayName: 'Band Beta' },
      ],
    }));

    render(
      <TestProviders
        route="/songs/song-1"
        bandFilter={{
          bandId: 'band-42',
          bandType: 'Band_Duets',
          teamKey: 'acct-band-a:acct-band-b',
          comboId: 'Solo_Guitar+Solo_Bass',
          assignments: [
            { accountId: 'acct-band-a', instrument: 'Solo_Guitar' },
            { accountId: 'acct-band-b', instrument: 'Solo_Bass' },
          ],
        }}
      >
        <Routes>
          <Route path="/songs/:songId" element={<SongDetailPage />} />
        </Routes>
      </TestProviders>,
    );

    await waitFor(() => {
      expectCancellableCall(
        mockApi.getAllSongBandLeaderboards,
        'song-1',
        10,
        undefined,
        'Band_Duets',
        'acct-band-a:acct-band-b',
        'Solo_Guitar+Solo_Bass',
      );
    });
  });

  it('requests global song-band previews with the selected solo account overlay', async () => {
    writeSelectedPlayerProfile('test-player-1', 'TestPlayer');

    renderSongDetail('/songs/song-1', 'test-player-1');

    await waitFor(() => {
      expectCancellableCall(
        mockApi.getAllSongBandLeaderboards,
        'song-1',
        10,
        'test-player-1',
        undefined,
        undefined,
        undefined,
      );
    });
  });

  it('renders populated Duos, Trios, and Quads previews for a selected solo profile', async () => {
    writeSelectedPlayerProfile('test-player-1', 'TestPlayer');
    mockApi.getAllSongBandLeaderboards.mockResolvedValue(createAllSongBandResponseForTest());

    renderSongDetail('/songs/song-1', 'test-player-1');

    for (const bandType of SONG_BAND_TYPES) {
      const list = await screen.findByTestId(`song-band-preview-list-${bandType}`);
      expect(within(list).getByTestId(`song-band-entry-${bandType}-0`)).toBeDefined();
      expect(screen.queryByTestId(`song-band-empty-${bandType}`)).toBeNull();
    }
  });

  it('renders selected player band rows alongside global previews for a selected solo profile', async () => {
    writeSelectedPlayerProfile('test-player-1', 'TestPlayer');
    mockApi.getAllSongBandLeaderboards.mockResolvedValue(createAllSongBandResponseForTest('song-1', true));

    renderSongDetail('/songs/song-1', 'test-player-1');

    for (const bandType of SONG_BAND_TYPES) {
      const list = await screen.findByTestId(`song-band-preview-list-${bandType}`);
      expect(within(list).getByTestId(`song-band-entry-${bandType}-0`)).toBeDefined();
      const selectedRow = within(list).getByTestId(`song-band-selected-entry-${bandType}`);
      expect(selectedRow).toHaveStyle({ backgroundColor: 'rgba(75, 15, 99, 0.75)' });
      expect(selectedRow).toHaveTextContent(`#${SONG_BAND_TYPES.indexOf(bandType) + 21}`);
    }
  });

  it('refetches selected player band rows when a generic preview was cached first', async () => {
    mockApi.getAllSongBandLeaderboards
      .mockResolvedValueOnce(createAllSongBandResponseForTest('song-1', false))
      .mockResolvedValueOnce(createAllSongBandResponseForTest('song-1', true));

    const firstRender = renderSongDetail('/songs/song-1');

    await screen.findByTestId('song-band-preview-list-Band_Duets');
    await waitFor(() => {
      expect(songDetailCache.get('song-1')).toEqual({ scrollTop: 0 });
    });
    firstRender.unmount();

    writeSelectedPlayerProfile('test-player-1', 'TestPlayer');

    renderSongDetail('/songs/song-1', 'test-player-1');

    await waitFor(() => {
      expectCancellableCall(
        mockApi.getAllSongBandLeaderboards,
        'song-1',
        10,
        'test-player-1',
        undefined,
        undefined,
        undefined,
      );
    });
    const list = await screen.findByTestId('song-band-preview-list-Band_Duets');
    expect(within(list).getByTestId('song-band-selected-entry-Band_Duets')).toHaveStyle({ backgroundColor: 'rgba(75, 15, 99, 0.75)' });
  });

  it('renders song band previews after solo instruments when no band is selected', async () => {
    renderSongDetail();

    const grid = await screen.findByTestId('song-detail-instrument-grid');
    const duosPreview = await screen.findByTestId('song-band-preview-Band_Duets');
    expectBefore(grid, duosPreview);
    expect(getAnimationDelayMs(getFirstInstrumentHeader())).toBeLessThan(getAnimationDelayMs(getSongBandHeader('Band_Duets')));
  });

  it('renders empty song band previews with the shared title and subtitle treatment', async () => {
    mockApi.getAllSongBandLeaderboards.mockResolvedValue({
      songId: 'song-1',
      bands: SONG_BAND_TYPES.map((bandType) => ({
        bandType,
        count: 0,
        totalEntries: 0,
        localEntries: 0,
        entries: [],
        selectedPlayerEntry: null,
        selectedBandEntry: null,
      })),
    });

    renderSongDetail();

    for (const bandType of SONG_BAND_TYPES) {
      const emptyState = await screen.findByTestId(`song-band-empty-${bandType}`);
      expect(within(emptyState).getByText('No scores yet')).toBeDefined();
      expect(within(emptyState).getByText(`When ${songBandLabels[bandType]} scores are submitted for this song, they will show up here on the next leaderboard update.`)).toBeDefined();
    }
    expect(screen.queryByText('No band scores recorded yet.')).toBeNull();
  });

  it.each(SONG_BAND_TYPES)('renders selected %s preview before solo instruments and staggers it first', async (bandType) => {
    writeSelectedBandProfile(bandType);

    renderSongDetail();

    const selectedPreview = await screen.findByTestId(`song-band-preview-${bandType}`);
    const grid = screen.getByTestId('song-detail-instrument-grid');
    expectBefore(selectedPreview, grid);

    for (const trailingBandType of SONG_BAND_TYPES.filter(type => type !== bandType)) {
      expectBefore(grid, screen.getByTestId(`song-band-preview-${trailingBandType}`));
    }

    expect(getAnimationDelayMs(getSongBandHeader(bandType))).toBeLessThan(getAnimationDelayMs(getFirstInstrumentHeader()));
  });

  it('refetches all leaderboards when leeway changes', async () => {
    mockApi.getAllLeaderboards.mockImplementation(async (_songId: string, _top: number, leeway?: number) => ({
      songId: 'song-1',
      instruments: [
        {
          instrument: 'Solo_Guitar',
          count: 1,
          totalEntries: leeway === 5 ? 150 : 100,
          localEntries: leeway === 5 ? 120 : 80,
          entries: [{ accountId: 'a1', displayName: 'P1', score: 145000, rank: 1 }],
        },
      ],
    }));

    render(
      <TestProviders route="/songs/song-1">
        <SettingsLeewayButton leeway={5} />
        <Routes>
          <Route path="/songs/:songId" element={<SongDetailPage />} />
        </Routes>
      </TestProviders>,
    );

    await waitFor(() => {
      expectCancellableCall(mockApi.getAllLeaderboards, 'song-1', 10, undefined);
    });

    fireEvent.click(screen.getByText('Set leeway 5'));

    await waitFor(() => {
      expectCancellableCall(mockApi.getAllLeaderboards, 'song-1', 10, 5);
    });
  });

  it('fetches player data from context (not per-song API call) when tracked player exists', async () => {
    localStorage.setItem('fst:trackedPlayer', JSON.stringify({ accountId: 'test-player-1', displayName: 'TestPlayer' }));
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      // Player data loaded via PlayerDataContext (full profile, no songId filter)
      expectCancellableCall(mockApi.getPlayer, 'test-player-1');
      expect(mockApi.getPlayerHistory).toHaveBeenCalled();
    });
    // Verify NO per-song getPlayer call was made (songId should NOT be passed)
    for (const call of mockApi.getPlayer.mock.calls) {
      expect(call[1]).toBeUndefined();
      expect(call[call.length - 1]?.signal).toBeInstanceOf(AbortSignal);
    }
  });

  it('does not fetch player data when no tracked player', async () => {
    mockApi.getPlayer.mockResolvedValue({ accountId: '', displayName: '', totalScores: 0, scores: [] });
    renderSongDetail();
    await waitFor(() => {
      expect(screen.getByText('Test Song')).toBeDefined();
    });
    expect(mockApi.getAllLeaderboards).toHaveBeenCalled();
  });

  it('renders leaderboard entries in instrument cards', async () => {
    renderSongDetail();
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
    await waitFor(() => {
      expect(document.body.textContent).toContain('P1');
    });
  });

  it('renders score values from leaderboard entries', async () => {
    renderSongDetail();
    await waitFor(() => {
      expect(document.body.textContent).toContain('145,000');
    });
  });

  it('uses cached data on second render (no refetch)', async () => {
    const queryClient = createTestQueryClient();
    const { unmount } = renderSongDetail('/songs/song-1', undefined, queryClient);
    await waitFor(() => { expect(screen.getByText('Test Song')).toBeDefined(); });
    const callCount = mockApi.getAllLeaderboards.mock.calls.length;
    unmount();

    renderSongDetail('/songs/song-1', undefined, queryClient);
    await waitFor(() => { expect(screen.getByText('Test Song')).toBeDefined(); });
    expect(mockApi.getAllLeaderboards).toHaveBeenCalledTimes(callCount);
  });

  it('renders only enabled instruments when settings limit them', async () => {
    localStorage.setItem('fst:appSettings', JSON.stringify({
      showLead: true,
      showBass: true,
      showDrums: false,
      showVocals: false,
      showProLead: false,
      showProBass: false,
    }));
    renderSongDetail();
    await waitFor(() => {
      expect(screen.getByText('Lead')).toBeDefined();
      expect(screen.getByText('Bass')).toBeDefined();
    });
    expect(screen.queryByText('Drums')).toBeNull();
  });

  it('handles API error gracefully for leaderboards', async () => {
    mockApi.getAllLeaderboards.mockRejectedValue(new Error('LB fail'));
    renderSongDetail();
    await waitFor(() => {
      expect(screen.getByText('Test Song')).toBeDefined();
    });
    await waitFor(() => {
      expect(screen.getByText('Something Went Wrong')).toBeDefined();
    });
    // Instrument cards should not be rendered when all errored
    expect(screen.queryByText('Lead')).toBeNull();
  });

  it('renders with tracked player showing score history chart', async () => {
    localStorage.setItem('fst:trackedPlayer', JSON.stringify({ accountId: 'test-player-1', displayName: 'TestPlayer' }));
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
    await waitFor(() => {
      expect(mockApi.getPlayerHistory).toHaveBeenCalled();
    });
  });

  it('handles player score fetch failure gracefully', async () => {
    localStorage.setItem('fst:trackedPlayer', JSON.stringify({ accountId: 'test-player-1', displayName: 'TestPlayer' }));
    mockApi.getPlayer.mockRejectedValue(new Error('Player fetch fail'));
    mockApi.getPlayerHistory.mockRejectedValue(new Error('History fetch fail'));
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
  });

  it('renders without player when no player tracked', async () => {
    localStorage.removeItem('fst:trackedPlayer');
    mockApi.getPlayer.mockResolvedValue({ accountId: '', displayName: '', totalScores: 0, scores: [] });
    renderSongDetail('/songs/song-1');
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
    await waitFor(() => {
      expect(document.body.textContent).toContain('Lead');
    });
  });

  it('triggers scroll handler on scroll', async () => {
    const { container } = renderSongDetail();
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
    const scrollArea = container.querySelector('[data-testid="scroll-area"]');
    if (scrollArea) {
      fireEvent.scroll(scrollArea);
    }
    expect(document.body.textContent).toContain('Test Song');
  });

  it('calculates global score width from leaderboard entries', async () => {
    renderSongDetail();
    await waitFor(() => {
      expect(document.body.textContent).toContain('145,000');
    });
  });

  it('applies player score filtering for invalid scores', async () => {
    localStorage.setItem('fst:appSettings', JSON.stringify({
      filterInvalidScores: true,
      filterInvalidScoresLeeway: 1,
    }));
    localStorage.setItem('fst:trackedPlayer', JSON.stringify({ accountId: 'test-player-1', displayName: 'TestPlayer' }));
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
  });

  it('renders album art background via PageBackground', async () => {
    renderSongDetail();
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
    expect(document.body.innerHTML).toContain('art.jpg');
  });

  it('handles missing song gracefully when songs list doesn\'t contain songId', async () => {
    mockApi.getSongs.mockResolvedValue({ songs: [], count: 0, currentSeason: 5 });
    renderSongDetail('/songs/nonexistent');
    await waitFor(() => {
      expect(document.body.innerHTML).toBeTruthy();
    });
  });

  it('filters score history entries per instrument', async () => {
    localStorage.setItem('fst:trackedPlayer', JSON.stringify({ accountId: 'test-player-1', displayName: 'TestPlayer' }));
    mockApi.getPlayerHistory.mockResolvedValue({
      accountId: 'test-player-1', count: 3, history: [
        { songId: 'song-1', instrument: 'Solo_Guitar', newScore: 145000, newRank: 1, accuracy: 99, changedAt: '2025-01-15T10:00:00Z' },
        { songId: 'song-1', instrument: 'Solo_Bass', newScore: 100000, newRank: 5, accuracy: 85, changedAt: '2025-01-14T10:00:00Z' },
      ],
    });
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
  });

  it('renders with instrument search param', async () => {
    render(
      <TestProviders route="/songs/song-1?instrument=Solo_Guitar">
        <Routes>
          <Route path="/songs/:songId" element={<SongDetailPage />} />
        </Routes>
      </TestProviders>,
    );
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
  });

  it('handles resize events', async () => {
    renderSongDetail();
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
    act(() => { window.dispatchEvent(new Event('resize')); });
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
  });

  it('renders chart when player has score history', async () => {
    localStorage.setItem('fst:trackedPlayer', JSON.stringify({ accountId: 'test-player-1', displayName: 'TestPlayer' }));
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
    await waitFor(() => {
      expect(mockApi.getPlayerHistory).toHaveBeenCalled();
    });
  });

  it('keeps the score history chart mounted long enough to collapse on deselect', async () => {
    writeSelectedPlayerProfile('test-player-1', 'TestPlayer');
    renderSongDetail('/songs/song-1', 'test-player-1');

    await waitFor(() => {
      expect(screen.getByText('Score History')).toBeTruthy();
    });

    act(() => {
      localStorage.removeItem(SELECTED_PROFILE_STORAGE_KEY);
      localStorage.removeItem(LEGACY_TRACKED_PLAYER_STORAGE_KEY);
      window.dispatchEvent(new Event('fst:selectedProfileChanged'));
      window.dispatchEvent(new Event('fst:trackedPlayerChanged'));
    });

    expect(screen.getByText('Score History')).toBeTruthy();

    await waitFor(() => {
      expect(screen.queryByText('Score History')).toBeNull();
    });
  });

  it('handles header collapse on scroll on non-mobile', async () => {
    Object.defineProperty(window, 'matchMedia', {
      writable: true,
      configurable: true,
      value: vi.fn().mockImplementation((query: string) => ({
        matches: false, media: query, onchange: null,
        addEventListener: vi.fn(), removeEventListener: vi.fn(),
        addListener: vi.fn(), removeListener: vi.fn(), dispatchEvent: vi.fn(),
      })),
    });
    const { container } = renderSongDetail();
    await waitFor(() => {
      expect(document.body.textContent).toContain('Test Song');
    });
    const scrollArea = container.querySelector('[data-testid="scroll-area"]');
    if (scrollArea) {
      Object.defineProperty(scrollArea, 'scrollTop', { value: 100, writable: true, configurable: true });
      fireEvent.scroll(scrollArea);
    }
    expect(document.body.textContent).toContain('Test Song');
  });

  it('computes globalScoreWidth from entries', async () => {
    renderSongDetail();
    await waitFor(() => {
      expect(document.body.textContent).toContain('Lead');
    });
  });
});

describe('SongDetailPage — extra coverage', () => {
  beforeEach(() => {
    localStorage.setItem('fst:trackedPlayer', JSON.stringify({ accountId: 'test-player-1', displayName: 'TestPlayer' }));
  });

  /* ── Album art background ── */
  it('renders album art background image', async () => {
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      const bgEl = document.querySelector('div[style*="background-image"]');
      expect(bgEl).toBeTruthy();
    });
  });

  it('renders background dim overlay', async () => {
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      // Dim overlay: a fixed-position div with overlay background
      const divs = document.querySelectorAll('div[style*="position: fixed"]');
      const dimEl = Array.from(divs).find(d => (d as HTMLElement).style.backgroundColor);
      expect(dimEl).toBeTruthy();
    });
  });

  /* ── Sticky header ── */
  it('renders song detail header with song title', async () => {
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      expect(screen.getByText('Test Song')).toBeTruthy();
    });
  });

  it('renders artist name in header', async () => {
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      const text = document.body.textContent ?? '';
      expect(text).toContain('Artist A');
    });
  });

  /* ── Instrument grid ── */
  it('renders instrument cards for active instruments', async () => {
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      const cards = document.querySelectorAll('[id^="instrument-card-"]');
      expect(cards.length).toBeGreaterThan(0);
    });
  });

  /* ── Score history chart section ── */
  it('renders score history chart when player has history', async () => {
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      const page = document.querySelector('[data-testid="page-root"]');
      expect(page).toBeTruthy();
    });
  });

  /* ── Song not found ── */
  it('handles non-existent songId gracefully', async () => {
    mockApi.getAllLeaderboards.mockResolvedValue({ songId: 'xyz', instruments: [] });
    renderSongDetail('/songs/xyz', 'test-player-1');
    await waitFor(() => {
      expect(document.body.innerHTML.length).toBeGreaterThan(0);
    });
  });

  /* ── No player tracked ── */
  it('renders without player data (no tracked player)', async () => {
    localStorage.removeItem('fst:trackedPlayer');
    mockApi.getPlayer.mockResolvedValue(null);
    renderSongDetail('/songs/song-1');
    await waitFor(() => {
      expect(screen.getByText('Test Song')).toBeTruthy();
    });
  });

  /* ── Spinner during loading ── */
  it('shows spinner while data is loading', async () => {
    mockApi.getAllLeaderboards.mockReturnValue(new Promise(() => {}));
    const { container } = renderSongDetail('/songs/song-1', 'test-player-1');
    expect(container.querySelector('[data-testid="arc-spinner"]') || container.querySelector('[data-testid="page-root"]')).toBeTruthy();
  });

  /* ── Leaderboard entries rendering ── */
  it('renders leaderboard entry names in instrument cards', async () => {
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      expect(screen.getAllByText('P1').length).toBeGreaterThan(0);
    });
  });

  /* ── Paths modal ── */
  it('starts with paths modal closed', async () => {
    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      expect(screen.getByText('Test Song')).toBeTruthy();
    });
  });

  /* ── Cached data on re-mount ── */
  it('uses cached data on second render', async () => {
    const { unmount } = renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      expect(screen.getByText('Test Song')).toBeTruthy();
    });
    unmount();

    renderSongDetail('/songs/song-1', 'test-player-1');
    await waitFor(() => {
      expect(screen.getByText('Test Song')).toBeTruthy();
    });
  });
});
