import { AlertTriangle, ArrowUpRight, Database, LayoutGrid, Monitor, Plus, PlusCircle } from 'lucide-react'
import { useTranslation } from 'react-i18next'
import { HeaderSearch } from '@/components/layout/header-search'
import { TopBar } from '@/components/layout/top-bar'
import { Card, CardHeader } from '@/components/ui/card'
import { CircleAction } from '@/components/ui/circle-action'
import { DeltaBadge } from '@/components/ui/delta-badge'
import { Gauge } from '@/components/ui/gauge'
import { HeroAction, HeroCard } from '@/components/ui/hero-card'
import { KpiStat } from '@/components/ui/kpi-stat'
import { Pill } from '@/components/ui/pill'
import { PlatformChip } from '@/components/ui/platform-chip'
import { RingProgress } from '@/components/ui/ring-progress'
import { StackedNotes } from '@/components/ui/stacked-notes'
import { StatusBadge } from '@/components/ui/status-badge'
import { ToastPill } from '@/components/ui/toast-pill'
import { demoActiveJobs, demoHealth, demoKpis, demoRuns, demoStorage, type DemoRun } from '@/demo/data'
import { useFormatters } from '@/lib/format'
import { useCountUp } from '@/lib/useCountUp'
import { cn } from '@/lib/utils'

const runColumns = ['agent', 'job', 'status', 'added', 'duration', 'end'] as const

const span = {
  health: 'col-span-4 max-[1100px]:col-span-6',
  hero: 'col-span-2 max-[1100px]:col-span-6',
  watch: 'col-span-3 max-[1100px]:col-span-6',
  storage: 'col-span-3 max-[1100px]:col-span-6',
  full: 'col-span-12',
}

/**
 * Design system demo (phase 00): base components laid out like the reference mockup,
 * with fictitious data. Rebrand and FR/EN switch apply live.
 */
export function DesignSystemDemoPage() {
  const { t } = useTranslation()
  const f = useFormatters()

  const jobLabel = (run: DemoRun) => ('key' in run.job ? t(`demo.jobs.${run.job.key}`) : run.job.id)

  const sizeFromMb = (mb: number) => {
    if (mb === 0) return t('units.size.b', { value: f.integer(0) })
    if (mb >= 1024) return t('units.size.gb', { value: f.number(mb / 1024, 1) })
    return t('units.size.mb', { value: f.integer(mb) })
  }

  return (
    <div className="px-6 pt-5 pb-10 max-[720px]:px-4 max-[720px]:pt-3.5">
      <div className="mx-auto max-w-[1320px]">
        <TopBar activeId="dashboard" userInitials="KG" />

        <section className="mb-5 grid grid-cols-[1fr_auto] items-end gap-6 max-[1100px]:grid-cols-1">
          <HeaderSearch />
          <div className="flex gap-11 max-[1100px]:gap-7 max-[720px]:flex-wrap max-[720px]:gap-[18px]">
            <KpiStat
              label={t('kpi.agentsOnline')}
              value={demoKpis.agentsOnline}
              format={f.integer}
              suffix={
                <span className="text-subtle font-medium">
                  {t('kpi.ofTotal', { total: f.integer(demoKpis.agentsTotal) })}
                </span>
              }
              badge={
                <DeltaBadge trend="up">
                  {t('delta.count', { value: `+${f.integer(demoKpis.agentsDelta)}` })}
                </DeltaBadge>
              }
            />
            <KpiStat
              label={t('kpi.backups24h')}
              value={demoKpis.backups24h}
              format={f.integer}
              badge={
                <DeltaBadge trend="up">
                  {t('delta.percent', { value: `+${f.integer(demoKpis.backupsDeltaPercent)}` })}
                </DeltaBadge>
              }
            />
            <KpiStat
              label={t('kpi.failures24h')}
              value={demoKpis.failures24h}
              format={f.integer}
              badge={
                <DeltaBadge trend="down">
                  {t('delta.count', { value: `+${f.integer(demoKpis.failuresDelta)}` })}
                </DeltaBadge>
              }
            />
            <KpiStat
              label={t('kpi.protectedVolume')}
              value={demoKpis.protectedTb}
              format={(v) => f.number(v, 2)}
              suffix={<span className="text-muted-foreground text-xl font-medium">{t('units.tb')}</span>}
            />
          </div>
        </section>

        <main className="grid grid-cols-12 gap-4 max-[720px]:grid-cols-1 max-[720px]:[&>*]:col-span-1">
          <Card index={1} className={span.health}>
            <CardHeader
              title={t('cards.health.title')}
              action={
                <CircleAction aria-label={t('actions.add')}>
                  <Plus aria-hidden className="size-4" />
                </CircleAction>
              }
            />
            <HealthBody />
            <div className="mt-3.5 flex flex-wrap items-center gap-2.5">
              <PlatformChip
                icon={Monitor}
                count={demoHealth.linuxAgents}
                healthy
                label={t('cards.health.linuxAgents')}
              />
              <PlatformChip
                icon={LayoutGrid}
                count={demoHealth.windowsAgents}
                healthy
                label={t('cards.health.windowsAgents')}
              />
              <PlatformChip
                icon={Database}
                count={demoHealth.failingDatabases}
                healthy={false}
                label={t('cards.health.databases')}
              />
              <ToastPill
                icon={<AlertTriangle aria-hidden className="size-4" />}
                title={demoHealth.lastFailure.job}
                subtitle={t('cards.health.failedAgo', { count: demoHealth.lastFailure.hoursAgo })}
              />
            </div>
          </Card>

          <HeroCard
            index={2}
            className={span.hero}
            title={t('cards.running.title')}
            action={
              <CircleAction
                aria-label={t('actions.open')}
                className="border-accent-foreground/35 text-accent-foreground"
              >
                <ArrowUpRight aria-hidden className="size-4" />
              </CircleAction>
            }
            cta={
              <HeroAction>
                <PlusCircle aria-hidden className="size-4" />
                {t('actions.launchJob')}
              </HeroAction>
            }
            value={<CountUpValue value={demoActiveJobs} format={f.integer} />}
            caption={t('cards.running.caption')}
          />

          <Card index={3} className={span.watch}>
            <CardHeader
              title={t('cards.watch.title')}
              action={
                <CircleAction aria-label={t('actions.seeAll')}>
                  <Plus aria-hidden className="size-4" />
                </CircleAction>
              }
            />
            <StackedNotes
              notes={[
                { id: 'cert', title: t('demo.notes.certificate') },
                { id: 'quota', title: t('demo.notes.quota', { percent: f.integer(80) }) },
                {
                  id: 'docker',
                  title: t('demo.notes.dockerStale', { hours: f.integer(26) }),
                  when: t('time.hoursAgo', { count: 26 }),
                  tag: 'vps-stacks',
                },
              ]}
            />
          </Card>

          <Card index={4} className={span.storage}>
            <CardHeader
              title={t('cards.storage.title')}
              action={
                <CircleAction aria-label={t('actions.details')}>
                  <ArrowUpRight aria-hidden className="size-4" />
                </CircleAction>
              }
            />
            <div className="mt-1.5 flex items-center gap-4">
              <RingProgress ratio={demoStorage.usedPercent / 100} />
              <div>
                <span className="text-[30px] font-semibold tracking-[-0.03em]">
                  {t('units.percent', { value: f.integer(demoStorage.usedPercent) })}
                </span>
                <small className="text-muted-foreground block text-xs">
                  {t('cards.storage.usage', {
                    used: t('units.size.tb', { value: f.number(demoStorage.usedTb, 2) }),
                    total: t('units.size.tb', { value: f.integer(demoStorage.totalTb) }),
                  })}
                </small>
              </div>
            </div>
            <div className="mt-4 grid gap-2">
              {demoStorage.agents.map((agent, i) => (
                <div key={agent.host} className="grid grid-cols-[90px_1fr_auto] items-center gap-2.5 text-xs">
                  <span>{agent.host}</span>
                  <div className="bg-surface-2 h-2 overflow-hidden rounded">
                    <div
                      className={cn('h-full rounded', i === 0 ? 'bg-accent' : 'bg-ink')}
                      style={{ width: `${agent.percent}%` }}
                    />
                  </div>
                  <span className="text-muted-foreground font-mono text-[11.5px]">
                    {t('units.size.gb', { value: f.integer(agent.gb) })}
                  </span>
                </div>
              ))}
            </div>
          </Card>

          <Card index={5} className={span.full}>
            <CardHeader title={t('cards.runs.title')} action={<Pill>{t('filters.allStatuses')}</Pill>} />
            <div className="overflow-x-auto">
              <table className="w-full border-collapse text-[13px]">
                <thead>
                  <tr>
                    {runColumns.map((column) => (
                      <th
                        key={column}
                        className="text-muted-foreground px-3 pb-2.5 text-left text-xs font-medium"
                      >
                        {t(`cards.runs.columns.${column}`)}
                      </th>
                    ))}
                  </tr>
                </thead>
                <tbody>
                  {demoRuns.map((run) => (
                    <tr key={run.id} className="hover:bg-surface-2 transition-colors duration-200">
                      <td className="border-t p-3">
                        <span className="flex items-center gap-2.5 font-semibold">
                          <i className="bg-surface-2 text-muted-foreground grid size-[30px] place-items-center rounded-[10px] text-xs not-italic">
                            {t(`os.initial.${run.os}`)}
                          </i>
                          {run.host}
                        </span>
                      </td>
                      <td className="border-t p-3">{jobLabel(run)}</td>
                      <td className="border-t p-3">
                        <RunStatusBadge run={run} />
                      </td>
                      <td className="text-muted-foreground border-t p-3 font-mono text-[11.5px]">
                        {sizeFromMb(run.addedMb)}
                      </td>
                      <td className="text-muted-foreground border-t p-3 font-mono text-[11.5px]">
                        {run.duration}
                      </td>
                      <td className="text-muted-foreground border-t p-3 font-mono text-[11.5px]">
                        {run.end ?? t('common.none')}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </Card>
        </main>
      </div>
    </div>
  )
}

function HealthBody() {
  const { t } = useTranslation()
  const f = useFormatters()
  return (
    <div className="grid grid-cols-[auto_1fr] items-center gap-2.5">
      <div>
        <small className="text-muted-foreground text-xs">{t('cards.health.successRate')}</small>
        <div className="my-1 flex items-center gap-2 text-[40px] font-semibold tracking-[-0.03em]">
          <CountUpValue
            value={demoHealth.successRate}
            format={(v) => t('units.percent', { value: f.number(v, 1) })}
          />
          <DeltaBadge trend="soft">{t('cards.health.healthy')}</DeltaBadge>
        </div>
        <small className="text-muted-foreground text-xs">
          {t('cards.health.runs', { count: demoHealth.runs })}
        </small>
      </div>
      <Gauge ratio={demoHealth.successRate / 100} className="w-full max-w-[230px] justify-self-end" />
    </div>
  )
}

function CountUpValue({ value, format }: { value: number; format: (v: number) => string }) {
  return <span className="tabular-nums">{format(useCountUp(value))}</span>
}

function RunStatusBadge({ run }: { run: DemoRun }) {
  const { t } = useTranslation()
  const f = useFormatters()
  switch (run.status) {
    case 'running':
      return (
        <StatusBadge status="running">
          {t('status.runningProgress', { percent: f.integer(run.progress ?? 0) })}
        </StatusBadge>
      )
    case 'failure':
      return <StatusBadge status="failure">{t('status.failure')}</StatusBadge>
    case 'success':
      return <StatusBadge status="success">{t('status.success')}</StatusBadge>
  }
}
