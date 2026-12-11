import { describe, it, expect, vi, beforeEach } from 'vitest';
import { renderHook, act, waitFor } from '@testing-library/react';
import type { ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { FestivalProvider, useFestival } from '../../src/contexts/FestivalContext';
import {
  clearSongsCache,
  PUBLIC_CATALOG_CACHE_SCOPE,
  SONGS_CACHE_KEY,
  SONGS_CACHE_VERSION,
} from '../../src/api/songsCache';
import { setPublicationForTests } from '../../src/api/publication';

vi.mock('../../src/api/client', () => ({
  api: {
    getSongs: vi.fn(),
    getIncomingSongs: vi.fn(),
  },
}));

import { api } from '../../src/api/client';
import { mergeIncomingSongs } from '../../src/contexts/FestivalContext';
const mockGetSongs = api.getSongs as ReturnType<typeof vi.fn>;
const mockGetIncomingSongs = api.getIncomingSongs as ReturnType<typeof vi.fn>;

let testQc: QueryClient;

function wrapper({ children }: { children: ReactNode }) {
  return <QueryClientProvider client={testQc}><FestivalProvider>{children}</FestivalProvider></QueryClientProvider>;
}

beforeEach(() => {
  vi.clearAllMocks();
  localStorage.clear();
  clearSongsCache();
  setPublicationForTests(42, false);
  testQc = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } });
  mockGetIncomingSongs.mockResolvedValue({ count: 0, songs: [] });
});

describe('mergeIncomingSongs', () => {
  const published = [{ songId: 'a', title: 'A published', artist: 'X' }];

  it('returns the published array unchanged when nothing is incoming', () => {
    expect(mergeIncomingSongs(published, undefined)).toBe(published);
    expect(mergeIncomingSongs(published, [])).toBe(published);
  });

  it('appends only songs missing from the publication and marks them', () => {
    const merged = mergeIncomingSongs(published, [
      { songId: 'a', title: 'A live rename', artist: 'X' },
      { songId: 'b', title: 'B', artist: 'Y' },
    ]);
    expect(merged.map(song => song.title)).toEqual(['A published', 'B']);
    expect(merged[1]?.awaitingPublication).toBe(true);
    expect(merged[0]?.awaitingPublication).toBeUndefined();
  });

  it('preserves live metadata and generated paths while deduplicating incoming songs', () => {
    const live = {
      songId: 'a',
      title: 'Live title',
      artist: 'X',
      awaitingPublication: true,
      maxScores: { Solo_Guitar: 209100 },
      pathArtifactGenerationId: 'generation-live',
    };

    expect(mergeIncomingSongs([live], [
      {
        songId: 'a',
        title: 'Incoming fallback',
        artist: 'X',
        awaitingPublication: true,
      },
      {
        songId: 'b',
        title: 'New incoming',
        artist: 'Y',
        maxScores: { Solo_Bass: 120000 },
        pathArtifactGenerationId: 'generation-new',
      },
    ])).toEqual([
      live,
      {
        songId: 'b',
        title: 'New incoming',
        artist: 'Y',
        maxScores: { Solo_Bass: 120000 },
        pathArtifactGenerationId: 'generation-new',
        awaitingPublication: true,
      },
    ]);
  });
});

describe('FestivalContext', () => {
  it('lists ingested songs immediately without waiting for publication', async () => {
    mockGetSongs.mockResolvedValue({ count: 1, songs: [{ songId: 's1', title: 'Song 1', artist: 'A' }], currentSeason: 5 });
    mockGetIncomingSongs.mockResolvedValue({ count: 1, songs: [{ songId: 'new', title: 'New Song', artist: 'B' }] });
    const { result } = renderHook(() => useFestival(), { wrapper });
    await waitFor(() => expect(result.current.state.songs).toHaveLength(2));
    expect(result.current.state.songs[1]).toMatchObject({ songId: 'new', awaitingPublication: true });
  });

  it('keeps the published catalog when incoming songs fail to load', async () => {
    mockGetSongs.mockResolvedValue({ count: 1, songs: [{ songId: 's1', title: 'Song 1', artist: 'A' }], currentSeason: 5 });
    mockGetIncomingSongs.mockRejectedValue(new Error('503'));
    const { result } = renderHook(() => useFestival(), { wrapper });
    await waitFor(() => expect(result.current.state.isLoading).toBe(false));
    expect(result.current.state.songs).toHaveLength(1);
    expect(result.current.state.error).toBeNull();
  });

  it('starts in loading state', () => {
    mockGetSongs.mockReturnValue(new Promise(() => {})); // never resolves
    const { result } = renderHook(() => useFestival(), { wrapper });
    expect(result.current.state.isLoading).toBe(true);
    expect(result.current.state.songs).toEqual([]);
  });

  it('loads songs on mount', async () => {
    mockGetSongs.mockResolvedValue({ songs: [{ songId: 's1', title: 'Song 1', artist: 'A' }], currentSeason: 5 });
    const { result } = renderHook(() => useFestival(), { wrapper });
    await waitFor(() => expect(result.current.state.isLoading).toBe(false));
    expect(result.current.state.songs).toHaveLength(1);
    expect(result.current.state.currentSeason).toBe(5);
    expect(result.current.state.error).toBeNull();
  });

  it('sets error on fetch failure', async () => {
    mockGetSongs.mockRejectedValue(new Error('Network fail'));
    const { result } = renderHook(() => useFestival(), { wrapper });
    await waitFor(() => expect(result.current.state.isLoading).toBe(false));
    expect(result.current.state.error).toBe('Network fail');
    expect(result.current.state.songs).toEqual([]);
  });

  it('parses one validated placeholder and preserves it when the refetch fails', async () => {
    const cached = {
      count: 1,
      currentSeason: 4,
      songs: [{ songId: 'cached', title: 'Cached', artist: 'Artist' }],
    };
    localStorage.setItem(SONGS_CACHE_KEY, JSON.stringify({
      version: SONGS_CACHE_VERSION,
      scope: PUBLIC_CATALOG_CACHE_SCOPE,
      publicationId: 42,
      data: cached,
      etag: '"cached"',
    }));
    const parse = vi.spyOn(JSON, 'parse');
    mockGetSongs.mockRejectedValue(new Error('Offline'));

    const { result } = renderHook(() => useFestival(), { wrapper });

    expect(result.current.state.songs).toEqual(cached.songs);
    expect(result.current.state.currentSeason).toBe(4);
    await waitFor(() => expect(result.current.state.error).toBe('Offline'));
    expect(result.current.state.songs).toEqual(cached.songs);
    expect(parse).toHaveBeenCalledTimes(1);
  });

  it('keeps local placeholder and network normalization in parity', async () => {
    const response = {
      count: 1,
      currentSeason: 6,
      songs: [{ songId: 'same', title: 'Same Song', artist: 'Artist' }],
    };
    localStorage.setItem(SONGS_CACHE_KEY, JSON.stringify({
      version: SONGS_CACHE_VERSION,
      scope: PUBLIC_CATALOG_CACHE_SCOPE,
      publicationId: 42,
      data: response,
      etag: '"same"',
    }));
    mockGetSongs.mockResolvedValue(response);

    const { result } = renderHook(() => useFestival(), { wrapper });

    expect(result.current.state.songs).toEqual(response.songs);
    await waitFor(() => expect(mockGetSongs).toHaveBeenCalledTimes(1));
    expect(result.current.state.songs).toEqual(response.songs);
    expect(result.current.state.currentSeason).toBe(response.currentSeason);
  });

  it('refresh reloads data', async () => {
    mockGetSongs.mockResolvedValueOnce({ songs: [], currentSeason: 1 });
    const { result } = renderHook(() => useFestival(), { wrapper });
    await waitFor(() => expect(result.current.state.isLoading).toBe(false));

    mockGetSongs.mockResolvedValueOnce({ songs: [{ songId: 's2', title: 'X', artist: 'Y' }], currentSeason: 2 });
    await act(async () => { await result.current.actions.refresh(); });
    await waitFor(() => expect(result.current.state.songs).toHaveLength(1));
    expect(result.current.state.currentSeason).toBe(2);
  });

  it('throws when used outside provider', () => {
    expect(() => renderHook(() => useFestival())).toThrow('useFestival must be used within a FestivalProvider');
  });

  it('shows fallback message for non-Error rejection', async () => {
    mockGetSongs.mockRejectedValue('string-error');
    const { result } = renderHook(() => useFestival(), { wrapper });
    await waitFor(() => expect(result.current.state.isLoading).toBe(false));
    expect(result.current.state.error).toBe('Failed to load songs');
  });
});
