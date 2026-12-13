import type {
  DeletionRequest,
  IntegrityCheck,
  IntegritySettings,
  JobRestoreTests,
  ProtectionSettings,
  RepositoryIntegrity,
  RestoreTest,
} from '@/maintenance/maintenanceApi'
import { respond } from './renderApp'

interface Problem {
  status: number
  code: string
  detail?: string
}

/** The maintenance endpoints of the fake server (07b-4); its state lives in the FakeAgentsServer. */
export interface FakeMaintenanceState {
  repositories: RepositoryIntegrity[]
  /** Restore tests of each job, by job id. */
  restoreTests: Record<string, JobRestoreTests>
  deletions: Record<string, DeletionRequest[]>
  protection: ProtectionSettings
  /** Problem answered by the next POST that changes something (check, test, deletion, protection). */
  maintenanceFailure: Problem | null
  /** The TOTP code the fake accepts. */
  totp: string
}

export const emptyMaintenanceState = (): FakeMaintenanceState => ({
  repositories: [],
  restoreTests: {},
  deletions: {},
  protection: protectionOf(null, null),
  maintenanceFailure: null,
  totp: '123456',
})

export function protectionOf(minimum: number | null, grace: number | null): ProtectionSettings {
  return {
    minimumRetentionDays: minimum,
    deletionGraceHours: grace,
    effectiveMinimumRetentionDays: minimum ?? 7,
    effectiveDeletionGraceHours: grace ?? 24,
    updatedAt: null,
  }
}

const problem = (p: Problem) =>
  respond({ title: p.code, code: p.code, ...(p.detail === undefined ? {} : { message: p.detail }) }, p.status)

export function integrityCheck(id: string, overrides: Partial<IntegrityCheck> = {}): IntegrityCheck {
  return {
    id,
    repositoryId: 'r1',
    jobId: 'j1',
    agentId: 'a1',
    readDataPercent: 5,
    trigger: 'Scheduled',
    status: 'Succeeded',
    requestedAt: '2026-12-12T01:00:00Z',
    startedAt: '2026-12-12T01:00:05Z',
    finishedAt: '2026-12-12T01:02:00Z',
    durationMs: 115_000,
    message: null,
    damaged: false,
    errorCount: 0,
    brokenPacks: [],
    errors: [],
    ...overrides,
  }
}

export function repositoryIntegrity(overrides: Partial<RepositoryIntegrity> = {}): RepositoryIntegrity {
  return {
    repositoryId: 'r1',
    agentId: 'a1',
    destinationId: 'd1',
    initialized: true,
    settings: { enabled: true, intervalDays: 7, subsetPercent: 5, fullMonthly: false },
    health: 'healthy',
    nextCheckAt: '2026-12-19T01:00:00Z',
    checks: [],
    ...overrides,
  }
}

export function restoreTest(id: string, overrides: Partial<RestoreTest> = {}): RestoreTest {
  return {
    id,
    jobId: 'j1',
    agentId: 'a1',
    sampleSize: 10,
    trigger: 'Scheduled',
    status: 'Succeeded',
    requestedAt: '2026-12-12T02:00:00Z',
    startedAt: '2026-12-12T02:00:05Z',
    finishedAt: '2026-12-12T02:01:00Z',
    durationMs: 55_000,
    message: null,
    passed: true,
    snapshotId: 'a'.repeat(64),
    candidateFiles: 120,
    temporaryFilesLeft: false,
    files: [],
    ...overrides,
  }
}

export function restoreTestsOf(jobId: string, tests: RestoreTest[] = []): JobRestoreTests {
  return {
    jobId,
    settings: { enabled: true, intervalDays: 7, sampleSize: 10 },
    nextTestAt: '2026-12-19T02:00:00Z',
    tests,
  }
}

export function deletion(id: string, overrides: Partial<DeletionRequest> = {}): DeletionRequest {
  return {
    id,
    jobId: 'j1',
    agentId: 'a1',
    snapshotIds: ['a'.repeat(64)],
    minimumAgeDays: 7,
    status: 'Scheduled',
    requestedAt: '2026-12-12T10:00:00Z',
    effectiveAt: '2026-12-13T10:00:00Z',
    startedAt: null,
    finishedAt: null,
    message: null,
    ...overrides,
  }
}

const isCode = (state: FakeMaintenanceState, body: unknown) =>
  (body as { code?: string } | undefined)?.code === state.totp

export function handleMaintenance(
  state: FakeMaintenanceState,
  method: string,
  path: string,
  body: unknown,
): Response | undefined {
  if (path === '/api/v1/repositories/integrity' && method === 'GET') return respond(state.repositories)

  const integrity = /^\/api\/v1\/repositories\/([^/]+)\/integrity(\/checks)?$/.exec(path)
  if (integrity !== null) {
    const repository = state.repositories.find((r) => r.repositoryId === integrity[1])
    if (repository === undefined) return respond({ title: 'Not Found' }, 404)
    if (integrity[2] !== undefined && method === 'POST') {
      if (state.maintenanceFailure !== null) return problem(state.maintenanceFailure)
      const check = integrityCheck(`c-${String(repository.checks.length + 1)}`, {
        repositoryId: repository.repositoryId,
        trigger: 'Manual',
        status: 'Pending',
        startedAt: null,
        finishedAt: null,
        durationMs: null,
        damaged: null,
        errorCount: null,
      })
      repository.checks.unshift(check)
      return respond(check, 202)
    }
    if (method === 'PUT') {
      repository.settings = body as IntegritySettings
      return respond(repository.settings)
    }
    return undefined
  }

  const tests = /^\/api\/v1\/jobs\/([^/]+)\/restore-tests(\/settings)?$/.exec(path)
  if (tests !== null) {
    const jobId = tests[1] ?? ''
    const found = (state.restoreTests[jobId] ??= restoreTestsOf(jobId))
    if (tests[2] === undefined && method === 'GET') return respond(found)
    if (tests[2] !== undefined && method === 'PUT') {
      found.settings = body as JobRestoreTests['settings']
      return respond(found.settings)
    }
    if (tests[2] === undefined && method === 'POST') {
      if (state.maintenanceFailure !== null) return problem(state.maintenanceFailure)
      const created = restoreTest(`t-${String(found.tests.length + 1)}`, {
        jobId,
        trigger: 'Manual',
        status: 'Pending',
        startedAt: null,
        finishedAt: null,
        durationMs: null,
        passed: null,
        snapshotId: null,
        candidateFiles: null,
      })
      found.tests.unshift(created)
      return respond(created, 202)
    }
    return undefined
  }

  const cancel = /^\/api\/v1\/maintenance\/([^/]+)\/cancel$/.exec(path)
  if (cancel !== null && method === 'POST') {
    for (const repository of state.repositories) {
      for (const check of repository.checks) if (check.id === cancel[1]) check.status = 'Cancelled'
    }
    for (const group of Object.values(state.restoreTests)) {
      for (const test of group.tests) if (test.id === cancel[1]) test.status = 'Cancelled'
    }
    return respond(undefined, 202)
  }

  const deletions = /^\/api\/v1\/jobs\/([^/]+)\/deletion-requests$/.exec(path)
  if (deletions !== null) {
    const jobId = deletions[1] ?? ''
    if (method === 'GET') return respond(state.deletions[jobId] ?? [])
    if (method === 'POST') {
      if (!isCode(state, body)) return problem({ status: 400, code: 'invalid_code' })
      if (state.maintenanceFailure !== null) return problem(state.maintenanceFailure)
      const created = deletion(`del-${String((state.deletions[jobId] ?? []).length + 1)}`, {
        jobId,
        snapshotIds: (body as { snapshotIds: string[] }).snapshotIds,
        minimumAgeDays: state.protection.effectiveMinimumRetentionDays,
      })
      state.deletions[jobId] = [created, ...(state.deletions[jobId] ?? [])]
      return respond(created, 202)
    }
    return undefined
  }
  const cancelDeletion = /^\/api\/v1\/deletion-requests\/([^/]+)\/cancel$/.exec(path)
  if (cancelDeletion !== null && method === 'POST') {
    for (const list of Object.values(state.deletions)) {
      const found = list.find((d) => d.id === cancelDeletion[1])
      if (found !== undefined) {
        found.status = 'Cancelled'
        return respond(found)
      }
    }
    return respond({ title: 'Not Found' }, 404)
  }

  if (path === '/api/v1/settings/protection') {
    if (method === 'GET') return respond(state.protection)
    if (method === 'PUT') {
      if (!isCode(state, body)) return problem({ status: 400, code: 'invalid_code' })
      const input = body as { minimumRetentionDays: number | null; deletionGraceHours: number | null }
      state.protection = protectionOf(input.minimumRetentionDays, input.deletionGraceHours)
      return respond(state.protection)
    }
  }
  return undefined
}
