import { useQuery } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'
import type { DestinationStorage } from '@/destinations/destinationsApi'

/** GET /api/v1/dashboard: everything the dashboard shows but the recent runs, in one answer (UI.md). */
export interface DashboardKpis {
  agentsOnline: number
  agentsTotal: number
  backups24h: number
  backups24hPrevious: number
  failures24h: number
  failures24hPrevious: number
  protectedBytes: number | null
  protectedBytes7dAgo: number | null
}

export interface PlatformCount {
  os: string
  total: number
  online: number
}

/** Database instances of the active agents; `online` counts those whose agent is connected. */
export interface DatabaseCount {
  total: number
  online: number
}

export interface LastFailure {
  runId: string
  jobId: string
  jobName: string
  agentName: string
  at: string
  message: string | null
}

export interface DashboardHealth {
  succeeded7d: number
  failed7d: number
  /** Percent, one decimal; null when no run ended in the period. */
  successRate7d: number | null
  platforms: PlatformCount[]
  databases: DatabaseCount
  lastFailure: LastFailure | null
  /** Repositories by their last finished integrity check (07b); null on an older server. */
  integrity?: IntegrityHealth | null
}

export interface IntegrityHealth {
  healthy: number
  damaged: number
  failed: number
  unknown: number
}

export type AttentionKind =
  | 'jobFailed'
  | 'jobLate'
  | 'agentOffline'
  | 'certificateExpiring'
  | 'quotaWarning'
  | 'repositoryDamaged'
  | 'restoreTestFailed'

export interface Attention {
  kind: AttentionKind
  severity: 'danger' | 'warning'
  name: string
  jobId: string | null
  agentId: string | null
  destinationId: string | null
  since: string | null
  expiresAt: string | null
  percent: number | null
}

export interface AgentStorage {
  agentId: string
  agentName: string
  storedBytes: number
}

export interface VolumeDay {
  /** `yyyy-MM-dd`, UTC. */
  day: string
  dataAddedBytes: number
  runs: number
}

export interface UpcomingSlot {
  hourStart: string
  runs: number
  expectedBytes: number
}

export interface UpcomingRun {
  jobId: string
  jobName: string
  agentName: string
  at: string
  expectedBytes: number
}

export interface Dashboard {
  generatedAt: string
  kpis: DashboardKpis
  health: DashboardHealth
  runningRuns: number
  attention: Attention[]
  storage: { warningPercent: number; trendDays: number; destinations: DestinationStorage[] }
  storageByAgent: AgentStorage[]
  volume: VolumeDay[]
  upcoming: { days: number; slots: UpcomingSlot[]; next: UpcomingRun[] }
}

export const dashboardKey = ['dashboard'] as const

/** Refreshed by the run and agent events, and every minute as a safety net (late jobs have no event). */
export function useDashboard() {
  return useQuery({
    queryKey: dashboardKey,
    queryFn: ({ signal }) => apiRequest<Dashboard>('/api/v1/dashboard', { signal }),
    refetchInterval: 60_000,
  })
}
