import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'

export type RunStatus = 'Running' | 'Succeeded' | 'Failed' | 'Cancelled' | 'Lost'

/** One run of GET /api/v1/runs. */
export interface JobRun {
  id: string
  jobId: string
  agentId: string
  trigger: 'Scheduled' | 'Manual' | 'LocalTray'
  status: RunStatus
  startedAt: string
  finishedAt: string | null
  snapshotId: string | null
  filesNew: number | null
  filesChanged: number | null
  filesUnmodified: number | null
  dataAddedBytes: number | null
  totalBytesProcessed: number | null
  durationMs: number | null
  errorMessage: string | null
}

export interface RunPage {
  items: JobRun[]
  nextPageToken: string | null
}

export interface RunFilters {
  jobId?: string | undefined
  agentId?: string | undefined
}

/** Progress of a running run, as relayed by the `run` event (numbers only). */
export interface RunProgress {
  percentDone: number
  filesDone: number
  totalFiles: number
  bytesDone: number
  totalBytes: number
  errorCount: number
  secondsElapsed: number
  secondsRemaining: number
}

export const runsKey = ['runs'] as const
export const runProgressKey = (runId: string) => ['run-progress', runId] as const
const base = '/api/v1/runs'

export function useRuns(filters: RunFilters, pageSize = 50) {
  return useInfiniteQuery({
    queryKey: [...runsKey, filters, pageSize],
    initialPageParam: '',
    queryFn: ({ pageParam, signal }) => {
      const params = new URLSearchParams({ pageSize: String(pageSize) })
      if (filters.jobId !== undefined) params.set('jobId', filters.jobId)
      if (filters.agentId !== undefined) params.set('agentId', filters.agentId)
      if (pageParam !== '') params.set('pageToken', pageParam)
      return apiRequest<RunPage>(`${base}?${params.toString()}`, { signal })
    },
    getNextPageParam: (page) => page.nextPageToken ?? undefined,
  })
}

/**
 * The last progress of a run, kept in the query cache by the event stream (never fetched): undefined until the first
 * `progress` event.
 */
export function useRunProgress(runId: string) {
  return useQuery<RunProgress | null>({
    queryKey: runProgressKey(runId),
    queryFn: () => null,
    enabled: false,
    staleTime: Infinity,
    gcTime: 5 * 60_000,
  }).data
}

export function useCancelRun() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (id: string) => apiRequest<undefined>(`${base}/${id}/cancel`, { method: 'POST' }),
    onSettled: () => client.invalidateQueries({ queryKey: runsKey }),
  })
}
