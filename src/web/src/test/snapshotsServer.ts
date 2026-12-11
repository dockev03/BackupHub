import type { FsEntry } from '@/files/filesApi'
import type { FileRestore, Snapshot, SnapshotDiff } from '@/snapshots/snapshotsApi'
import { snapshotKindOf } from '@/snapshots/snapshotsApi'
import { respond } from './renderApp'

interface Problem {
  status: number
  code: string
  detail?: string
}

/** The snapshot and file restore endpoints of the fake server (07a-3); its state lives in the FakeAgentsServer. */
export interface FakeSnapshotsState {
  /** Snapshots by job id (any order: the screen sorts them). */
  snapshots: Record<string, Snapshot[]>
  /** Problem answered by GET /jobs/{id}/snapshots instead of the list. */
  snapshotsFailure: Problem | null
  /** Folders of the snapshots, by `<snapshotId>:<path>`; a key that is not here answers 404 `snapshot_not_found`. */
  snapshotTree: Record<string, FsEntry[]>
  /** Answer of GET /jobs/{id}/snapshots/diff (null: 404 `snapshot_not_found`). */
  snapshotDiff: SnapshotDiff | null
  fileRestores: FileRestore[]
  /** Problem answered by POST /jobs/{id}/snapshots/{snapshotId}/restore instead of 202. */
  restoreFilesFailure: Problem | null
  /** Problem answered by POST /file-restores/{id}/cancel instead of 202. */
  cancelFileRestoreFailure: Problem | null
}

export const emptySnapshotsState = (): FakeSnapshotsState => ({
  snapshots: {},
  snapshotsFailure: null,
  snapshotTree: {},
  snapshotDiff: null,
  fileRestores: [],
  restoreFilesFailure: null,
  cancelFileRestoreFailure: null,
})

const problem = (p: Problem) =>
  respond({ title: p.code, code: p.code, ...(p.detail === undefined ? {} : { message: p.detail }) }, p.status)

/** A snapshot for the fake server; `id` is padded to 64 hexadecimal digits. */
export function snapshot(id: string, time: string, overrides: Partial<Snapshot> = {}): Snapshot {
  const full = id.padEnd(64, '0')
  return {
    id: full,
    shortId: full.slice(0, 8),
    time,
    hostname: 'web-01',
    paths: ['/srv/data'],
    tags: ['bh-job:j1'],
    parent: null,
    totalFilesProcessed: 12,
    totalBytesProcessed: 4096,
    dataAddedBytes: 1024,
    ...overrides,
  }
}

/** A file restore for the fake server. */
export function fileRestore(id: string, overrides: Partial<FileRestore> = {}): FileRestore {
  return {
    id,
    jobId: 'j1',
    sourceAgentId: 'a1',
    targetAgentId: 'a1',
    crossAgent: false,
    snapshotId: 'a'.repeat(64),
    paths: [],
    status: 'pending',
    requestedAt: '2026-12-11T10:00:00Z',
    startedAt: null,
    finishedAt: null,
    restoreDirectory: null,
    entriesRestored: null,
    bytesRestored: null,
    durationMs: null,
    message: null,
    ...overrides,
  }
}

export function handleSnapshots(
  state: FakeSnapshotsState,
  method: string,
  path: string,
  params: URLSearchParams,
  body: unknown,
): Response | undefined {
  const list = /^\/api\/v1\/jobs\/([^/]+)\/snapshots$/.exec(path)
  if (list !== null && method === 'GET') {
    if (state.snapshotsFailure !== null) return problem(state.snapshotsFailure)
    const kind = params.get('kind') ?? 'all'
    const database = params.get('database')
    const found = (state.snapshots[list[1] ?? ''] ?? []).filter(
      (s) =>
        (kind === 'all' || snapshotKindOf(s) === kind) &&
        (database === null || s.tags.some((tag) => tag.endsWith(`/${database}`))),
    )
    return respond({ snapshots: found, truncated: false })
  }

  if (/^\/api\/v1\/jobs\/[^/]+\/snapshots\/diff$/.test(path) && method === 'GET') {
    return state.snapshotDiff === null
      ? problem({ status: 404, code: 'snapshot_not_found' })
      : respond(state.snapshotDiff)
  }

  const tree = /^\/api\/v1\/jobs\/[^/]+\/snapshots\/([^/]+)\/tree$/.exec(path)
  if (tree !== null && method === 'GET') {
    const folder = params.get('path') ?? '/'
    const entries = state.snapshotTree[`${tree[1] ?? ''}:${folder}`]
    if (entries === undefined) return problem({ status: 404, code: 'snapshot_not_found' })
    return respond({ path: folder, entries, nextPageToken: null })
  }

  const restore = /^\/api\/v1\/jobs\/([^/]+)\/snapshots\/([^/]+)\/restore$/.exec(path)
  if (restore !== null && method === 'POST') {
    if (state.restoreFilesFailure !== null) return problem(state.restoreFilesFailure)
    const request = body as { paths?: string[]; targetAgentId?: string }
    const created = fileRestore(`fr-${String(state.fileRestores.length + 1)}`, {
      jobId: restore[1] ?? '',
      snapshotId: restore[2] ?? '',
      paths: request.paths ?? [],
      ...(request.targetAgentId === undefined
        ? {}
        : { targetAgentId: request.targetAgentId, crossAgent: true }),
    })
    state.fileRestores.unshift(created)
    return respond(created, 202)
  }

  if (path === '/api/v1/file-restores' && method === 'GET') {
    const jobId = params.get('jobId')
    return respond(state.fileRestores.filter((r) => jobId === null || r.jobId === jobId))
  }
  const one = /^\/api\/v1\/file-restores\/([^/]+)(\/cancel)?$/.exec(path)
  if (one !== null) {
    const found = state.fileRestores.find((r) => r.id === one[1])
    if (found === undefined) return respond({ title: 'Not Found' }, 404)
    if (one[2] === undefined) return method === 'GET' ? respond(found) : undefined
    if (method !== 'POST') return undefined
    if (state.cancelFileRestoreFailure !== null) return problem(state.cancelFileRestoreFailure)
    found.status = 'cancelled'
    return respond(undefined, 202)
  }
  return undefined
}
