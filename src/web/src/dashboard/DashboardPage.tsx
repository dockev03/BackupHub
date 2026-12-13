import { AlertTriangle, ArrowUpRight, Database, LayoutGrid, Monitor, type LucideIcon } from 'lucide-react'
import { useMemo, type ReactNode } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, useNavigate } from 'react-router'
import { useAgents } from '@/agents/agentsApi'
import { AnomaliesCard } from '@/anomalies/AnomaliesCard'
import { Card, CardHeader } from '@/components/ui/card'
import { CircleAction } from '@/components/ui/circle-action'
import { DeltaBadge } from '@/components/ui/delta-badge'
import { Gauge } from '@/components/ui/gauge'
import { HeroAction, HeroCard } from '@/components/ui/hero-card'
import { KpiStat } from '@/components/ui/kpi-stat'
import { PlatformChip } from '@/components/ui/platform-chip'
import { RingProgress } from '@/components/ui/ring-progress'
import { StackedNotes, type StackedNote } from '@/components/ui/stacked-notes'
import { ToastPill } from '@/components/ui/toast-pill'
import { useJobs } from '@/jobs/jobsApi'
import { useFormatBytes, useFormatters } from '@/lib/format'
import { formatRelative } from '@/lib/relativeTime'
import { useCountUp } from '@/lib/useCountUp'
import { cn } from '@/lib/utils'
import { formatDuration } from '@/runs/duration'
import { RunStatusBadge } from '@/runs/RunStatusBadge'
import { useRuns } from '@/runs/runsApi'
import { useDashboard, type Attention, type Dashboard } from './dashboardApi'
import { percentChange } from './percentChange'
import { UpcomingCard } from './UpcomingCard'
import { VolumeChart } from './VolumeChart'

const span = {
  health: 'col-span-4 max-[1100px]:col-span-6',
  hero: 'col-span-2 max-[1100px]:col-span-6',
  watch: 'col-span-3 max-[1100px]:col-span-6',
  storage: 'col-span-3 max-[1100px]:col-span-6',
  volume: 'col-span-5 max-[1100px]:col-span-12',
  upcoming: 'col-span-7 max-[1100px]:col-span-12',
  full: 'col-span-12',
}

/** Dashboard (UI.md): the state of the backups at a glance, from one API answer plus the latest runs. */
export function DashboardPage() {
  const { t } = useTranslation()
  const query = useDashboard()
  return (
    <main>
      <h1 className="sr-only">{t('nav.dashboard')}</h1>
      {query.isPending && <p role="status">{t('dashboard.loading')}</p>}
      {query.isError && <p role="alert">{t('dashboard.failed')}</p>}
      {query.isSuccess && <DashboardView data={query.data} />}
    </main>
  )
}

function CountUpValue({ value, format }: { value: number; format: (v: number) => string }) {
  return <span className="tabular-nums">{format(useCountUp(value))}</span>
}

function DashboardView({ data }: { data: Dashboard }) {
  const { t } = useTranslation()
  const f = useFormatters()
  const bytes = useFormatBytes()
  const { kpis } = data

  const backupsDelta = percentChange(kpis.backups24h, kpis.backups24hPrevious)
  const failuresDelta = kpis.failures24h - kpis.failures24hPrevious
  const protectedDelta =
    kpis.protectedBytes !== null && kpis.protectedBytes7dAgo !== null && kpis.protectedBytes7dAgo > 0
      ? percentChange(kpis.protectedBytes, kpis.protectedBytes7dAgo)
      : null
  const signed = (value: number) => `${value > 0 ? '+' : ''}${f.integer(value)}`

  return (
    <div>
      <section aria-label={t('dashboard.kpis')} className="mb-5 flex flex-wrap gap-11 max-[720px]:gap-[18px]">
        <KpiStat
          label={t('kpi.agentsOnline')}
          value={kpis.agentsOnline}
          format={f.integer}
          suffix={
            <span className="text-subtle font-medium">
              {t('kpi.ofTotal', { total: f.integer(kpis.agentsTotal) })}
            </span>
          }
        />
        <KpiStat
          label={t('kpi.backups24h')}
          value={kpis.backups24h}
          format={f.integer}
          badge={
            backupsDelta === null ? undefined : (
              <DeltaBadge trend={backupsDelta >= 0 ? 'up' : 'down'}>
                {t('delta.percent', { value: signed(backupsDelta) })}
              </DeltaBadge>
            )
          }
        />
        <KpiStat
          label={t('kpi.failures24h')}
          value={kpis.failures24h}
          format={f.integer}
          badge={
            failuresDelta === 0 ? undefined : (
              <DeltaBadge trend={failuresDelta > 0 ? 'down' : 'up'}>
                {t('delta.count', { value: signed(failuresDelta) })}
              </DeltaBadge>
            )
          }
        />
        <div>
          <small className="text-muted-foreground mb-1 block text-xs">{t('kpi.protectedVolume')}</small>
          <div className="flex items-center gap-2 text-[34px] font-semibold tracking-[-0.03em] tabular-nums max-[720px]:text-[28px]">
            <span>{kpis.protectedBytes === null ? t('common.none') : bytes(kpis.protectedBytes)}</span>
            {protectedDelta !== null && (
              <DeltaBadge trend={protectedDelta >= 0 ? 'up' : 'down'}>
                {t('delta.percent', { value: signed(protectedDelta) })}
              </DeltaBadge>
            )}
          </div>
        </div>
      </section>

      <div className="grid grid-cols-12 gap-4 max-[720px]:grid-cols-1 max-[720px]:[&>*]:col-span-1">
        <HealthCard data={data} />
        <RunningCard count={data.runningRuns} />
        <AttentionCard items={data.attention} />
        <StorageCard data={data} />
        <Card index={5} className={span.volume}>
          <CardHeader title={t('dashboard.volume.title')} />
          <VolumeChart days={data.volume} />
        </Card>
        <Card index={6} className={span.upcoming}>
          <CardHeader title={t('dashboard.upcoming.title')} />
          <UpcomingCard upcoming={data.upcoming} />
        </Card>
        <AnomaliesCard index={7} className={span.full} />
        <RecentRunsCard />
      </div>
    </div>
  )
}

const platformIcons: Partial<Record<string, LucideIcon>> = { linux: Monitor, windows: LayoutGrid }

function HealthCard({ data }: { data: Dashboard }) {
  const { t, i18n } = useTranslation()
  const f = useFormatters()
  const { health } = data
  const total = health.succeeded7d + health.failed7d
  const rate = health.successRate7d
  const failure = health.lastFailure
  return (
    <Card index={1} className={span.health}>
      <CardHeader title={t('cards.health.title')} />
      <div className="grid grid-cols-[auto_1fr] items-center gap-2.5">
        <div>
          <small className="text-muted-foreground text-xs">{t('cards.health.successRate')}</small>
          <div className="my-1 flex items-center gap-2 text-[40px] font-semibold tracking-[-0.03em]">
            {rate === null ? (
              <span>{t('common.none')}</span>
            ) : (
              <CountUpValue value={rate} format={(v) => t('units.percent', { value: f.number(v, 1) })} />
            )}
            {rate !== null && rate >= 95 && <DeltaBadge trend="soft">{t('cards.health.healthy')}</DeltaBadge>}
          </div>
          <small className="text-muted-foreground text-xs">{t('cards.health.runs', { count: total })}</small>
        </div>
        <Gauge ratio={(rate ?? 0) / 100} className="w-full max-w-[230px] justify-self-end" />
      </div>
      <div className="mt-3.5 flex flex-wrap items-center gap-2.5">
        {health.platforms.map((p) => (
          <PlatformChip
            key={p.os}
            icon={platformIcons[p.os] ?? Monitor}
            count={p.total}
            healthy={p.online === p.total}
            label={t('dashboard.health.platform', {
              os: t(`dashboard.os.${p.os}`, { defaultValue: p.os }),
              online: p.online,
              total: p.total,
            })}
          />
        ))}
        {health.databases.total > 0 && (
          <Link to="/databases" data-testid="databases-chip">
            <PlatformChip
              icon={Database}
              count={health.databases.total}
              healthy={health.databases.online === health.databases.total}
              label={t('dashboard.health.databases', {
                online: health.databases.online,
                total: health.databases.total,
              })}
            />
          </Link>
        )}
        {failure !== null && (
          <Link to={`/runs?job=${failure.jobId}&run=${failure.runId}`}>
            <ToastPill
              icon={<AlertTriangle aria-hidden className="size-4" />}
              title={failure.jobName}
              subtitle={t('dashboard.health.failedAt', {
                when: formatRelative(new Date(failure.at), new Date(data.generatedAt), i18n.language),
              })}
            />
          </Link>
        )}
      </div>
    </Card>
  )
}

function RunningCard({ count }: { count: number }) {
  const { t } = useTranslation()
  const f = useFormatters()
  const navigate = useNavigate()
  return (
    <HeroCard
      index={2}
      className={span.hero}
      title={t('cards.running.title')}
      action={
        <CircleAction
          aria-label={t('actions.open')}
          className="border-accent-foreground/35 text-accent-foreground"
          onClick={() => {
            void navigate('/runs')
          }}
        >
          <ArrowUpRight aria-hidden className="size-4" />
        </CircleAction>
      }
      cta={
        <HeroAction
          onClick={() => {
            void navigate('/jobs')
          }}
        >
          {t('actions.launchJob')}
        </HeroAction>
      }
      value={<CountUpValue value={count} format={f.integer} />}
      caption={t('cards.running.caption')}
    />
  )
}

function AttentionCard({ items }: { items: Attention[] }) {
  const { t, i18n } = useTranslation()
  const f = useFormatters()
  const date = (iso: string) =>
    new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium' }).format(new Date(iso))
  // The most serious comes first in the list; the stack shows the last three, the front one being the last.
  const notes: StackedNote[] = items
    .slice(0, 3)
    .reverse()
    .map((item, i) => ({
      id: `${item.kind}-${item.name}-${i}`,
      title: t(`dashboard.attention.${item.kind}`, {
        name: item.name,
        percent: item.percent === null ? '' : f.integer(item.percent),
        date: item.expiresAt === null ? '' : date(item.expiresAt),
      }),
    }))
  return (
    <Card index={3} className={span.watch}>
      <CardHeader
        title={t('cards.watch.title')}
        action={
          items.length > 0 ? (
            <span className="text-muted-foreground text-xs">
              {t('dashboard.attention.count', { count: items.length })}
            </span>
          ) : undefined
        }
      />
      {items.length === 0 ? (
        <p className="text-muted-foreground text-sm">{t('dashboard.attention.none')}</p>
      ) : (
        <StackedNotes notes={notes} />
      )}
    </Card>
  )
}

function StorageCard({ data }: { data: Dashboard }) {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const f = useFormatters()
  const bytes = useFormatBytes()
  // The destination the closest to its quota leads the card (the one that will need attention first).
  const measured = data.storage.destinations.filter((d) => d.usedPercent !== null)
  const lead = [...measured].sort((a, b) => (b.usedPercent ?? 0) - (a.usedPercent ?? 0))[0]
  const max = Math.max(1, ...data.storageByAgent.map((a) => a.storedBytes))
  return (
    <Card index={4} className={span.storage}>
      <CardHeader
        title={t('cards.storage.title')}
        action={
          <CircleAction
            aria-label={t('actions.details')}
            onClick={() => {
              void navigate('/destinations')
            }}
          >
            <ArrowUpRight aria-hidden className="size-4" />
          </CircleAction>
        }
      />
      {lead === undefined || lead.quotaTotalBytes === null || lead.quotaUsedBytes === null ? (
        <p className="text-muted-foreground text-sm">{t('dashboard.storage.noQuota')}</p>
      ) : (
        <div className="mt-1.5 flex items-center gap-4">
          <RingProgress ratio={(lead.usedPercent ?? 0) / 100} tone={lead.warning ? 'warning' : 'accent'} />
          <div>
            <span className="text-[30px] font-semibold tracking-[-0.03em]">
              {t('units.percent', { value: f.integer(lead.usedPercent ?? 0) })}
            </span>
            <small className="text-muted-foreground block text-xs">
              {t('cards.storage.usage', {
                used: bytes(lead.quotaUsedBytes),
                total: bytes(lead.quotaTotalBytes),
              })}
            </small>
            <small className="text-muted-foreground block text-xs">{lead.name}</small>
          </div>
        </div>
      )}
      <div className="mt-4 grid gap-2">
        {data.storageByAgent.map((agent, i) => (
          <div key={agent.agentId} className="grid grid-cols-[90px_1fr_auto] items-center gap-2.5 text-xs">
            <span className="truncate">{agent.agentName}</span>
            <div className="bg-surface-2 h-2 overflow-hidden rounded">
              <div
                className={cn('h-full rounded', i === 0 ? 'bg-accent' : 'bg-ink')}
                style={{ width: `${(agent.storedBytes / max) * 100}%` }}
              />
            </div>
            <span className="text-muted-foreground font-mono text-[11.5px]">{bytes(agent.storedBytes)}</span>
          </div>
        ))}
      </div>
    </Card>
  )
}

function RecentRunsCard() {
  const { t, i18n } = useTranslation()
  const bytes = useFormatBytes()
  const runs = useRuns({}, 8)
  const jobs = useJobs()
  const agents = useAgents({})
  const jobName = useMemo(() => new Map((jobs.data ?? []).map((j) => [j.id, j.name])), [jobs.data])
  const agentName = useMemo(() => new Map((agents.data ?? []).map((a) => [a.id, a.name])), [agents.data])
  const items = runs.data?.pages[0]?.items ?? []
  const columns = ['agent', 'job', 'status', 'added', 'duration', 'end'] as const
  let body: ReactNode
  if (runs.isPending) body = <p role="status">{t('runs.loading')}</p>
  else if (runs.isError) body = <p role="alert">{t('runs.failed')}</p>
  else if (items.length === 0) body = <p className="text-muted-foreground text-sm">{t('runs.empty')}</p>
  else {
    body = (
      <div className="overflow-x-auto">
        <table className="w-full border-collapse text-[13px]">
          <thead>
            <tr>
              {columns.map((c) => (
                <th key={c} className="text-muted-foreground px-3 pb-2.5 text-left text-xs font-medium">
                  {t(`cards.runs.columns.${c}`)}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {items.map((run) => (
              <tr key={run.id} className="hover:bg-surface-2 transition-colors duration-200">
                <td className="border-t p-3 font-semibold">
                  {agentName.get(run.agentId) ?? t('runs.unknownAgent')}
                </td>
                <td className="border-t p-3">
                  <Link to={`/runs?job=${run.jobId}&run=${run.id}`} className="hover:underline">
                    {jobName.get(run.jobId) ?? t('runs.deletedJob')}
                  </Link>
                </td>
                <td className="border-t p-3">
                  <RunStatusBadge status={run.status} />
                </td>
                <td className="text-muted-foreground border-t p-3 font-mono text-[11.5px]">
                  {run.dataAddedBytes === null ? t('common.none') : bytes(run.dataAddedBytes)}
                </td>
                <td className="text-muted-foreground border-t p-3 font-mono text-[11.5px]">
                  {run.durationMs === null ? t('common.none') : formatDuration(run.durationMs)}
                </td>
                <td className="text-muted-foreground border-t p-3 font-mono text-[11.5px]">
                  {run.finishedAt === null
                    ? t('common.none')
                    : formatRelative(new Date(run.finishedAt), new Date(), i18n.language)}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    )
  }
  return (
    <Card index={8} className={span.full}>
      <CardHeader
        title={t('cards.runs.title')}
        action={
          <Link to="/runs" className="text-muted-foreground text-xs hover:underline">
            {t('actions.seeAll')}
          </Link>
        }
      />
      {body}
    </Card>
  )
}
