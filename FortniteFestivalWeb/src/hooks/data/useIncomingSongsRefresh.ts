import { useEffect } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '../../api/queryKeys';
import { useAppWebSocket } from './useAppWebSocket';

/**
 * Refreshes live song catalog data as soon as the service reports a change,
 * including publication-ahead metadata and generated path artifacts.
 */
export function useIncomingSongsRefresh() {
  const queryClient = useQueryClient();
  const { subscribe } = useAppWebSocket();

  useEffect(() => subscribe(message => {
    if (message.type !== 'songs_changed') return;
    void queryClient.invalidateQueries({
      queryKey: queryKeys.songs(),
    });
    void queryClient.invalidateQueries({
      queryKey: queryKeys.incomingSongs(),
    });
  }), [queryClient, subscribe]);
}
