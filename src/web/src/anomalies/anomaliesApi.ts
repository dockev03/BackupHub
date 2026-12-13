import { useQuery } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'

/** An unusual backup (F35): `dataAdded` in bytes, `duration` in milliseconds. */
export type AnomalyMetric = 'dataAdded' | 'duration'

export interface JobAnomaly {
  id: string
  jobId: string
  jobName: string
  runId: string
  agentId: string
  metric: AnomalyMetric
  value: number
  usual: number
  ratio: number | null
  detectedAt: string
}

export const anomaliesKey = ['anomalies'] as const

/** The latest anomalies, newest first, of a job or of every job. */
export function useAnomalies(options: { jobId?: string; limit: number }) {
  const query = new URLSearchParams({ limit: String(options.limit) })
  if (options.jobId !== undefined) query.set('jobId', options.jobId)
  return useQuery({
    queryKey: [...anomaliesKey, options.jobId ?? null, options.limit],
    queryFn: ({ signal }) => apiRequest<JobAnomaly[]>(`/api/v1/anomalies?${query.toString()}`, { signal }),
  })
}
