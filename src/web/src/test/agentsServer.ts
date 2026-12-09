import type { FsEntry } from '@/files/filesApi'
import type {
  AgentDetail,
  AgentLabel,
  AgentSummary,
  CreatedEnrollmentToken,
  EnrollmentTokenItem,
  LabelKind,
} from '@/agents/agentsApi'
import { defaultBrand } from '@/brand/defaultBrand'
import { respond, stubApi, type RecordedCall } from './renderApp'

/** A tiny in-memory server for the agents endpoints (list, detail, rename, revoke, labels, enrollment tokens). */
export interface FakeAgentsServer {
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

export function detail(agent: AgentSummary, overrides: Partial<AgentDetail> = {}): AgentDetail {
  return {
    summary: agent,
    osVersion: 'Debian 13',
    resticVersion: 'restic 0.20.0',
    rcloneVersion: 'rclone 1.76.0',
    allowedRoots: ['/srv'],
    availableHooks: ['stop-stack'],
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
