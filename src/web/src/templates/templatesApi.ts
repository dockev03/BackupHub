import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'
import type { BandwidthLimit } from '@/jobs/bandwidth'
import type {
  BackupJob,
  DockerConsistency,
  JobAlerts,
  JobHooks,
  JobSource,
  NewRepository,
} from '@/jobs/jobsApi'
import type { JobSchedule } from '@/jobs/schedule'

/** A parameter of a template: `{name}` in a path, a Compose project or an exclusion. A null default makes the value required. */
export interface TemplateParameter {
  name: string
  defaultValue: string | null
}

/** Retention as a template stores it: every count is optional. */
export interface TemplateRetention {
  keepLast: number | null
  keepDaily: number | null
  keepWeekly: number | null
  keepMonthly: number | null
  keepYearly: number | null
  pruneMode: string | null
}

/** What a template carries of a job (F40): neither the agent nor the destination. */
export interface TemplateDefinition {
  sources: JobSource[]
  excludes?: string[] | null
  bandwidth?: BandwidthLimit | null
  schedule?: JobSchedule | null
  retention?: TemplateRetention | null
  hooks?: JobHooks | null
  alerts?: JobAlerts | null
  dockerConsistency?: DockerConsistency | null
}

/** One template of GET /api/v1/job-templates. A built-in one is read-only (`builtIn`, with a `key`). */
export interface JobTemplate {
  id: string
  builtIn: boolean
  key: string | null
  name: string
  description: string | null
  parameters: TemplateParameter[]
  definition: TemplateDefinition
  createdAt: string | null
  updatedAt: string | null
}

export interface JobTemplateFields {
  name: string
  description: string | null
  parameters: TemplateParameter[]
  definition: TemplateDefinition
}

export interface ApplyTemplateFields {
  agentIds?: string[]
  groupId?: string
  destinationId: string
  name?: string
  enabled: boolean
  values: Record<string, string>
}

export interface AppliedRepository {
  agentId: string
  repositoryId: string
  path: string
  password: string
}

export interface ApplyFailure {
  agentId: string
  agentName: string
  /** `invalid`, `job_name_taken`, `source_outside_roots`... (the job error codes). */
  code: string
  errors: Record<string, string[]> | null
}

/** 201 (all created) or 207 (some failed after the checks, `failures` says which). */
export interface ApplyResult {
  jobs: BackupJob[]
  repositories: AppliedRepository[]
  failures: ApplyFailure[]
}

export const templatesKey = ['job-templates'] as const
const base = '/api/v1/job-templates'

export function useJobTemplates() {
  return useQuery({
    queryKey: templatesKey,
    queryFn: ({ signal }) => apiRequest<JobTemplate[]>(base, { signal }),
  })
}

function useRefresh() {
  const client = useQueryClient()
  return () => client.invalidateQueries({ queryKey: templatesKey })
}

export function useCreateTemplate() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: (fields: JobTemplateFields) =>
      apiRequest<JobTemplate>(base, { method: 'POST', json: fields }),
    onSuccess: refresh,
  })
}

export function useUpdateTemplate() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: ({ id, ...fields }: JobTemplateFields & { id: string }) =>
      apiRequest<JobTemplate>(`${base}/${id}`, { method: 'PUT', json: fields }),
    onSuccess: refresh,
  })
}

export function useDeleteTemplate() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: (id: string) => apiRequest<undefined>(`${base}/${id}`, { method: 'DELETE' }),
    onSuccess: refresh,
  })
}

/** Creates one job per agent, all or nothing. The jobs and the repositories change: both lists are refreshed. */
export function useApplyTemplate() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: ({ id, ...fields }: ApplyTemplateFields & { id: string }) =>
      apiRequest<ApplyResult>(`${base}/${id}/apply`, { method: 'POST', json: fields }),
    onSettled: () =>
      Promise.all([
        client.invalidateQueries({ queryKey: ['jobs'] }),
        client.invalidateQueries({ queryKey: ['destinations'] }),
      ]),
  })
}

/** A repository created while applying, in the shape the password dialog shows. */
export const toNewRepository = (repository: AppliedRepository): NewRepository => ({
  id: repository.repositoryId,
  path: repository.path,
  password: repository.password,
})
