import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'
import { agentsQueryKey } from '@/events/serverEvents'

export type AgentPresence = 'Online' | 'Offline' | 'Revoked'

/** A group or a tag as an agent carries it. `color` is a key of `labelColors`. */
export interface LabelRef {
  id: string
  name: string
  color: string
}

/** One row of GET /api/v1/agents. */
export interface AgentSummary {
  id: string
  name: string
  hostname: string
  os: string
  arch: string
  agentVersion: string
  presence: AgentPresence
  lastSeenAt: string | null
  enrolledAt: string
  groups: LabelRef[]
  tags: LabelRef[]
}

export interface AgentCertificate {
  thumbprint: string
  serialNumber: string
  notBefore: string
  notAfter: string
}

/** GET /api/v1/agents/{id}. */
export interface AgentDetail {
  summary: AgentSummary
  osVersion: string
  resticVersion: string
  rcloneVersion: string
  allowedRoots: string[]
  availableHooks: string[]
  certificate: AgentCertificate | null
}

export type LabelKind = 'group' | 'tag'

/** GET /api/v1/agent-groups and /agent-tags. */
export interface AgentLabel extends LabelRef {
  agentCount: number
}

export interface AgentFilters {
  group?: string | undefined
  tag?: string | undefined
  /** `online`, `offline` or `revoked`. */
  status?: string | undefined
  q?: string | undefined
}

/** POST /api/v1/enrollment-tokens. The token is in this answer only. */
export interface CreatedEnrollmentToken {
  id: string
  token: string
  label: string
  expiresAt: string
  caFingerprint: string
  agentsPort: number
}

export interface EnrollmentTokenItem {
  id: string
  label: string
  expiresAt: string
  consumedAt: string | null
  consumedByAgentId: string | null
  state: string
}

const labelPaths: Record<LabelKind, string> = {
  group: '/api/v1/agent-groups',
  tag: '/api/v1/agent-tags',
}

/** Under `['agents']`: the presence events of the server stream (2b-2b) refresh all of them. */
export const agentListKey = (filters: AgentFilters) => [...agentsQueryKey, 'list', filters] as const
export const agentDetailKey = (id: string) => [...agentsQueryKey, 'detail', id] as const
export const enrollmentTokensKey = [...agentsQueryKey, 'enrollment-tokens'] as const
export const labelsKey = (kind: LabelKind) => ['agent-labels', kind] as const

function listPath(filters: AgentFilters): string {
  const params = new URLSearchParams()
  for (const name of ['group', 'tag', 'status', 'q'] as const) {
    const value = filters[name]
    if (value !== undefined && value !== '') params.set(name, value)
  }
  const query = params.toString()
  return `/api/v1/agents${query === '' ? '' : `?${query}`}`
}

export function useAgents(filters: AgentFilters) {
  return useQuery({
    queryKey: agentListKey(filters),
    queryFn: ({ signal }) => apiRequest<AgentSummary[]>(listPath(filters), { signal }),
    placeholderData: keepPreviousData,
  })
}

export function useAgent(id: string | undefined) {
  return useQuery({
    queryKey: agentDetailKey(id ?? ''),
    queryFn: ({ signal }) => apiRequest<AgentDetail>(`/api/v1/agents/${id ?? ''}`, { signal }),
    enabled: id !== undefined,
    retry: false,
  })
}

export function useAgentLabels(kind: LabelKind) {
  return useQuery({
    queryKey: labelsKey(kind),
    queryFn: ({ signal }) => apiRequest<AgentLabel[]>(labelPaths[kind], { signal }),
  })
}

/** Names, colours and counts changed: the lists of agents show them too. */
function useRefreshLabels(kind: LabelKind) {
  const client = useQueryClient()
  return () =>
    Promise.all([
      client.invalidateQueries({ queryKey: labelsKey(kind) }),
      client.invalidateQueries({ queryKey: agentsQueryKey }),
    ])
}

export function useCreateLabel(kind: LabelKind) {
  const refresh = useRefreshLabels(kind)
  return useMutation({
    mutationFn: (label: { name: string; color: string }) =>
      apiRequest<AgentLabel>(labelPaths[kind], { method: 'POST', json: label }),
    onSuccess: refresh,
  })
}

export function useUpdateLabel(kind: LabelKind) {
  const refresh = useRefreshLabels(kind)
  return useMutation({
    mutationFn: ({ id, ...label }: { id: string; name: string; color: string }) =>
      apiRequest<AgentLabel>(`${labelPaths[kind]}/${id}`, { method: 'PATCH', json: label }),
    onSuccess: refresh,
  })
}

export function useDeleteLabel(kind: LabelKind) {
  const refresh = useRefreshLabels(kind)
  return useMutation({
    mutationFn: (id: string) => apiRequest<undefined>(`${labelPaths[kind]}/${id}`, { method: 'DELETE' }),
    onSuccess: refresh,
  })
}

/** Replaces the groups or the tags of an agent. */
export function useAssignLabels(kind: LabelKind, agentId: string) {
  const refresh = useRefreshLabels(kind)
  return useMutation({
    mutationFn: (ids: string[]) =>
      apiRequest<undefined>(`/api/v1/agents/${agentId}/${kind === 'group' ? 'groups' : 'tags'}`, {
        method: 'PUT',
        json: { ids },
      }),
    onSuccess: refresh,
  })
}

export function useRenameAgent(agentId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (name: string) =>
      apiRequest<undefined>(`/api/v1/agents/${agentId}`, { method: 'PATCH', json: { name } }),
    onSuccess: () => client.invalidateQueries({ queryKey: agentsQueryKey }),
  })
}

export function useRevokeAgent(agentId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (code: string) =>
      apiRequest<undefined>(`/api/v1/agents/${agentId}/revoke`, { method: 'POST', json: { code } }),
    onSuccess: () => client.invalidateQueries({ queryKey: agentsQueryKey }),
  })
}

/**
 * Creates an enrollment token. `gcTime: 0`: the clear token lives only in the component that asked for it and is
 * dropped from memory as soon as that component goes (never in a cache, never in the storage of the browser).
 */
export function useCreateEnrollmentToken() {
  return useMutation({
    gcTime: 0,
    mutationFn: (label: string) =>
      apiRequest<CreatedEnrollmentToken>('/api/v1/enrollment-tokens', { method: 'POST', json: { label } }),
  })
}

/** The tokens, newest first; refreshed by the presence events (an agent that enrols appears as consumed). */
export function useEnrollmentTokens(enabled: boolean) {
  return useQuery({
    queryKey: enrollmentTokensKey,
    queryFn: ({ signal }) => apiRequest<EnrollmentTokenItem[]>('/api/v1/enrollment-tokens', { signal }),
    enabled,
    // The stream may be down or the first event missed: ask again now and then while the wizard waits.
    refetchInterval: enabled ? 5_000 : false,
  })
}

/** GET /api/v1/admin/server: how the server is configured to be reached (administrators). */
export function useServerInfo() {
  return useQuery({
    queryKey: ['server-info'],
    queryFn: ({ signal }) => apiRequest<{ publicUrl: string | null }>('/api/v1/admin/server', { signal }),
    staleTime: 5 * 60_000,
  })
}
