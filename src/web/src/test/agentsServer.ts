import type { FsEntry } from '@/files/filesApi'
import type {
  AgentDetail,
  AgentLabel,
  AgentSummary,
  CreatedEnrollmentToken,
  EnrollmentTokenItem,
  LabelKind,
} from '@/agents/agentsApi'
import type { Destination, OAuthAvailability, StorageOverview } from '@/destinations/destinationsApi'
import type { BackupJob } from '@/jobs/jobsApi'
import type { JobRun } from '@/runs/runsApi'
import { defaultBrand } from '@/brand/defaultBrand'
import { emptyDatabasesState, handleDatabases, type FakeDatabasesState } from './databasesServer'
import { emptyMaintenanceState, handleMaintenance, type FakeMaintenanceState } from './maintenanceServer'
import {
  emptyNotificationsState,
  handleNotifications,
  type FakeNotificationsState,
} from './notificationsServer'
import { emptySnapshotsState, handleSnapshots, type FakeSnapshotsState } from './snapshotsServer'
import { respond, stubApi, type RecordedCall } from './renderApp'

/** A tiny in-memory server for the agents endpoints (list, detail, rename, revoke, labels, enrollment tokens). */
export interface FakeAgentsServer
  extends FakeDatabasesState, FakeSnapshotsState, FakeMaintenanceState, FakeNotificationsState {
  role: 'Admin' | 'Viewer'
  agents: AgentDetail[]
  groups: AgentLabel[]
  tags: AgentLabel[]
  tokens: EnrollmentTokenItem[]
  publicUrl: string | null
  /** The list answers 500. */
  failList?: boolean
  /** Token answered by the next POST /enrollment-tokens. */
  nextToken: CreatedEnrollmentToken
  /** Folders of the agents' file trees, by path (`''` lists the roots). A path that is not here answers 404. */
  fsTree: Record<string, FsEntry[]>
  /** Problem answered for a path instead of its listing: HTTP status and stable `code`. */
  fsErrors: Record<string, { status: number; code: string }>
  /** Entries per page, 200 like the agent. */
  fsPageSize: number
  /** The jobs list answers 500. */
  failJobs?: boolean
  /** The destinations list answers 500. */
  failDestinations?: boolean
  /** Google Drive destinations of the tenant. */
  destinations: Destination[]
  /** Answer of GET /destinations/oauth/availability. */
  oauth: OAuthAvailability
  /** Answer of POST /destinations/{id}/test: HTTP status and JSON body (a problem carries its stable `code`). */
  testAnswer: { status: number; body: unknown }
  /** Jobs of the tenant. */
  jobs: BackupJob[]
  /** Runs of the tenant, latest first. */
  runs: JobRun[]
  /** Runs per page of GET /runs (the page size asked for is ignored when smaller). */
  runPageSize: number
  /** Expressions asked to POST /schedules/preview, in order. */
  previews: { cron: string; timeZone: string }[]
  /** Answer of POST /jobs/{id}/run. */
  runAnswer: { status: number; body: unknown }
  /** Answer of POST /runs/{id}/cancel. */
  cancelAnswer: { status: number; body: unknown }
  /** Repository returned with the next created job (null = the agent already had one). */
  newRepository: { id: string; path: string; password: string } | null
  /** URL answered by POST /destinations/{id}/oauth/start. */
  authorizationUrl: string
  /** Answer of GET /destinations/storage. */
  storage: StorageOverview
  /** Problem codes answered by POST /repositories/{id}/stats/refresh, per repository (absent = 202). */
  refreshErrors: Record<string, string>
  /** Passwords answered by POST /repositories/{id}/reveal, per repository. */
  repositoryPasswords: Record<string, string>
  /** A refusal of POST /repositories/{id}/reveal whatever the code (locked account, lost keys). */
  revealError?: { status: number; code: string }
}

/** A destination for the fake server. */
export function destination(id: string, name: string, overrides: Partial<Destination> = {}): Destination {
  return {
    id,
    name,
    type: 'GoogleDrive',
    rootFolder: 'BackupHub',
    status: 'Connected',
    clientId: `${name}-client.apps.googleusercontent.com`,
    scope: 'drive.file',
    hasToken: true,
    tokenExpiresAt: '2026-12-10T12:00:00Z',
    createdAt: '2026-12-09T10:00:00Z',
    updatedAt: '2026-12-09T10:00:00Z',
    ...overrides,
  }
}

/** A folder entry for the fake file trees. */
export function fsEntry(
  name: string,
  type: FsEntry['type'] = 'file',
  overrides: Partial<FsEntry> = {},
): FsEntry {
  return {
    name,
    type,
    sizeBytes: type === 'file' ? 1024 : 0,
    modifiedAt: '2026-12-09T10:00:00+00:00',
    readable: true,
    ...overrides,
  }
}

export function summary(id: string, name: string, overrides: Partial<AgentSummary> = {}): AgentSummary {
  return {
    id,
    name,
    hostname: name,
    os: 'linux',
    arch: 'x64',
    agentVersion: '0.2.0',
    presence: 'Online',
    lastSeenAt: new Date(Date.now() - 30_000).toISOString(),
    enrolledAt: '2026-12-01T10:00:00Z',
    groups: [],
    tags: [],
    ...overrides,
  }
}

/** The hooks every fake agent declares in its agent.json. */
export const declaredHooks = ['stop-stack']

export function detail(agent: AgentSummary, overrides: Partial<AgentDetail> = {}): AgentDetail {
  return {
    summary: agent,
    osVersion: 'Debian 13',
    resticVersion: 'restic 0.20.0',
    rcloneVersion: 'rclone 1.76.0',
    allowedRoots: ['/srv'],
    availableHooks: declaredHooks,
    certificate: {
      thumbprint: 'AB'.repeat(32),
      serialNumber: '0123456789ABCDEF',
      notBefore: '2026-12-01T10:00:00Z',
      notAfter: '2027-03-01T10:00:00Z',
    },
    ...overrides,
  }
}

export function newServer(overrides: Partial<FakeAgentsServer> = {}): FakeAgentsServer {
  return {
    role: 'Admin',
    agents: [],
    groups: [],
    tags: [],
    tokens: [],
    publicUrl: 'https://backup.example.org/',
    nextToken: {
      id: 'token-1',
      token: 'tok_0123456789abcdefghijklmnopqrstuvwxyz-ABCD',
      label: '',
      expiresAt: '2026-12-09T10:00:00Z',
      caFingerprint: Array.from({ length: 32 }, (_, i) => i.toString(16).padStart(2, '0').toUpperCase()).join(
        ':',
      ),
      agentsPort: 9443,
    },
    fsTree: {},
    fsErrors: {},
    fsPageSize: 200,
    destinations: [],
    oauth: {
      available: true,
      reason: null,
      redirectUri: 'https://backup.example.org/api/v1/destinations/oauth/callback',
      scope: 'drive.file',
    },
    testAnswer: { status: 200, body: { succeeded: true, code: 'ok', message: null, durationMs: 1234 } },
    jobs: [],
    previews: [],
    runs: [],
    runPageSize: 200,
    runAnswer: { status: 202, body: { runId: 'run-new' } },
    cancelAnswer: { status: 202, body: undefined },
    newRepository: { id: 'repo-1', path: 'BackupHub/a1', password: 'p'.repeat(43) },
    authorizationUrl: 'https://accounts.google.test/o/oauth2/v2/auth?state=abc',
    storage: { warningPercent: 85, trendDays: 30, destinations: [] },
    refreshErrors: {},
    repositoryPasswords: {},
    ...emptyDatabasesState(),
    ...emptySnapshotsState(),
    ...emptyMaintenanceState(),
    ...emptyNotificationsState(),
    ...overrides,
  }
}

const toLabelRef = (label: AgentLabel) => ({ id: label.id, name: label.name, color: label.color })

/** Installs the fake as `fetch`; the returned list records every call the screens make. */
export function installAgentsApi(server: FakeAgentsServer): RecordedCall[] {
  const labelsOf = (kind: LabelKind) => (kind === 'group' ? server.groups : server.tags)
  const counted = (kind: LabelKind) =>
    labelsOf(kind).map((label) => ({
      ...label,
      agentCount: server.agents.filter((a) =>
        (kind === 'group' ? a.summary.groups : a.summary.tags).some((l) => l.id === label.id),
      ).length,
    }))

  return stubApi(({ method, url, body }) => {
    const path = url.split('?')[0] ?? url
    const params = new URL(url, 'https://x.test').searchParams
    if (path === '/api/v1/branding') return respond(defaultBrand)
    if (path === '/api/v1/auth/antiforgery') return respond(undefined, 204)
    if (path === '/api/v1/auth/me') {
      return respond({
        id: 'u1',
        userName: 'alice',
        displayName: null,
        roles: [server.role],
        twoFactorEnabled: true,
        secondFactorVerified: true,
        insecureHttp: false,
      })
    }
    if (path === '/api/v1/admin/server') return respond({ publicUrl: server.publicUrl })

    if (path === '/api/v1/enrollment-tokens') {
      if (method === 'POST') {
        const created = { ...server.nextToken, label: (body as { label: string }).label }
        server.tokens.unshift({
          id: created.id,
          label: created.label,
          expiresAt: created.expiresAt,
          consumedAt: null,
          consumedByAgentId: null,
          state: 'Usable',
        })
        return respond(created, 201)
      }
      return respond(server.tokens)
    }

    if (path === '/api/v1/agents' && method === 'GET') {
      if (server.failList === true) return respond({ title: 'boom' }, 500)
      const status = params.get('status')
      const q = params.get('q')?.toLowerCase()
      const found = server.agents
        .map((a) => a.summary)
        .filter((a) => params.get('group') === null || a.groups.some((l) => l.id === params.get('group')))
        .filter((a) => params.get('tag') === null || a.tags.some((l) => l.id === params.get('tag')))
        .filter((a) => status === null || a.presence.toLowerCase() === status)
        .filter(
          (a) => q === undefined || a.name.toLowerCase().includes(q) || a.hostname.toLowerCase().includes(q),
        )
      return respond(found)
    }

    if (/^\/api\/v1\/agents\/[^/]+\/fs$/.test(path)) {
      const folder = params.get('path') ?? ''
      const failure = server.fsErrors[folder]
      if (failure !== undefined) return respond({ title: failure.code, code: failure.code }, failure.status)
      const all = server.fsTree[folder]
      if (all === undefined) return respond({ title: 'Not found', code: 'path_not_found' }, 404)
      const start = Number(params.get('pageToken') ?? '0')
      const next = start + server.fsPageSize
      return respond({
        path: folder,
        entries: all.slice(start, next),
        nextPageToken: next < all.length ? String(next) : null,
      })
    }

    const notificationsHandled = handleNotifications(server, method, path, params, body)
    if (notificationsHandled !== undefined) return notificationsHandled
    const maintenanceHandled = handleMaintenance(server, method, path, body)
    if (maintenanceHandled !== undefined) return maintenanceHandled
    const snapshotsHandled = handleSnapshots(server, method, path, params, body)
    if (snapshotsHandled !== undefined) return snapshotsHandled

    const databasesHandled = handleDatabases(server, method, path, params, body)
    if (databasesHandled !== undefined) return databasesHandled

    const jobsHandled = handleJobs(server, method, path, params, body)
    if (jobsHandled !== undefined) return jobsHandled

    const destinationHandled = handleDestinations(server, method, path, params, body)
    if (destinationHandled !== undefined) return destinationHandled

    const agentMatch = /^\/api\/v1\/agents\/([^/]+)(?:\/(revoke|groups|tags))?$/.exec(path)
    if (agentMatch !== null) {
      const agent = server.agents.find((a) => a.summary.id === agentMatch[1])
      if (agent === undefined) return respond({ title: 'Not Found' }, 404)
      const action = agentMatch[2]
      if (method === 'GET' && action === undefined) return respond(agent)
      if (method === 'PATCH' && action === undefined) {
        agent.summary.name = (body as { name: string }).name
        return respond(undefined, 204)
      }
      if (method === 'POST' && action === 'revoke') {
        // 10c-2: the current TOTP code is asked again; 000000 stands for a wrong one.
        if ((body as { code?: string } | undefined)?.code === '000000') {
          return respond({ title: 'Invalid code.', code: 'invalid_code' }, 400)
        }
        agent.summary.presence = 'Revoked'
        agent.certificate = null
        return respond(undefined, 204)
      }
      if (method === 'PUT' && (action === 'groups' || action === 'tags')) {
        const kind: LabelKind = action === 'groups' ? 'group' : 'tag'
        const ids = (body as { ids: string[] }).ids
        const refs = labelsOf(kind)
          .filter((l) => ids.includes(l.id))
          .map(toLabelRef)
        if (kind === 'group') agent.summary.groups = refs
        else agent.summary.tags = refs
        return respond(undefined, 204)
      }
    }

    const labelMatch = /^\/api\/v1\/agent-(groups|tags)(?:\/([^/]+))?$/.exec(path)
    if (labelMatch !== null) {
      const kind: LabelKind = labelMatch[1] === 'groups' ? 'group' : 'tag'
      const list = labelsOf(kind)
      const id = labelMatch[2]
      if (method === 'GET') return respond(counted(kind))
      if (method === 'POST') {
        const { name, color } = body as { name: string; color: string }
        if (list.some((l) => l.name.toLowerCase() === name.toLowerCase()))
          return respond({ title: 'Conflict' }, 409)
        const created = { id: `${kind}-${String(list.length + 1)}`, name, color, agentCount: 0 }
        list.push(created)
        return respond(created, 201)
      }
      const label = list.find((l) => l.id === id)
      if (label === undefined) return respond({ title: 'Not Found' }, 404)
      if (method === 'PATCH') {
        const { name, color } = body as { name: string; color: string }
        label.name = name
        label.color = color
        return respond(label)
      }
      if (method === 'DELETE') {
        list.splice(list.indexOf(label), 1)
        for (const agent of server.agents) {
          agent.summary.groups = agent.summary.groups.filter((l) => l.id !== id)
          agent.summary.tags = agent.summary.tags.filter((l) => l.id !== id)
        }
        return respond(undefined, 204)
      }
    }
    return undefined
  })
}

function handleDestinations(
  server: FakeAgentsServer,
  method: string,
  path: string,
  params: URLSearchParams,
  body: unknown,
): Response | undefined {
  if (path === '/api/v1/destinations/oauth/availability') return respond(server.oauth)
  if (path === '/api/v1/destinations/storage' && method === 'GET') return respond(server.storage)
  const refresh = /^\/api\/v1\/repositories\/([^/]+)\/stats\/refresh$/.exec(path)
  if (refresh !== null && method === 'POST') {
    const code = server.refreshErrors[refresh[1] ?? '']
    if (code === 'not_found') return respond({ title: 'Not Found' }, 404)
    return code === undefined ? respond(undefined, 202) : respond({ title: code, code }, 409)
  }
  const reveal = /^\/api\/v1\/repositories\/([^/]+)\/reveal$/.exec(path)
  if (reveal !== null && method === 'POST') {
    if (server.revealError !== undefined) {
      const { status, code } = server.revealError
      return respond({ title: `English title of ${code}`, code }, status)
    }
    // 000000 stands for a wrong code, as everywhere in this fake.
    if ((body as { code?: string } | undefined)?.code === '000000') {
      return respond({ title: 'Invalid code.', code: 'invalid_code' }, 400)
    }
    const password = server.repositoryPasswords[reveal[1] ?? '']
    return password === undefined ? respond({ title: 'Not Found' }, 404) : respond({ password })
  }
  const match = /^\/api\/v1\/destinations(?:\/([^/]+)(?:\/(token|test|oauth\/start|delete))?)?$/.exec(path)
  if (match === null) return undefined
  const list = server.destinations
  const id = match[1]
  const action = match[2]
  if (id === undefined) {
    if (method === 'GET' && server.failDestinations === true) return respond({ title: 'boom' }, 500)
    if (method === 'GET') return respond([...list].sort((a, b) => a.name.localeCompare(b.name)))
    if (method === 'POST') {
      const request = body as { name: string; rootFolder: string; clientId: string }
      if (list.some((d) => d.name.toLowerCase() === request.name.toLowerCase())) {
        return respond({ title: 'A destination already has this name.', code: 'name_taken' }, 409)
      }
      const created = destination(`dest-${String(list.length + 1)}`, request.name, {
        rootFolder: request.rootFolder === '' ? 'BackupHub' : request.rootFolder,
        clientId: request.clientId,
        status: 'Pending',
        hasToken: false,
        tokenExpiresAt: null,
      })
      list.push(created)
      return respond(created, 201)
    }
    return undefined
  }
  const found = list.find((d) => d.id === id)
  if (found === undefined) return respond({ title: 'Not Found' }, 404)
  if (action === 'token' && method === 'PUT') {
    const { token } = body as { token: string }
    if (!token.includes('refresh_token')) {
      return respond(
        {
          title: 'One or more validation errors occurred.',
          errors: { token: ['The token has no refresh_token.'] },
        },
        400,
      )
    }
    found.status = 'Connected'
    found.hasToken = true
    return respond(found)
  }
  if (action === 'oauth/start' && method === 'POST')
    return respond({ authorizationUrl: server.authorizationUrl })
  if (action === 'test' && method === 'POST') {
    return params.get('agentId') === null
      ? respond({ title: 'agentId' }, 400)
      : respond(server.testAnswer.body, server.testAnswer.status)
  }
  if (action === undefined && method === 'GET') return respond(found)
  if (action === undefined && method === 'PATCH') {
    const { name, rootFolder } = body as { name: string; rootFolder: string }
    if (list.some((d) => d.id !== id && d.name.toLowerCase() === name.toLowerCase())) {
      return respond({ title: 'A destination already has this name.', code: 'name_taken' }, 409)
    }
    found.name = name
    found.rootFolder = rootFolder === '' ? 'BackupHub' : rootFolder
    return respond(found)
  }
  if (action === 'delete' && method === 'POST') {
    // 10c-2: the current TOTP code is asked again; 000000 stands for a wrong one.
    const { code } = body as { code?: string }
    if (code === '000000') return respond({ title: 'Invalid code.', code: 'invalid_code' }, 400)
    list.splice(list.indexOf(found), 1)
    return respond(undefined, 204)
  }
  return undefined
}

/** A job of the fake server. */
export function job(id: string, name: string, overrides: Partial<BackupJob> = {}): BackupJob {
  return {
    id,
    agentId: 'a1',
    destinationId: 'd1',
    name,
    enabled: true,
    sources: [{ type: 'path', path: '/srv/docs' }],
    excludes: [],
    bandwidth: null,
    schedule: null,
    retention: {
      keepLast: 0,
      keepDaily: 0,
      keepWeekly: 0,
      keepMonthly: 0,
      keepYearly: 0,
      pruneMode: 'weekly',
    },
    hooks: { preHook: null, postHook: null, continueOnPreHookFailure: false },
    alerts: { onFailure: true, onSuccess: false, onLate: true, recipients: [], lateAfterHours: null },
    nextRunAt: null,
    revision: 1,
    createdAt: '2026-12-09T10:00:00Z',
    updatedAt: '2026-12-09T10:00:00Z',
    ...overrides,
  }
}

/** A run of the fake server. */
export function run(id: string, jobId: string, overrides: Partial<JobRun> = {}): JobRun {
  return {
    id,
    jobId,
    agentId: 'a1',
    trigger: 'Manual',
    status: 'Succeeded',
    startedAt: '2026-12-10T10:00:00Z',
    finishedAt: '2026-12-10T10:01:00Z',
    snapshotId: 'c'.repeat(64),
    filesNew: 12,
    filesChanged: 3,
    filesUnmodified: 100,
    dataAddedBytes: 5 * 1024 * 1024,
    totalBytesProcessed: 50 * 1024 * 1024,
    durationMs: 60_000,
    errorMessage: null,
    ...overrides,
  }
}

function handleJobs(
  server: FakeAgentsServer,
  method: string,
  path: string,
  params: URLSearchParams,
  body: unknown,
): Response | undefined {
  if (path === '/api/v1/runs' && method === 'GET') {
    const wanted = server.runs
      .filter((r) => params.get('jobId') === null || r.jobId === params.get('jobId'))
      .filter((r) => params.get('agentId') === null || r.agentId === params.get('agentId'))
    const size = Math.min(Number(params.get('pageSize') ?? '50'), server.runPageSize)
    const start = Number(params.get('pageToken') ?? '0')
    const next = start + size
    return respond({
      items: wanted.slice(start, next),
      nextPageToken: next < wanted.length ? String(next) : null,
    })
  }
  if (path === '/api/v1/schedules/preview' && method === 'POST') {
    const request = body as { cron: string; timeZone: string }
    server.previews.push(request)
    if (request.timeZone === 'Mars/Olympus')
      return respond({ title: 'Invalid', errors: { 'schedule.timeZone': ['Unknown time zone.'] } }, 400)
    if (request.cron.startsWith('* ') || request.cron.startsWith('*/1 '))
      return respond({ title: 'Invalid', errors: { 'schedule.cron': ['Too often.'] } }, 400)
    const occurrences = [0, 1, 2, 3, 4].map((day) =>
      new Date(Date.UTC(2026, 11, 11 + day, 1, 30)).toISOString(),
    )
    return respond({ cron: request.cron, timeZone: request.timeZone, occurrences })
  }
  const cancel = /^\/api\/v1\/runs\/([^/]+)\/cancel$/.exec(path)
  if (cancel !== null && method === 'POST')
    return respond(server.cancelAnswer.body, server.cancelAnswer.status)

  const match = /^\/api\/v1\/jobs(?:\/([^/]+)(?:\/(run))?)?$/.exec(path)
  if (match === null) return undefined
  const id = match[1]
  if (id === undefined) {
    if (method === 'GET')
      return server.failJobs === true ? respond({ title: 'boom' }, 500) : respond(server.jobs)
    if (method === 'POST') {
      const request = body as Partial<BackupJob> & { name: string }
      if (server.jobs.some((j) => j.name.toLowerCase() === request.name.toLowerCase())) {
        return respond({ title: 'Another job of this agent has this name.', code: 'name_taken' }, 409)
      }
      const hooks = [request.hooks?.preHook, request.hooks?.postHook].filter((h) => typeof h === 'string')
      if (hooks.some((h) => !declaredHooks.includes(h))) {
        return respond({ title: 'A hook is not declared.', code: 'hook_unknown', hooks }, 400)
      }
      const created = job(`job-${String(server.jobs.length + 1)}`, request.name, { ...request })
      server.jobs.push(created)
      return respond({ job: created, repository: server.newRepository }, 201)
    }
    return undefined
  }
  const found = server.jobs.find((j) => j.id === id)
  if (found === undefined) return respond({ title: 'Not Found' }, 404)
  if (match[2] === 'run' && method === 'POST') return respond(server.runAnswer.body, server.runAnswer.status)
  if (method === 'GET') return respond(found)
  if (method === 'PUT') {
    Object.assign(found, body as Partial<BackupJob>, { revision: found.revision + 1 })
    return respond(found)
  }
  if (method === 'DELETE') {
    server.jobs.splice(server.jobs.indexOf(found), 1)
    return respond(undefined, 204)
  }
  return undefined
}
