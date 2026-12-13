import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiError, apiRequest } from '@/api/client'

/** The lifecycle of a maintenance operation (check, restore test, deletion), as the API names it. */
export type OperationStatus =
  'Scheduled' | 'Pending' | 'Running' | 'Succeeded' | 'Failed' | 'Cancelled' | 'Lost'

export type OperationTrigger = 'Scheduled' | 'Manual'

/** Waiting for the agent or running on it: the screen reads the operation again until it ends. */
export const isOperationActive = (status: OperationStatus) => status === 'Pending' || status === 'Running'

export type IntegrityHealth = 'healthy' | 'damaged' | 'failed' | 'unknown'

export interface IntegritySettings {
  enabled: boolean
  intervalDays: number
  subsetPercent: number
  fullMonthly: boolean
}

export interface IntegrityCheck {
  id: string
  repositoryId: string
  jobId: string
  agentId: string
  readDataPercent: number
  trigger: OperationTrigger
  status: OperationStatus
  requestedAt: string
  startedAt: string | null
  finishedAt: string | null
  durationMs: number | null
  message: string | null
  damaged: boolean | null
  errorCount: number | null
  brokenPacks: string[]
  errors: string[]
}

/** GET /api/v1/repositories/integrity: one entry per repository (an agent and a destination). */
export interface RepositoryIntegrity {
  repositoryId: string
  agentId: string
  destinationId: string
  initialized: boolean
  settings: IntegritySettings
  health: IntegrityHealth
  nextCheckAt: string | null
  checks: IntegrityCheck[]
}

export type RestoreTestFileResult = 'Identical' | 'Verified' | 'Different' | 'Missing'

export interface RestoreTestFile {
  snapshotId: string
  path: string
  size: number
  result: RestoreTestFileResult
}

export interface RestoreTest {
  id: string
  jobId: string
  agentId: string
  sampleSize: number
  trigger: OperationTrigger
  status: OperationStatus
  requestedAt: string
  startedAt: string | null
  finishedAt: string | null
  durationMs: number | null
  message: string | null
  passed: boolean | null
  snapshotId: string | null
  candidateFiles: number | null
  temporaryFilesLeft: boolean
  files: RestoreTestFile[]
}

export interface RestoreTestSettings {
  enabled: boolean
  intervalDays: number
  sampleSize: number
}

export interface JobRestoreTests {
  jobId: string
  settings: RestoreTestSettings
  nextTestAt: string | null
  tests: RestoreTest[]
}

export interface DeletionRequest {
  id: string
  jobId: string
  agentId: string
  snapshotIds: string[]
  minimumAgeDays: number
  status: OperationStatus
  requestedAt: string
  effectiveAt: string
  startedAt: string | null
  finishedAt: string | null
  message: string | null
}

export interface ProtectionSettings {
  minimumRetentionDays: number | null
  deletionGraceHours: number | null
  effectiveMinimumRetentionDays: number
  effectiveDeletionGraceHours: number
  updatedAt: string | null
}

/** The values a repository or a tenant starts with (PROTOCOL.md, F26): going under them is the audited unlock of S15. */
export const protectionDefaults = { minimumRetentionDays: 7, deletionGraceHours: 24 } as const

const integrityKey = ['repository-integrity'] as const
export const restoreTestsKey = (jobId: string) => ['restore-tests', jobId] as const
export const deletionsKey = (jobId: string) => ['deletion-requests', jobId] as const
export const protectionKey = ['protection-settings'] as const

/** Checks and tests are reported by the agent; until then the lists are read again every 3 s. */
const activePollMs = 3000

export function useRepositoryIntegrity() {
  return useQuery({
    queryKey: integrityKey,
    queryFn: ({ signal }) => apiRequest<RepositoryIntegrity[]>('/api/v1/repositories/integrity', { signal }),
    refetchInterval: (query) =>
      query.state.data?.some((r) => r.checks.some((c) => isOperationActive(c.status))) === true
        ? activePollMs
        : false,
  })
}

export function useSaveIntegritySettings(repositoryId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (settings: IntegritySettings) =>
      apiRequest<IntegritySettings>(`/api/v1/repositories/${encodeURIComponent(repositoryId)}/integrity`, {
        method: 'PUT',
        json: settings,
      }),
    onSettled: () => client.invalidateQueries({ queryKey: integrityKey }),
  })
}

export function useStartIntegrityCheck(repositoryId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: () =>
      apiRequest<IntegrityCheck>(
        `/api/v1/repositories/${encodeURIComponent(repositoryId)}/integrity/checks`,
        {
          method: 'POST',
        },
      ),
    onSettled: () => client.invalidateQueries({ queryKey: integrityKey }),
  })
}

export function useCancelOperation() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (operationId: string) =>
      apiRequest<undefined>(`/api/v1/maintenance/${encodeURIComponent(operationId)}/cancel`, {
        method: 'POST',
      }),
    onSettled: async () => {
      await Promise.all([
        client.invalidateQueries({ queryKey: integrityKey }),
        client.invalidateQueries({ queryKey: ['restore-tests'] }),
      ])
    },
  })
}

export function useRestoreTests(jobId: string) {
  return useQuery({
    queryKey: restoreTestsKey(jobId),
    queryFn: ({ signal }) =>
      apiRequest<JobRestoreTests>(`/api/v1/jobs/${encodeURIComponent(jobId)}/restore-tests`, { signal }),
    refetchInterval: (query) =>
      query.state.data?.tests.some((test) => isOperationActive(test.status)) === true ? activePollMs : false,
  })
}

export function useSaveRestoreTestSettings(jobId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (settings: RestoreTestSettings) =>
      apiRequest<RestoreTestSettings>(`/api/v1/jobs/${encodeURIComponent(jobId)}/restore-tests/settings`, {
        method: 'PUT',
        json: settings,
      }),
    onSettled: () => client.invalidateQueries({ queryKey: restoreTestsKey(jobId) }),
  })
}

export function useStartRestoreTest(jobId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: () =>
      apiRequest<RestoreTest>(`/api/v1/jobs/${encodeURIComponent(jobId)}/restore-tests`, { method: 'POST' }),
    onSettled: () => client.invalidateQueries({ queryKey: restoreTestsKey(jobId) }),
  })
}

/** The report of a test as a file: the browser downloads it with the session cookie. */
export const restoreTestReportUrl = (testId: string) =>
  `/api/v1/restore-tests/${encodeURIComponent(testId)}/report`

/** A deletion request waits (Scheduled) for its grace period, then goes to the agent: read again while one is open. */
export function useDeletionRequests(jobId: string) {
  return useQuery({
    queryKey: deletionsKey(jobId),
    queryFn: ({ signal }) =>
      apiRequest<DeletionRequest[]>(`/api/v1/jobs/${encodeURIComponent(jobId)}/deletion-requests`, {
        signal,
      }),
    refetchInterval: (query) =>
      query.state.data?.some((d) => d.status === 'Scheduled' || isOperationActive(d.status)) === true
        ? 10_000
        : false,
  })
}

/** The body of POST /api/v1/jobs/{id}/deletion-requests: full snapshot ids and the current TOTP code. */
export interface DeletionInput {
  snapshotIds: string[]
  code: string
}

export function useScheduleDeletion(jobId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (input: DeletionInput) =>
      apiRequest<DeletionRequest>(`/api/v1/jobs/${encodeURIComponent(jobId)}/deletion-requests`, {
        method: 'POST',
        json: input,
      }),
    onSettled: () => client.invalidateQueries({ queryKey: deletionsKey(jobId) }),
  })
}

export function useCancelDeletion(jobId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (id: string) =>
      apiRequest<DeletionRequest>(`/api/v1/deletion-requests/${encodeURIComponent(id)}/cancel`, {
        method: 'POST',
      }),
    onSettled: () => client.invalidateQueries({ queryKey: deletionsKey(jobId) }),
  })
}

export function useProtection() {
  return useQuery({
    queryKey: protectionKey,
    queryFn: ({ signal }) => apiRequest<ProtectionSettings>('/api/v1/settings/protection', { signal }),
  })
}

/** Null for a value means "back to the default". The TOTP code is always required. */
export interface ProtectionInput {
  minimumRetentionDays: number | null
  deletionGraceHours: number | null
  code: string
}

export function useSaveProtection() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (input: ProtectionInput) =>
      apiRequest<ProtectionSettings>('/api/v1/settings/protection', { method: 'PUT', json: input }),
    onSettled: () => client.invalidateQueries({ queryKey: protectionKey }),
  })
}

/** The stable API codes these screens word for the person; anything else is generic. */
export const maintenanceCodes = [
  'repository_not_initialized',
  'repository_without_job',
  'operation_in_progress',
  'agent_offline',
  'run_in_progress',
  'snapshot_too_recent',
  'snapshot_unknown',
  'not_cancellable',
  'invalid_code',
  'locked_out',
  'agent_error',
] as const

export type MaintenanceFailure = (typeof maintenanceCodes)[number] | 'invalid' | 'notFound' | 'generic'

/** What went wrong, from the stable `code` of the problem details; a 400 without code is a refused value. */
export function maintenanceFailureOf(error: unknown): MaintenanceFailure | null {
  if (error === null || error === undefined) return null
  if (error instanceof ApiError) {
    const code = maintenanceCodes.find((c) => c === error.code)
    if (code !== undefined) return code
    if (error.status === 400) return 'invalid'
    if (error.status === 404) return 'notFound'
  }
  return 'generic'
}

/** The agent's own words, for `agent_error` only (the agent strips secrets). */
export const maintenanceDetailOf = (error: unknown) =>
  error instanceof ApiError && error.code === 'agent_error' ? error.detail : undefined
