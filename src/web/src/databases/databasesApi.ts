import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'
import type { AccessMode, DatabaseEngine } from './engines'

/** One instance of GET /api/v1/databases: how an agent reaches a database engine. The password is never returned. */
export interface DatabaseInstance {
  id: string
  agentId: string
  name: string
  engine: DatabaseEngine
  mode: AccessMode
  containerId: string | null
  composeProject: string | null
  host: string | null
  port: number | null
  username: string | null
  credentialsFromContainer: boolean
  hasStoredPassword: boolean
  /** SQLite only: the file on the agent's host. */
  filePath: string | null
  createdAt: string
  updatedAt: string
}

/** What a create or update sends. A password is write-only; on update, absent keeps it. */
export interface DatabaseInstanceFields {
  name: string
  engine: DatabaseEngine
  mode: AccessMode
  containerId?: string | null
  composeProject?: string | null
  host?: string | null
  port?: number | null
  username?: string | null
  credentialsFromContainer?: boolean
  password?: string | null
  removePassword?: boolean
  filePath?: string | null
}

export const databasesKey = ['databases'] as const
const base = '/api/v1/databases'

export function useDatabaseInstances(agentId?: string) {
  return useQuery({
    queryKey: [...databasesKey, 'list', agentId ?? null],
    queryFn: ({ signal }) =>
      apiRequest<DatabaseInstance[]>(agentId === undefined ? base : `${base}?agentId=${agentId}`, { signal }),
  })
}

function useRefresh() {
  const client = useQueryClient()
  // The dashboard counts the instances too.
  return async () => {
    await client.invalidateQueries({ queryKey: databasesKey })
    await client.invalidateQueries({ queryKey: ['dashboard'] })
  }
}

export function useCreateDatabaseInstance() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: (fields: DatabaseInstanceFields & { agentId: string }) =>
      apiRequest<DatabaseInstance>(base, { method: 'POST', json: fields }),
    onSuccess: refresh,
  })
}

/** The one-click creation of the Docker tab: an instance of a discovered container, with its own credentials. */
export function useCreateFromDiscovery() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: (input: { agentId: string; containerId: string; name?: string }) =>
      apiRequest<DatabaseInstance>(`${base}/from-discovery`, { method: 'POST', json: input }),
    onSuccess: refresh,
  })
}

export function useUpdateDatabaseInstance() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: ({ id, ...fields }: DatabaseInstanceFields & { id: string }) =>
      apiRequest<DatabaseInstance>(`${base}/${id}`, { method: 'PUT', json: fields }),
    onSuccess: refresh,
  })
}

export function useDeleteDatabaseInstance() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: (id: string) => apiRequest<undefined>(`${base}/${id}`, { method: 'DELETE' }),
    onSuccess: refresh,
  })
}

export type RestoreStatus = 'pending' | 'running' | 'succeeded' | 'failed' | 'cancelled' | 'lost'

/** A database restore (F22). `message` is the agent's text (a failure or a warning), never a secret. */
export interface DatabaseRestore {
  id: string
  agentId: string
  jobId: string
  sourceInstanceId: string
  database: string
  snapshot: string
  targetInstanceId: string
  targetDatabase: string
  overwrite: boolean
  status: RestoreStatus
  requestedAt: string
  startedAt: string | null
  finishedAt: string | null
  bytesRestored: number | null
  durationMs: number | null
  message: string | null
}

export const isActive = (status: RestoreStatus) => status === 'pending' || status === 'running'

export const restoresKey = ['database-restores'] as const

/** Latest first. Refreshed every 3 s while one is pending or running (the agent reports by events the server stores). */
export function useDatabaseRestores(instanceId?: string, limit = 20) {
  return useQuery({
    queryKey: [...restoresKey, 'list', instanceId ?? null, limit],
    queryFn: ({ signal }) =>
      apiRequest<DatabaseRestore[]>(
        `${base}/restores?limit=${String(limit)}${instanceId === undefined ? '' : `&instanceId=${instanceId}`}`,
        { signal },
      ),
    refetchInterval: (query) => (query.state.data?.some((r) => isActive(r.status)) === true ? 3000 : false),
  })
}

export function useDatabaseRestore(id: string | null) {
  return useQuery({
    queryKey: [...restoresKey, id],
    queryFn: ({ signal }) => apiRequest<DatabaseRestore>(`${base}/restores/${id ?? ''}`, { signal }),
    enabled: id !== null,
    refetchInterval: (query) => {
      const status = query.state.data?.status
      return status === undefined || isActive(status) ? 2000 : false
    },
  })
}

/** The body of POST /databases/{id}/restore; `{id}` is the source instance. */
export interface RestoreRequest {
  jobId: string
  database: string
  /** Absent: `latest`. */
  snapshot?: string
  /** Absent: the source instance. */
  targetInstanceId?: string
  /** Absent: `<base>_restore_<AAAAMMJJ>`. */
  targetDatabase?: string
  overwrite?: boolean
  /** With `overwrite`: the target name typed again. */
  confirmDatabase?: string
  /** With `overwrite`: the current code of the authenticator app. */
  code?: string
}

export function useRestoreDatabase(sourceInstanceId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (request: RestoreRequest) =>
      apiRequest<DatabaseRestore>(`${base}/${sourceInstanceId}/restore`, { method: 'POST', json: request }),
    onSuccess: () => client.invalidateQueries({ queryKey: restoresKey }),
  })
}

/** POST /databases/restores/{id}/cancel: 202 once the agent acknowledged; the restore then ends `cancelled`. */
export function useCancelRestore() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (id: string) => apiRequest<undefined>(`${base}/restores/${id}/cancel`, { method: 'POST' }),
    onSuccess: () => client.invalidateQueries({ queryKey: restoresKey }),
  })
}
