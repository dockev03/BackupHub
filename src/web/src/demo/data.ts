import type { RunStatus } from '@/components/ui/status-badge'

/**
 * Fictitious values for the design system demo page (same as docs/design/dashboard-reference.html).
 * Host names are identifiers, not UI text; job names are translation keys.
 */
export const demoKpis = {
  agentsOnline: 12,
  agentsTotal: 14,
  agentsDelta: 2,
  backups24h: 47,
  backupsDeltaPercent: 8,
  failures24h: 2,
  failuresDelta: 1,
  protectedTb: 1.28,
}

export const demoHealth = {
  successRate: 98.6,
  runs: 312,
  linuxAgents: 9,
  windowsAgents: 3,
  failingDatabases: 1,
  lastFailure: { job: 'mariadb-nextcloud', hoursAgo: 2 },
}

export const demoActiveJobs = 3

export const demoStorage = {
  usedPercent: 68,
  usedTb: 1.36,
  totalTb: 2,
  agents: [
    { host: 'vps-stacks', percent: 72, gb: 812 },
    { host: 'nas-home', percent: 41, gb: 398 },
    { host: 'pc-bureau', percent: 16, gb: 150 },
  ],
}

export type DemoJobKey = 'dockerVolumes' | 'userProfile' | 'homeAssistant'

export interface DemoRun {
  id: string
  host: string
  os: 'linux' | 'windows'
  /** Translation key under demo.jobs, or a raw identifier (database name). */
  job: { key: DemoJobKey } | { id: string }
  status: RunStatus
  progress?: number
  addedMb: number
  duration: string
  end?: string
}

export const demoRuns: readonly DemoRun[] = [
  {
    id: 'r1',
    host: 'vps-stacks',
    os: 'linux',
    job: { key: 'dockerVolumes' },
    status: 'running',
    progress: 64,
    addedMb: 1126,
    duration: '06:12',
  },
  {
    id: 'r2',
    host: 'vps-stacks',
    os: 'linux',
    job: { id: 'mariadb-nextcloud' },
    status: 'failure',
    addedMb: 0,
    duration: '00:04',
    end: '11:02',
  },
  {
    id: 'r3',
    host: 'pc-bureau',
    os: 'windows',
    job: { key: 'userProfile' },
    status: 'success',
    addedMb: 214,
    duration: '03:41',
    end: '10:30',
  },
  {
    id: 'r4',
    host: 'raspberry-ha',
    os: 'linux',
    job: { key: 'homeAssistant' },
    status: 'success',
    addedMb: 38,
    duration: '00:52',
    end: '04:00',
  },
]
