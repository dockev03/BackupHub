import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiError, apiRequest } from '@/api/client'

export type DestinationStatus = 'Pending' | 'Connected'

/** One destination of GET /api/v1/destinations. Never carries the client secret nor a token. */
export interface Destination {
  id: string
  name: string
  type: 'GoogleDrive'
  rootFolder: string
  status: DestinationStatus
  clientId: string
  scope: string
  hasToken: boolean
  tokenExpiresAt: string | null
  createdAt: string
  updatedAt: string
}

/** GET /api/v1/destinations/oauth/availability. */
export interface OAuthAvailability {
  available: boolean
  /** `public_url_missing`, `not_https` or `host_is_ip` when the integrated flow cannot be used. */
  reason: string | null
  /** The URI to register in the Google OAuth client, or null when the public URL is unusable. */
  redirectUri: string | null
  scope: string
}

export interface NewDestination {
  name: string
  rootFolder: string
  clientId: string
  clientSecret: string
}

/** The answer of POST /api/v1/destinations/{id}/test when the test ran (HTTP 200). */
export interface DestinationTestResult {
  succeeded: boolean
  /** `ok` or `destination_error`. */
  code: string
  message: string | null
  durationMs: number
}

export const destinationsKey = ['destinations'] as const
export const oauthAvailabilityKey = [...destinationsKey, 'oauth-availability'] as const

const base = '/api/v1/destinations'

export function useDestinations() {
  return useQuery({
    queryKey: destinationsKey,
    queryFn: ({ signal }) => apiRequest<Destination[]>(base, { signal }),
  })
}

export function useOAuthAvailability() {
  return useQuery({
    queryKey: oauthAvailabilityKey,
    queryFn: ({ signal }) => apiRequest<OAuthAvailability>(`${base}/oauth/availability`, { signal }),
    retry: false,
  })
}

function useRefresh() {
  const client = useQueryClient()
  return () => client.invalidateQueries({ queryKey: destinationsKey })
}

/** Creates a `Pending` destination holding the OAuth client; the token comes next. */
export function useCreateDestination() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: (destination: NewDestination) =>
      apiRequest<Destination>(base, { method: 'POST', json: destination }),
    onSuccess: refresh,
  })
}

export function useUpdateDestination() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: ({ id, name, rootFolder }: { id: string; name: string; rootFolder: string }) =>
      apiRequest<Destination>(`${base}/${id}`, { method: 'PATCH', json: { name, rootFolder } }),
    onSuccess: refresh,
  })
}

export function useDeleteDestination() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: ({ id, code }: { id: string; code: string }) =>
      apiRequest<undefined>(`${base}/${id}/delete`, { method: 'POST', json: { code } }),
    onSuccess: refresh,
  })
}

/** The fallback: the text printed by `rclone authorize`, pasted as is (the server parses and checks it). */
export function useSetDestinationToken() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: ({ id, token }: { id: string; token: string }) =>
      apiRequest<Destination>(`${base}/${id}/token`, { method: 'PUT', json: { token } }),
    onSuccess: refresh,
  })
}

/** Starts the integrated flow: the answer is the Google URL the browser must go to. */
export function useStartOAuth() {
  return useMutation({
    mutationFn: (id: string) =>
      apiRequest<{ authorizationUrl: string }>(`${base}/${id}/oauth/start`, { method: 'POST' }),
  })
}

/** Asks an online agent to list the destination. The mutation is not cached: a result is read once. */
export function useTestDestination() {
  return useMutation({
    mutationFn: ({ id, agentId }: { id: string; agentId: string }) =>
      apiRequest<DestinationTestResult>(`${base}/${id}/test?agentId=${encodeURIComponent(agentId)}`, {
        method: 'POST',
      }),
  })
}

/** Stable codes of the answers the UI knows how to explain (docs/PROTOCOL.md, "Test d'une destination"). */
export const testErrorCodes = [
  'agent_offline',
  'agent_busy',
  'agent_timeout',
  'agent_error',
  'agent_not_found',
  'destination_not_connected',
  'destination_not_found',
] as const

export type TestOutcome =
  | { kind: 'success'; durationMs: number }
  | { kind: 'destination_error'; message: string | null; durationMs: number }
  | { kind: 'error'; code: (typeof testErrorCodes)[number] | 'unknown'; message: string | null }

/** Turns a test answer or failure into what the dialog shows; the `code` of the API picks the text. */
export function toTestOutcome(
  result: DestinationTestResult | undefined,
  error: unknown,
): TestOutcome | undefined {
  if (result !== undefined) {
    return result.succeeded
      ? { kind: 'success', durationMs: result.durationMs }
      : { kind: 'destination_error', message: result.message, durationMs: result.durationMs }
  }
  if (error instanceof ApiError) {
    const code = testErrorCodes.find((known) => known === error.code) ?? 'unknown'
    // `agent_error` carries the agent's own text in the problem's `message`.
    return { kind: 'error', code, message: error.detail ?? null }
  }
  return error === null || error === undefined ? undefined : { kind: 'error', code: 'unknown', message: null }
}

/** The last measure of one repository (F13); the figures are null until a first measure. */
export interface RepositoryStorage {
  repositoryId: string
  agentId: string
  path: string
  collectedAt: string | null
  storedBytes: number | null
  uncompressedBytes: number | null
  snapshotCount: number | null
}

/** One day of the trend: what the repositories took, and the account's use when known. */
export interface StoragePoint {
  /** `yyyy-MM-dd`, UTC. */
  day: string
  storedBytes: number
  quotaUsedBytes: number | null
}

/**
 * The space of one destination: `storedBytes` is what the backups take (restic), the quota figures are the whole
 * account's (rclone about), as the Google console shows them; null when the backend reports no quota.
 */
export interface DestinationStorage {
  destinationId: string
  name: string
  storedBytes: number
  quotaTotalBytes: number | null
  quotaUsedBytes: number | null
  quotaFreeBytes: number | null
  quotaTrashedBytes: number | null
  usedPercent: number | null
  warning: boolean
  collectedAt: string | null
  repositories: RepositoryStorage[]
  trend: StoragePoint[]
}

/** GET /api/v1/destinations/storage. */
export interface StorageOverview {
  warningPercent: number
  trendDays: number
  destinations: DestinationStorage[]
}

export const storageKey = [...destinationsKey, 'storage'] as const

export function useStorage() {
  return useQuery({
    queryKey: storageKey,
    queryFn: ({ signal }) => apiRequest<StorageOverview>(`${base}/storage`, { signal }),
  })
}

/** Stable codes of a refused measure (docs/PROTOCOL.md, "GetRepositoryStats"). */
export const refreshErrorCodes = ['repository_not_initialized', 'agent_offline', 'no_job'] as const

/**
 * Asks the agent to measure a repository now. The measure is stored when the agent answers (seconds to minutes), so
 * the overview is read again after a while rather than right away.
 */
export function useRefreshStorage() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (repositoryId: string) =>
      apiRequest<undefined>(`/api/v1/repositories/${repositoryId}/stats/refresh`, { method: 'POST' }),
    onSuccess: () => {
      window.setTimeout(() => {
        void client.invalidateQueries({ queryKey: storageKey })
      }, refreshDelayMs)
    },
  })
}

/**
 * Reveals the password of a repository (administrators, TOTP code asked again, audited). Never a query: `gcTime: 0`
 * keeps the password and the code out of any cache as soon as the dialog lets go of the call.
 */
export function useRevealRepositoryPassword() {
  return useMutation({
    gcTime: 0,
    mutationFn: ({ repositoryId, code }: { repositoryId: string; code: string }) =>
      apiRequest<{ password: string }>(`/api/v1/repositories/${encodeURIComponent(repositoryId)}/reveal`, {
        method: 'POST',
        json: { code },
      }),
  })
}

/** How long after an accepted refresh the overview is read again. */
export const refreshDelayMs = 15_000
