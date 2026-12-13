import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiError, apiRequest } from '@/api/client'
import type { DirectoryPage } from '@/files/filesApi'
import { busyRetry } from '@/files/filesApi'
import type { RestoreStatus } from '@/databases/databasesApi'

/** One snapshot of a job's repository, as GET /api/v1/jobs/{id}/snapshots lists it (most recent last from restic). */
export interface Snapshot {
  id: string
  shortId: string
  time: string
  hostname: string
  paths: string[]
  tags: string[]
  parent: string | null
  totalFilesProcessed: number | null
  totalBytesProcessed: number | null
  dataAddedBytes: number | null
}

export interface SnapshotList {
  snapshots: Snapshot[]
  /** More than 1 000 snapshots: only the most recent are listed. */
  truncated: boolean
}

export type SnapshotKind = 'all' | 'paths' | 'database' | 'compose'

/** What a snapshot holds, from the tags the agent puts on it. */
export function snapshotKindOf(snapshot: Snapshot): Exclude<SnapshotKind, 'all'> {
  if (snapshot.tags.some((tag) => tag.startsWith('bh-db:'))) return 'database'
  if (snapshot.tags.some((tag) => tag.startsWith('bh-compose:'))) return 'compose'
  return 'paths'
}

export interface SnapshotFilter {
  kind: SnapshotKind
  instanceId?: string
  database?: string
  project?: string
}

export type SnapshotChangeKind = 'added' | 'removed' | 'modified' | 'typeChanged' | 'metadata'

export interface SnapshotDiff {
  from: string
  to: string
  changes: { path: string; kind: SnapshotChangeKind }[]
  truncated: boolean
  statistics: {
    changedFiles: number
    addedFiles: number
    addedDirs: number
    addedOthers: number
    addedBytes: number
    removedFiles: number
    removedDirs: number
    removedOthers: number
    removedBytes: number
  }
}

/** A file restore (F21, F25), as GET /api/v1/file-restores/{id} returns it. */
export interface FileRestore {
  id: string
  jobId: string
  sourceAgentId: string
  targetAgentId: string
  crossAgent: boolean
  snapshotId: string
  paths: string[]
  status: RestoreStatus
  requestedAt: string
  startedAt: string | null
  finishedAt: string | null
  restoreDirectory: string | null
  entriesRestored: number | null
  bytesRestored: number | null
  durationMs: number | null
  message: string | null
}

/** The body of POST /api/v1/jobs/{id}/snapshots/{snapshotId}/restore. */
export interface FileRestoreRequest {
  /** Empty or absent: the whole snapshot. */
  paths?: string[]
  /** Absent: the job's own agent. */
  targetAgentId?: string
  /** The current TOTP code, required for another agent. */
  code?: string
}

const jobsBase = '/api/v1/jobs'
const restoresBase = '/api/v1/file-restores'

export const snapshotsKey = (jobId: string) => ['job-snapshots', jobId] as const
export const fileRestoresKey = ['file-restores'] as const

export const isRestoreActive = (status: RestoreStatus) => status === 'pending' || status === 'running'

/** Snapshots are read through the agent: kept for a minute, asked again on demand rather than on focus. */
const staleAfterMs = 60_000

const busy = (failures: number, error: unknown) =>
  error instanceof ApiError && error.code === 'agent_busy' && failures < busyRetry.attempts

export function snapshotsPath(jobId: string, filter: SnapshotFilter): string {
  const params = new URLSearchParams({ kind: filter.kind })
  if (filter.instanceId !== undefined && filter.instanceId !== '') params.set('instanceId', filter.instanceId)
  if (filter.database !== undefined && filter.database !== '') params.set('database', filter.database)
  if (filter.project !== undefined && filter.project !== '') params.set('project', filter.project)
  return `${jobsBase}/${encodeURIComponent(jobId)}/snapshots?${params.toString()}`
}

/** `maxAgeMs`: how long a cached list is trusted; 0 reads it again each time it is shown (a deletion is chosen from fresh data). */
export function useSnapshots(
  jobId: string | undefined,
  filter: SnapshotFilter,
  enabled = true,
  maxAgeMs = staleAfterMs,
) {
  return useQuery({
    queryKey: [...snapshotsKey(jobId ?? ''), 'list', filter],
    queryFn: ({ signal }) => apiRequest<SnapshotList>(snapshotsPath(jobId ?? '', filter), { signal }),
    enabled: enabled && jobId !== undefined && jobId !== '',
    staleTime: maxAgeMs,
    refetchOnWindowFocus: false,
    retry: busy,
    retryDelay: () => busyRetry.delayMs,
  })
}

export function treePath(jobId: string, snapshotId: string, path: string, pageToken: string | null): string {
  const params = new URLSearchParams({ path })
  if (pageToken !== null) params.set('pageToken', pageToken)
  return `${jobsBase}/${encodeURIComponent(jobId)}/snapshots/${encodeURIComponent(snapshotId)}/tree?${params.toString()}`
}

/** The pages of one folder of a snapshot (a snapshot never changes: its folders never go stale). */
export function useSnapshotTree(jobId: string, snapshotId: string, path: string) {
  return useInfiniteQuery({
    queryKey: [...snapshotsKey(jobId), 'tree', snapshotId, path],
    initialPageParam: null as string | null,
    queryFn: ({ pageParam, signal }) =>
      apiRequest<DirectoryPage>(treePath(jobId, snapshotId, path, pageParam), { signal }),
    getNextPageParam: (last) => last.nextPageToken,
    staleTime: Infinity,
    refetchOnWindowFocus: false,
    retry: busy,
    retryDelay: () => busyRetry.delayMs,
  })
}

export function diffPath(jobId: string, from: string, to: string): string {
  const params = new URLSearchParams({ from, to })
  return `${jobsBase}/${encodeURIComponent(jobId)}/snapshots/diff?${params.toString()}`
}

export function useSnapshotDiff(jobId: string, from: string, to: string) {
  return useQuery({
    queryKey: [...snapshotsKey(jobId), 'diff', from, to],
    queryFn: ({ signal }) => apiRequest<SnapshotDiff>(diffPath(jobId, from, to), { signal }),
    staleTime: Infinity,
    refetchOnWindowFocus: false,
    retry: busy,
    retryDelay: () => busyRetry.delayMs,
  })
}

export function useRestoreFiles(jobId: string, snapshotId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (request: FileRestoreRequest) =>
      apiRequest<FileRestore>(
        `${jobsBase}/${encodeURIComponent(jobId)}/snapshots/${encodeURIComponent(snapshotId)}/restore`,
        { method: 'POST', json: request },
      ),
    onSettled: () => client.invalidateQueries({ queryKey: fileRestoresKey }),
  })
}

/** The restores of a job, newest first; read again every 3 s while one of them is pending or running. */
export function useFileRestores(jobId: string) {
  return useQuery({
    queryKey: [...fileRestoresKey, 'job', jobId],
    queryFn: ({ signal }) =>
      apiRequest<FileRestore[]>(`${restoresBase}?${new URLSearchParams({ jobId }).toString()}`, { signal }),
    refetchInterval: (query) =>
      query.state.data?.some((r) => isRestoreActive(r.status)) === true ? 3000 : false,
  })
}

export function useFileRestore(id: string | null) {
  return useQuery({
    queryKey: [...fileRestoresKey, 'one', id],
    queryFn: ({ signal }) => apiRequest<FileRestore>(`${restoresBase}/${id ?? ''}`, { signal }),
    enabled: id !== null,
    refetchInterval: (query) => {
      const status = query.state.data?.status
      return status === undefined || isRestoreActive(status) ? 2000 : false
    },
  })
}

export function useCancelFileRestore() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (id: string) =>
      apiRequest<undefined>(`${restoresBase}/${encodeURIComponent(id)}/cancel`, { method: 'POST' }),
    onSettled: () => client.invalidateQueries({ queryKey: fileRestoresKey }),
  })
}

/** The API codes a snapshot or restore screen words for the person; anything else is generic. */
export const knownCodes = [
  'agent_offline',
  'agent_timeout',
  'agent_busy',
  'agent_error',
  'agent_revoked',
  'agent_too_old',
  'snapshot_not_found',
  'invalid_request',
  'run_in_progress',
  'restore_disabled',
  'restore_target_not_found',
  'restore_not_running',
  'invalid_code',
  'locked_out',
] as const

export type SnapshotFailure = (typeof knownCodes)[number] | 'invalid' | 'notFound' | 'generic'

/** What went wrong, from the stable `code` of the problem details; a 400 without code is a refused value. */
export function failureOf(error: unknown): SnapshotFailure | null {
  if (error === null || error === undefined) return null
  if (error instanceof ApiError) {
    const code = knownCodes.find((c) => c === error.code)
    if (code !== undefined) return code
    if (error.status === 400) return 'invalid'
    if (error.status === 404) return 'notFound'
  }
  return 'generic'
}

/** The agent's own words, for `agent_error` only (never a secret: the agent strips them). */
export const agentDetailOf = (error: unknown) =>
  error instanceof ApiError && error.code === 'agent_error' ? error.detail : undefined
