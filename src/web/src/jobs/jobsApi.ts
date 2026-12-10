import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'
import type { BandwidthLimit } from './bandwidth'

/** One job of GET /api/v1/jobs. */
export interface BackupJob {
  id: string
  agentId: string
  destinationId: string
  name: string
  enabled: boolean
  sources: string[]
  excludes: string[]
  /** Null = the upload is not limited. */
  bandwidth: BandwidthLimit | null
  revision: number
  createdAt: string
  updatedAt: string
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
  sources: string[]
  excludes: string[]
  bandwidth: BandwidthLimit | null
}

export const jobsKey = ['jobs'] as const
const base = '/api/v1/jobs'

export function useJobs() {
  return useQuery({
    queryKey: jobsKey,
    queryFn: ({ signal }) => apiRequest<BackupJob[]>(base, { signal }),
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
