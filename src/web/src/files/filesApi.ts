import { useInfiniteQuery, useQueryClient } from '@tanstack/react-query'
import { useCallback } from 'react'
import { ApiError, apiRequest } from '@/api/client'
import type { SelectionItemType } from './selection/selection'

export type FsEntryType = SelectionItemType

/** One entry of a folder: metadata only, never content. */
export interface FsEntry {
  name: string
  type: FsEntryType
  sizeBytes: number
  /** ISO 8601, or null when unknown. */
  modifiedAt: string | null
  readable: boolean
}

/** One page of GET /api/v1/agents/{id}/fs. */
export interface DirectoryPage {
  path: string
  entries: FsEntry[]
  nextPageToken: string | null
}

/** Not under `['agents']`: presence events must not reload every folder already loaded. */
export const fsQueryKey = (agentId: string, path?: string) =>
  path === undefined ? (['agent-fs', agentId] as const) : (['agent-fs', agentId, path] as const)

/** An agent that answers "busy" is asked again after `delayMs`, up to `attempts` more times. */
export const busyRetry = { delayMs: 1_000, attempts: 3 }

const staleAfterMs = 30_000

function pagePath(agentId: string, path: string, pageToken: string | null): string {
  const params = new URLSearchParams({ path })
  if (pageToken !== null) params.set('pageToken', pageToken)
  return `/api/v1/agents/${encodeURIComponent(agentId)}/fs?${params.toString()}`
}

/**
 * The pages of one folder (`path` empty: the agent's roots), each fetched with the `nextPageToken` of the one before.
 * A reload of a loaded folder would refetch every page, so folders stay fresh for 30 s and are reloaded on demand.
 */
export function useDirectory(agentId: string, path: string, enabled = true) {
  return useInfiniteQuery({
    queryKey: fsQueryKey(agentId, path),
    initialPageParam: null as string | null,
    queryFn: ({ pageParam, signal }) =>
      apiRequest<DirectoryPage>(pagePath(agentId, path, pageParam), { signal }),
    getNextPageParam: (last) => last.nextPageToken,
    enabled,
    staleTime: staleAfterMs,
    refetchOnWindowFocus: false,
    retry: (failures, error) =>
      error instanceof ApiError && error.code === 'agent_busy' && failures < busyRetry.attempts,
    retryDelay: () => busyRetry.delayMs,
  })
}

/** Drops what is loaded for the agent (one folder, or all) so that it is read again from its first page. */
export function useResetDirectories(agentId: string) {
  const client = useQueryClient()
  return useCallback(
    (path?: string) => client.resetQueries({ queryKey: fsQueryKey(agentId, path) }),
    [client, agentId],
  )
}

export type FsErrorKind =
  'offline' | 'timeout' | 'busy' | 'forbidden' | 'notFound' | 'invalid' | 'unavailable'

/** What went wrong, from the stable `code` of the problem details (the status is only a fallback). */
export function fsErrorKind(error: unknown): FsErrorKind {
  if (!(error instanceof ApiError)) return 'unavailable'
  switch (error.code) {
    case 'agent_offline':
      return 'offline'
    case 'agent_timeout':
      return 'timeout'
    case 'agent_busy':
      return 'busy'
    case 'forbidden_path':
      return 'forbidden'
    case 'path_not_found':
      return 'notFound'
    case 'invalid_path':
      return 'invalid'
    default:
      return 'unavailable'
  }
}
