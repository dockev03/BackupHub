import { ShieldAlert, ShieldCheck } from 'lucide-react'
import { useMemo, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useAgents } from '@/agents/agentsApi'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { useMe } from '@/auth/session'
import { Card } from '@/components/ui/card'
import { StatusBadge } from '@/components/ui/status-badge'
import { useDestinations } from '@/destinations/destinationsApi'
import { MaintenanceError } from '@/maintenance/MaintenanceError'
import {
  isOperationActive,
  useCancelOperation,
  useRepositoryIntegrity,
  useStartIntegrityCheck,
  type IntegrityCheck,
  type IntegrityHealth,
  type RepositoryIntegrity,
} from '@/maintenance/maintenanceApi'
import { NeutralBadge, OperationBadge } from '@/maintenance/OperationBadge'
import { formatDuration, useDateTime } from '@/maintenance/useDateTime'
import { IntegritySettingsDialog } from './IntegritySettingsDialog'

/** Integrity (F20): the health of every repository, its checks, and what an administrator may do about them. */
export function IntegrityPage() {
  const { t } = useTranslation()
  const isAdmin = useMe().data?.roles.includes('Admin') ?? false
  const integrity = useRepositoryIntegrity()
  const agents = useAgents({})
  const destinations = useDestinations()
  const names = useMemo(
    () => ({
      agent: new Map((agents.data ?? []).map((a) => [a.id, a.name])),
      destination: new Map((destinations.data ?? []).map((d) => [d.id, d.name])),
    }),
    [agents.data, destinations.data],
  )

  let body
  if (integrity.isPending) {
    body = <p role="status">{t('integrity.loading')}</p>
  } else if (integrity.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('integrity.loadError')}
      </p>
    )
  } else if (integrity.data.length === 0) {
    body = <p className="text-muted-foreground text-sm">{t('integrity.empty')}</p>
  } else {
    body = (
      <div className="grid gap-4 lg:grid-cols-2">
        {integrity.data.map((repository, index) => (
          <RepositoryCard
            key={repository.repositoryId}
            index={index}
            repository={repository}
            isAdmin={isAdmin}
            title={t('integrity.repositoryTitle', {
              agent: names.agent.get(repository.agentId) ?? t('jobs.unknownAgent'),
              destination: names.destination.get(repository.destinationId) ?? t('jobs.unknownDestination'),
            })}
          />
        ))}
      </div>
    )
  }

  return (
    <main className="flex flex-col gap-4">
      <div>
        <h1 className="text-2xl font-bold tracking-tight">{t('nav.integrity')}</h1>
        <p className="text-muted-foreground mt-1 max-w-2xl text-sm">{t('integrity.intro')}</p>
      </div>
      {body}
    </main>
  )
}

export function HealthBadge({ health }: { health: IntegrityHealth }) {
  const { t } = useTranslation()
  const text = t(`integrity.health.${health}`)
  if (health === 'healthy') return <StatusBadge status="success">{text}</StatusBadge>
  if (health === 'damaged' || health === 'failed') return <StatusBadge status="failure">{text}</StatusBadge>
  return <NeutralBadge status={health}>{text}</NeutralBadge>
}

function RepositoryCard({
  repository,
  title,
  isAdmin,
  index,
}: {
  repository: RepositoryIntegrity
  title: string
  isAdmin: boolean
  index: number
}) {
  const { t } = useTranslation()
  const dateTime = useDateTime()
  const start = useStartIntegrityCheck(repository.repositoryId)
  const cancel = useCancelOperation()
  const [settingsOpen, setSettingsOpen] = useState(false)
  const [historyOpen, setHistoryOpen] = useState(false)
  const { settings, checks } = repository
  const active = checks.find((c) => isOperationActive(c.status))
  const last = checks.find((c) => c.status === 'Succeeded' || c.status === 'Failed')

  return (
    <Card index={index} data-testid="repository-integrity" className="flex flex-col gap-4">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <h2 className="text-base leading-tight font-semibold">{title}</h2>
        <HealthBadge health={repository.health} />
      </div>

      {!repository.initialized ? (
        <p className="text-muted-foreground text-sm">{t('integrity.notInitialized')}</p>
      ) : (
        <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1.5 text-sm">
          <dt className="text-muted-foreground">{t('integrity.lastCheck')}</dt>
          <dd data-testid="last-check">
            {last?.finishedAt != null
              ? t('integrity.lastCheckValue', {
                  date: dateTime(last.finishedAt),
                  percent: last.readDataPercent,
                })
              : t('integrity.never')}
          </dd>
          <dt className="text-muted-foreground">{t('integrity.nextCheck')}</dt>
          <dd>
            {settings.enabled && repository.nextCheckAt !== null
              ? dateTime(repository.nextCheckAt)
              : t('integrity.disabled')}
          </dd>
          <dt className="text-muted-foreground">{t('integrity.plan')}</dt>
          <dd>
            {t('integrity.planValue', { days: settings.intervalDays, percent: settings.subsetPercent })}
            {settings.fullMonthly && ` ${t('integrity.planFull')}`}
          </dd>
        </dl>
      )}

      {last?.damaged === true && <DamageReport check={last} />}
      {last?.status === 'Failed' && last.message !== null && (
        <p role="alert" className="bg-danger-soft text-danger rounded-xl px-3 py-2 text-sm">
          {t('integrity.couldNotRun')} <span className="font-mono text-xs break-all">{last.message}</span>
        </p>
      )}

      {active !== undefined && (
        <div className="flex flex-wrap items-center gap-2" data-testid="active-check">
          <OperationBadge status={active.status} />
          <span className="text-muted-foreground text-xs">
            {t('integrity.running', { percent: active.readDataPercent })}
          </span>
        </div>
      )}

      <MaintenanceError error={start.error ?? cancel.error} />

      {isAdmin && (
        <div className="flex flex-wrap gap-2">
          {active === undefined ? (
            <button
              type="button"
              className={primaryButtonClass}
              disabled={!repository.initialized || start.isPending}
              onClick={() => {
                start.mutate()
              }}
            >
              {t('integrity.checkNow')}
            </button>
          ) : (
            <button
              type="button"
              className={secondaryButtonClass}
              disabled={cancel.isPending}
              onClick={() => {
                cancel.mutate(active.id)
              }}
            >
              {t('integrity.cancel')}
            </button>
          )}
          <button
            type="button"
            className={secondaryButtonClass}
            onClick={() => {
              setSettingsOpen(true)
            }}
          >
            {t('integrity.settingsButton')}
          </button>
        </div>
      )}

      {checks.length > 0 && (
        <div className="flex flex-col gap-2">
          <button
            type="button"
            aria-expanded={historyOpen}
            className="text-muted-foreground hover:text-foreground w-fit text-xs font-semibold"
            onClick={() => {
              setHistoryOpen((open) => !open)
            }}
          >
            {t(historyOpen ? 'integrity.hideHistory' : 'integrity.showHistory', { count: checks.length })}
          </button>
          {historyOpen && (
            <ul className="flex flex-col gap-1.5" aria-label={t('integrity.historyLabel')}>
              {checks.map((check) => (
                <CheckRow key={check.id} check={check} />
              ))}
            </ul>
          )}
        </div>
      )}

      {settingsOpen && (
        <IntegritySettingsDialog
          repositoryId={repository.repositoryId}
          title={t('integrity.settings.title', { name: title })}
          settings={settings}
          onClose={() => {
            setSettingsOpen(false)
          }}
        />
      )}
    </Card>
  )
}

/** A damaged repository, in the words of restic: the packs it names and the first errors (already masked by the agent). */
function DamageReport({ check }: { check: IntegrityCheck }) {
  const { t } = useTranslation()
  return (
    <div
      className="bg-danger-soft text-danger flex flex-col gap-2 rounded-2xl p-4"
      data-testid="damage-report"
    >
      <p className="flex items-start gap-2 text-sm font-semibold">
        <ShieldAlert aria-hidden className="mt-0.5 size-4 shrink-0" />
        {t('integrity.damaged', { count: check.errorCount ?? check.errors.length })}
      </p>
      {check.brokenPacks.length > 0 && (
        <div>
          <p className="text-xs font-semibold">{t('integrity.brokenPacks')}</p>
          <ul className="font-mono text-xs break-all">
            {check.brokenPacks.map((pack) => (
              <li key={pack}>{pack}</li>
            ))}
          </ul>
        </div>
      )}
      {check.errors.length > 0 && (
        <div>
          <p className="text-xs font-semibold">{t('integrity.errors')}</p>
          <ul className="font-mono text-xs break-all">
            {check.errors.map((error) => (
              <li key={error}>{error}</li>
            ))}
          </ul>
        </div>
      )}
      <p className="text-xs">{t('integrity.damagedAdvice')}</p>
    </div>
  )
}

function CheckRow({ check }: { check: IntegrityCheck }) {
  const { t } = useTranslation()
  const dateTime = useDateTime()
  return (
    <li
      data-testid="check-row"
      className="border-border flex flex-wrap items-center gap-2 border-b pb-1.5 text-xs last:border-b-0"
    >
      <OperationBadge status={check.status} />
      {check.damaged === true && (
        <span className="text-danger inline-flex items-center gap-1 font-semibold">
          <ShieldAlert aria-hidden className="size-3.5" />
          {t('integrity.health.damaged')}
        </span>
      )}
      {check.status === 'Succeeded' && check.damaged === false && (
        <span className="text-success inline-flex items-center gap-1 font-semibold">
          <ShieldCheck aria-hidden className="size-3.5" />
          {t('integrity.health.healthy')}
        </span>
      )}
      <span>{dateTime(check.finishedAt ?? check.requestedAt)}</span>
      <span className="text-muted-foreground">
        {t(`integrity.trigger.${check.trigger}`)} ·{' '}
        {t('integrity.percent', { percent: check.readDataPercent })}
        {check.durationMs !== null && ` · ${formatDuration(check.durationMs)}`}
      </span>
    </li>
  )
}
