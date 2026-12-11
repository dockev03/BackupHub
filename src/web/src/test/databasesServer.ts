import type { DatabaseInstance, DatabaseRestore } from '@/databases/databasesApi'
import type { DockerContainer, DockerDiscovery } from '@/docker/dockerApi'
import { respond } from './renderApp'

/** The docker and databases endpoints of the fake server (06e); its state lives in the FakeAgentsServer. */
export interface FakeDatabasesState {
  /** Last Docker discovery by agent id; absent = 404 `not_discovered`. */
  docker: Record<string, DockerDiscovery>
  /** Answer of POST /agents/{id}/docker/discover: a problem, or absent to answer the agent's `docker` entry. */
  discoverFailure: { status: number; code: string; detail?: string } | null
  databases: DatabaseInstance[]
  restores: DatabaseRestore[]
  /** Problem answered by POST /databases/{id}/restore instead of 202. */
  restoreFailure: { status: number; code: string } | null
  /** Status of a restore created by POST /databases/{id}/restore (default pending). */
  restoreStatus: DatabaseRestore['status']
  /** Problem answered by POST /databases/restores/{id}/cancel instead of 202. */
  cancelRestoreFailure: { status: number; code: string } | null
  /** Problem answered by DELETE /databases/{id}. */
  deleteFailure: { status: number; code: string } | null
}

export const emptyDatabasesState = (): FakeDatabasesState => ({
  docker: {},
  discoverFailure: null,
  databases: [],
  restores: [],
  restoreFailure: null,
  restoreStatus: 'pending',
  cancelRestoreFailure: null,
  deleteFailure: null,
})

export function databaseInstance(
  id: string,
  name: string,
  overrides: Partial<DatabaseInstance> = {},
): DatabaseInstance {
  return {
    id,
    agentId: 'a1',
    name,
    engine: 'mariadb',
    mode: 'local',
    containerId: null,
    composeProject: null,
    host: null,
    port: null,
    username: 'backup',
    credentialsFromContainer: false,
    hasStoredPassword: true,
    filePath: null,
    createdAt: '2026-12-10T08:00:00Z',
    updatedAt: '2026-12-10T08:00:00Z',
    ...overrides,
  }
}

export const containerId = (n: number) => String(n).repeat(64).slice(0, 64)

export function container(
  n: number,
  name: string,
  overrides: Partial<DockerContainer> = {},
): DockerContainer {
  return {
    containerId: containerId(n),
    name,
    image: 'mariadb:11.4',
    engine: 'mariadb',
    engineVersion: '11.4',
    composeProject: null,
    port: 3306,
    hasCredentials: true,
    ...overrides,
  }
}

export function discovery(agentId: string, overrides: Partial<DockerDiscovery> = {}): DockerDiscovery {
  return {
    agentId,
    collectedAt: '2026-12-11T10:00:00Z',
    dockerVersion: '29.0.1',
    truncated: false,
    containers: [],
    projects: [],
    ...overrides,
  }
}

export function restore(id: string, overrides: Partial<DatabaseRestore> = {}): DatabaseRestore {
  return {
    id,
    agentId: 'a1',
    jobId: 'j1',
    sourceInstanceId: 'db1',
    database: 'shop',
    snapshot: 'latest',
    targetInstanceId: 'db1',
    targetDatabase: 'shop_restore_20261211',
    overwrite: false,
    status: 'succeeded',
    requestedAt: '2026-12-11T09:00:00Z',
    startedAt: '2026-12-11T09:00:02Z',
    finishedAt: '2026-12-11T09:00:12Z',
    bytesRestored: 4096,
    durationMs: 10_000,
    message: null,
    ...overrides,
  }
}

const problem = (failure: { status: number; code: string; detail?: string }) =>
  respond({ title: failure.code, code: failure.code, message: failure.detail }, failure.status)

/** Answers the endpoints of Docker, database instances and restores; undefined for any other path. */
export function handleDatabases(
  state: FakeDatabasesState,
  method: string,
  path: string,
  params: URLSearchParams,
  body: unknown,
): Response | undefined {
  const docker = /^\/api\/v1\/agents\/([^/]+)\/docker(\/discover)?$/.exec(path)
  if (docker !== null) {
    const agentId = docker[1] ?? ''
    const found = state.docker[agentId]
    if (docker[2] === undefined) {
      return found === undefined
        ? respond({ title: 'not discovered', code: 'not_discovered' }, 404)
        : respond(found)
    }
    if (method !== 'POST') return undefined
    if (state.discoverFailure !== null) return problem(state.discoverFailure)
    return found === undefined
      ? respond({ title: 'not discovered', code: 'not_discovered' }, 404)
      : respond(found)
  }

  if (path === '/api/v1/databases' && method === 'GET') {
    const agentId = params.get('agentId')
    return respond(state.databases.filter((i) => agentId === null || i.agentId === agentId))
  }
  if (path === '/api/v1/databases' && method === 'POST') {
    const request = body as Partial<DatabaseInstance> & { agentId: string; password?: string | null }
    if (state.databases.some((i) => i.agentId === request.agentId && i.name === request.name)) {
      return respond({ title: 'name taken', code: 'name_taken' }, 409)
    }
    const created = databaseInstance(`db-${String(state.databases.length + 1)}`, request.name ?? '', {
      agentId: request.agentId,
      engine: request.engine ?? 'mariadb',
      mode: request.mode ?? 'local',
      containerId: request.containerId ?? null,
      composeProject: request.composeProject ?? null,
      host: request.host ?? null,
      port: request.port ?? null,
      username: request.username ?? null,
      credentialsFromContainer: request.credentialsFromContainer ?? false,
      hasStoredPassword: typeof request.password === 'string' && request.password !== '',
      filePath: request.filePath ?? null,
    })
    state.databases.push(created)
    return respond(created, 201)
  }
  if (path === '/api/v1/databases/from-discovery' && method === 'POST') {
    const request = body as { agentId: string; containerId: string; name?: string }
    const found = state.docker[request.agentId]?.containers.find((c) => c.containerId === request.containerId)
    if (found === undefined)
      return respond({ title: 'not discovered', code: 'container_not_discovered' }, 409)
    if (
      state.databases.some((i) => i.agentId === request.agentId && i.name === (request.name ?? found.name))
    ) {
      return respond({ title: 'name taken', code: 'name_taken' }, 409)
    }
    const created = databaseInstance(`db-${String(state.databases.length + 1)}`, request.name ?? found.name, {
      agentId: request.agentId,
      engine: found.engine,
      mode: 'dockerContainer',
      containerId: found.containerId,
      composeProject: found.composeProject,
      credentialsFromContainer: found.hasCredentials,
      hasStoredPassword: false,
      username: null,
    })
    state.databases.push(created)
    return respond(created, 201)
  }

  if (path === '/api/v1/databases/restores' && method === 'GET') {
    const instanceId = params.get('instanceId')
    return respond(
      state.restores.filter(
        (r) => instanceId === null || r.sourceInstanceId === instanceId || r.targetInstanceId === instanceId,
      ),
    )
  }
  const one = /^\/api\/v1\/databases\/restores\/([^/]+)(\/cancel)?$/.exec(path)
  if (one !== null) {
    const found = state.restores.find((r) => r.id === one[1])
    if (found === undefined) return respond({ title: 'Not Found' }, 404)
    if (one[2] === undefined) return method === 'GET' ? respond(found) : undefined
    if (method !== 'POST') return undefined
    if (state.cancelRestoreFailure !== null) return problem(state.cancelRestoreFailure)
    found.status = 'cancelled'
    return respond(undefined, 202)
  }
  const start = /^\/api\/v1\/databases\/([^/]+)\/restore$/.exec(path)
  if (start !== null && method === 'POST') {
    if (state.restoreFailure !== null) return problem(state.restoreFailure)
    const request = body as {
      jobId: string
      database: string
      snapshot?: string
      targetInstanceId?: string
      targetDatabase?: string
      overwrite?: boolean
    }
    const created = restore(`restore-${String(state.restores.length + 1)}`, {
      sourceInstanceId: start[1] ?? '',
      targetInstanceId: request.targetInstanceId ?? start[1] ?? '',
      jobId: request.jobId,
      database: request.database,
      snapshot: request.snapshot ?? 'latest',
      targetDatabase: request.targetDatabase ?? `${request.database}_restore_20261211`,
      overwrite: request.overwrite ?? false,
      status: state.restoreStatus,
      finishedAt: null,
      bytesRestored: null,
      durationMs: null,
    })
    state.restores.unshift(created)
    return respond(created, 202)
  }

  const instance = /^\/api\/v1\/databases\/([^/]+)$/.exec(path)
  if (instance !== null) {
    const found = state.databases.find((i) => i.id === instance[1])
    if (found === undefined) return respond({ title: 'Not Found' }, 404)
    if (method === 'GET') return respond(found)
    if (method === 'PUT') {
      const request = body as Partial<DatabaseInstance> & {
        password?: string | null
        removePassword?: boolean
      }
      Object.assign(found, {
        name: request.name ?? found.name,
        username: request.username ?? null,
        host: request.host ?? null,
        port: request.port ?? null,
        filePath: request.filePath ?? null,
        credentialsFromContainer: request.credentialsFromContainer ?? false,
        hasStoredPassword:
          typeof request.password === 'string' && request.password !== ''
            ? true
            : request.removePassword === true
              ? false
              : found.hasStoredPassword,
      })
      return respond(found)
    }
    if (method === 'DELETE') {
      if (state.deleteFailure !== null) return problem(state.deleteFailure)
      state.databases.splice(state.databases.indexOf(found), 1)
      return respond(undefined, 204)
    }
  }
  return undefined
}
