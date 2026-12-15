import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiError, apiRequest } from '@/api/client'

/** One package of GET /api/v1/agent-updates/packages (signed by the owner, checked by each agent). */
export interface UpdatePackage {
  id: string
  product: string
  version: string
  /** Platform: `linux-x64`, `linux-arm64`, `win-x64`... */
  rid: string
  sizeBytes: number
  sha256: string
  uploadedBy: string
  uploadedAt: string
}

export type AgentUpdateStatus =
  'pending' | 'downloading' | 'installing' | 'succeeded' | 'rolledBack' | 'rejected' | 'failed'

/** One update of one agent (GET /api/v1/agent-updates). */
export interface AgentUpdate {
  id: string
  agentId: string
  packageId: string
  fromVersion: string
  toVersion: string
  status: AgentUpdateStatus
  reason: string | null
  requestedBy: string
  requestedAt: string
  lastSeenAt: string
  finishedAt: string | null
}

export type RolloutStatus = 'running' | 'completed' | 'halted' | 'cancelled'

export type RolloutTargetState = 'waiting' | 'started' | 'skipped'

export interface RolloutTarget {
  agentId: string
  agentName: string
  wave: number
  state: RolloutTargetState
  skipReason: string | null
  updateId: string | null
  updateStatus: AgentUpdateStatus | null
  updateReason: string | null
}

export interface RolloutCounters {
  total: number
  waiting: number
  inProgress: number
  succeeded: number
  failed: number
  skipped: number
}

/** A rollout (GET /api/v1/agent-updates/rollouts): `targets` is null in the list. */
export interface Rollout {
  id: string
  packageId: string
  version: string
  groupId: string | null
  waveSize: number
  pilotFirst: boolean
  haltOnFailure: boolean
  status: RolloutStatus
  /** `update_failed` (halted) or `cancelled`. */
  reason: string | null
  requestedBy: string
  requestedAt: string
  finishedAt: string | null
  waveCount: number
  counters: RolloutCounters
  targets: RolloutTarget[] | null
}

export interface NewRollout {
  packageId: string
  agentIds?: string[]
  groupId?: string
  waveSize: number
  pilotFirst: boolean
  haltOnFailure: boolean
  /** The current TOTP code: asked again before code is installed on machines. */
  code: string
}

const base = '/api/v1/agent-updates'
export const packagesKey = ['agent-update-packages'] as const
export const rolloutsKey = ['agent-update-rollouts'] as const
export const updatesKey = ['agent-updates'] as const

/** Refresh period while something is moving (an update does not report on the event stream). */
const livePeriod = 4000

export function useUpdatePackages() {
  return useQuery({
    queryKey: packagesKey,
    queryFn: ({ signal }) => apiRequest<UpdatePackage[]>(`${base}/packages`, { signal }),
  })
}

/** The `.minisig` text as the header wants it: base64 of its UTF-8 bytes. */
export function signatureHeader(signature: string): string {
  let binary = ''
  for (const byte of new TextEncoder().encode(signature)) {
    binary += String.fromCodePoint(byte)
  }
  return btoa(binary)
}

export function useUploadPackage() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: ({ file, signature }: { file: File; signature: string }) =>
      apiRequest<UpdatePackage>(`${base}/packages`, {
        method: 'POST',
        body: file,
        headers: {
          'X-Package-Signature': signatureHeader(signature),
          'Content-Type': 'application/octet-stream',
        },
      }),
    onSuccess: () => client.invalidateQueries({ queryKey: packagesKey }),
  })
}

export function useDeletePackage() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (id: string) => apiRequest<undefined>(`${base}/packages/${id}`, { method: 'DELETE' }),
    onSuccess: () => client.invalidateQueries({ queryKey: packagesKey }),
  })
}

/** The rollouts, latest first. Refreshed while one of them runs. */
export function useRollouts() {
  return useQuery({
    queryKey: rolloutsKey,
    queryFn: ({ signal }) => apiRequest<Rollout[]>(`${base}/rollouts?limit=50`, { signal }),
    refetchInterval: (query) =>
      query.state.data?.some((r) => r.status === 'running') === true ? livePeriod : false,
  })
}

/** One rollout with its targets. Refreshed while it runs; the list is refreshed with it. */
export function useRollout(id: string) {
  return useQuery({
    queryKey: [...rolloutsKey, id],
    queryFn: ({ signal }) => apiRequest<Rollout>(`${base}/rollouts/${id}`, { signal }),
    placeholderData: keepPreviousData,
    refetchInterval: (query) => (query.state.data?.status === 'running' ? livePeriod : false),
  })
}

export function useCreateRollout() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (rollout: NewRollout) =>
      apiRequest<Rollout>(`${base}/rollouts`, { method: 'POST', json: rollout }),
    onSuccess: () => client.invalidateQueries({ queryKey: rolloutsKey }),
  })
}

export function useCancelRollout() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (id: string) =>
      apiRequest<Rollout>(`${base}/rollouts/${id}/cancel`, { method: 'POST', json: {} }),
    onSuccess: () =>
      Promise.all([
        client.invalidateQueries({ queryKey: rolloutsKey }),
        client.invalidateQueries({ queryKey: updatesKey }),
      ]),
  })
}

/** The updates of agents, latest first (the history), optionally of one agent. */
export function useAgentUpdates(agentId?: string) {
  return useQuery({
    queryKey: [...updatesKey, agentId ?? 'all'],
    queryFn: ({ signal }) =>
      apiRequest<AgentUpdate[]>(`${base}?limit=100${agentId === undefined ? '' : `&agentId=${agentId}`}`, {
        signal,
      }),
    refetchInterval: (query) =>
      query.state.data?.some((u) => u.finishedAt === null) === true ? livePeriod : false,
  })
}

/** Reasons the server or an agent give (stable codes) that the screens translate. */
export const knownReasons = [
  'download_failed',
  'size_mismatch',
  'unexpected_format',
  'version_mismatch',
  'no_trusted_key',
  'malformed_signature',
  'unsupported_algorithm',
  'unknown_key',
  'invalid_comment_signature',
  'malformed_comment',
  'wrong_product',
  'wrong_platform',
  'not_newer',
  'checksum_mismatch',
  'invalid_signature',
  'guard_failed',
  'agent_error',
  'install_failed',
  'no_reconnection',
  'rollback_failed',
  'timed_out',
  'agent_offline',
  'agent_timeout',
  'run_in_progress',
  'update_disabled',
  'agent_cannot_update',
  'update_in_progress',
  'agent_revoked',
  'agent_not_found',
  'package_not_found',
  'package_wrong_platform',
  'rollout_halted',
  'rollout_cancelled',
  'update_failed',
  'cancelled',
] as const

type KnownReason = (typeof knownReasons)[number]

/** The translation key of a reason code; unknown codes give '' (the screens then show the code itself). */
export function reasonKey(code: string): `updates.reasons.${KnownReason}` | '' {
  const known = knownReasons.find((reason) => reason === code)
  return known === undefined ? '' : `updates.reasons.${known}`
}

const errorCodes = [
  'invalid_code',
  'locked_out',
  'package_not_found',
  'no_eligible_agent',
  'package_in_use',
  'package_exists',
  'invalid_signature',
  'invalid_size',
  'package_too_large',
  'rollout_not_running',
] as const

type UpdateErrorKey = `updates.errors.${(typeof errorCodes)[number] | 'forbidden' | 'generic'}`

/** Maps an API error of the updates screens to a translation key under `updates.errors`. */
export function updateErrorKey(error: unknown): UpdateErrorKey {
  if (error instanceof ApiError) {
    const code = errorCodes.find((c) => c === error.code)
    if (code !== undefined) return `updates.errors.${code}`
    if (error.status === 413) return 'updates.errors.package_too_large'
    if (error.status === 403) return 'updates.errors.forbidden'
  }
  return 'updates.errors.generic'
}
