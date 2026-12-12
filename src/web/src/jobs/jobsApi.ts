import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'
import type { BandwidthLimit } from './bandwidth'
import type { JobSchedule, Retention } from './schedule'

/** Names of hooks declared in the agent's agent.json; null = none. */
export interface JobHooks {
  preHook: string | null
  postHook: string | null
  /** A failed pre-hook only warns: the backup still runs. */
  continueOnPreHookFailure: boolean
}

export const noHooks: JobHooks = { preHook: null, postHook: null, continueOnPreHookFailure: false }

/** E-mail alerts of a job (F36). Nobody in `recipients` means nothing is sent. */
export interface JobAlerts {
  onFailure: boolean
  onSuccess: boolean
  onLate: boolean
  recipients: string[]
  /** Hours without success before the job is late; null = twice its period. */
  lateAfterHours: number | null
}

export const defaultAlerts: JobAlerts = {
  onFailure: true,
  onSuccess: false,
  onLate: true,
  recipients: [],
  lateAfterHours: null,
}

/** A typed source of a job (PHASE-06): a path on the agent. */
export interface PathSource {
  type: 'path'
  path: string
}

/** Databases of an instance of the agent (06a-3); an empty list means all of them. */
export interface DatabaseSource {
  type: 'database'
  instanceId: string
  databases: string[]
}

/** The folder of a discovered Compose project (06c, F05), `.env` files included unless told otherwise. */
export interface ComposeSource {
  type: 'compose'
  project: string
  includeEnvFiles: boolean
}

export type JobSource = PathSource | DatabaseSource | ComposeSource

/** The Compose project a job stops while it backs up (06c, F04), and the longest stop in seconds. */
export interface DockerConsistency {
  project: string
  maxStopSeconds: number
}

/** The paths of a job's path sources, in order. */
export function sourcePaths(sources: readonly JobSource[]): string[] {
  return sources.flatMap((s) => (s.type === 'path' ? [s.path] : []))
}

/** Path sources for a job request. */
export function pathSources(paths: readonly string[]): JobSource[] {
  return paths.map((path) => ({ type: 'path', path }))
}

/** One job of GET /api/v1/jobs. */
export interface BackupJob {
  id: string
  agentId: string
  destinationId: string
  name: string
  enabled: boolean
  sources: JobSource[]
  excludes: string[]
  /** Null = the upload is not limited. */
  bandwidth: BandwidthLimit | null
  /** Null = the job runs only on demand. */
  schedule: JobSchedule | null
  retention: Retention
  hooks: JobHooks
  alerts: JobAlerts
  /** Next planned run of an enabled scheduled job, worked out by the server (the agent follows its own clock). */
  nextRunAt: string | null
  revision: number
  createdAt: string
  updatedAt: string
  /** Null or absent = the job stops nothing. */
  dockerConsistency?: DockerConsistency | null
}

/** The repository created with a job: its password is returned this once. */
export interface NewRepository {
  id: string
  path: string
  password: string
}

export interface CreatedJob {
  job: BackupJob
  repository: NewRepository | null
}

export interface JobFields {
  name: string
  enabled: boolean
  sources: JobSource[]
  excludes: string[]
  bandwidth: BandwidthLimit | null
  schedule: JobSchedule | null
  retention: Retention
  hooks: JobHooks
  alerts: JobAlerts
  /** Absent or null = the job stops nothing. */
  dockerConsistency?: DockerConsistency | null
}

export const jobsKey = ['jobs'] as const
const base = '/api/v1/jobs'

export function useJobs() {
  return useQuery({
    queryKey: jobsKey,
    queryFn: ({ signal }) => apiRequest<BackupJob[]>(base, { signal }),
  })
}

/** One job (its detail page). Under `jobsKey`: a change to the list refreshes it too. */
export function useJob(id: string | undefined) {
  return useQuery({
    queryKey: [...jobsKey, id],
    queryFn: ({ signal }) => apiRequest<BackupJob>(`${base}/${id ?? ''}`, { signal }),
    enabled: id !== undefined && id !== '',
  })
}

function useRefresh() {
  const client = useQueryClient()
  return () => client.invalidateQueries({ queryKey: jobsKey })
}

export function useCreateJob() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: (job: JobFields & { agentId: string; destinationId: string }) =>
      apiRequest<CreatedJob>(base, { method: 'POST', json: job }),
    onSuccess: refresh,
  })
}

export function useUpdateJob() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: ({ id, ...fields }: JobFields & { id: string }) =>
      apiRequest<BackupJob>(`${base}/${id}`, { method: 'PUT', json: fields }),
    onSuccess: refresh,
  })
}

export function useDeleteJob() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: (id: string) => apiRequest<undefined>(`${base}/${id}`, { method: 'DELETE' }),
    onSuccess: refresh,
  })
}

/** POST /api/v1/jobs/{id}/run: 202 once the agent accepted. The runs list is refreshed by the run event. */
export function useRunJob() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (id: string) => apiRequest<{ runId: string }>(`${base}/${id}/run`, { method: 'POST' }),
    onSuccess: () => client.invalidateQueries({ queryKey: ['runs'] }),
  })
}

/** POST /api/v1/schedules/preview: the expression as stored and its next 5 runs (UTC). */
export interface SchedulePreview {
  cron: string
  timeZone: string
  occurrences: string[]
}

/** The next runs of an expression, asked to the server (Cronos, as the agent): no cron library in the browser. */
export function useSchedulePreview(cron: string | null, timeZone: string) {
  return useQuery({
    queryKey: ['schedule-preview', cron, timeZone],
    queryFn: ({ signal }) =>
      apiRequest<SchedulePreview>('/api/v1/schedules/preview', {
        method: 'POST',
        json: { cron, timeZone },
        signal,
      }),
    enabled: cron !== null && timeZone.trim() !== '',
    retry: false,
    staleTime: 60_000,
  })
}
