import { useReducedMotion } from 'framer-motion'
import { AlertTriangle, Eye, RefreshCw } from 'lucide-react'
import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Area, AreaChart, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts'
import { ApiError } from '@/api/client'
import { RingProgress } from '@/components/ui/ring-progress'
import { useFormatBytes, useFormatters } from '@/lib/format'
import { formatRelative } from '@/lib/relativeTime'
import { cn } from '@/lib/utils'
import {
  refreshErrorCodes,
  useRefreshStorage,
  type DestinationStorage,
  type RepositoryStorage,
  type StoragePoint,
} from './destinationsApi'
import { RevealPasswordDialog } from './RevealPasswordDialog'

/**
 * Space of a destination (F13, docs/UI.md): what the backups take (restic), the account's use and quota (rclone
 * about, the figures of the Google console), the 30-day trend and, per repository, the last measure and, for an
 * administrator, its password.
 */
export function StoragePanel({
  storage,
  warningPercent,
  agentNames,
  isAdmin,
}: {
  storage: DestinationStorage | undefined
  warningPercent: number
  agentNames: ReadonlyMap<string, string>
  isAdmin: boolean
}) {
  const { t, i18n } = useTranslation()
  const formatBytes = useFormatBytes()
  const { integer } = useFormatters()
  if (storage === undefined || storage.repositories.length === 0) {
    return (
      <section aria-label={t('destinations.storage.title')} className="border-t pt-3">
        <p className="text-muted-foreground text-xs">{t('destinations.storage.noRepository')}</p>
      </section>
    )
  }

  const now = new Date()
  const hasQuota = storage.quotaTotalBytes !== null && storage.quotaUsedBytes !== null
  return (
    <section
      aria-label={t('destinations.storage.title')}
      data-testid="destination-storage"
      className="flex flex-col gap-3 border-t pt-3"
    >
      <h3 className="text-sm font-semibold">{t('destinations.storage.title')}</h3>
      {storage.collectedAt === null ? (
        <p className="text-muted-foreground text-xs">{t('destinations.storage.notMeasured')}</p>
      ) : (
        <>
          <div className="flex items-center gap-4">
            {hasQuota && (
              <div className="relative grid place-items-center">
                <RingProgress
                  ratio={(storage.usedPercent ?? 0) / 100}
                  tone={storage.warning ? 'warning' : 'accent'}
                />
                <span className="absolute text-sm font-semibold tabular-nums" data-testid="storage-percent">
                  {t('units.percent', { value: integer(storage.usedPercent ?? 0) })}
                </span>
              </div>
            )}
            <dl className="grid min-w-0 grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-xs">
              <dt className="text-muted-foreground">{t('destinations.storage.backups')}</dt>
              <dd className="font-mono" data-testid="storage-backups">
                {formatBytes(storage.storedBytes)}
              </dd>
              <dt className="text-muted-foreground">{t('destinations.storage.account')}</dt>
              <dd className="font-mono" data-testid="storage-account">
                {hasQuota
                  ? t('destinations.storage.ofTotal', {
                      used: formatBytes(storage.quotaUsedBytes ?? 0),
                      total: formatBytes(storage.quotaTotalBytes ?? 0),
                    })
                  : t('destinations.storage.quotaUnknown')}
              </dd>
              {storage.quotaFreeBytes !== null && (
                <>
                  <dt className="text-muted-foreground">{t('destinations.storage.free')}</dt>
                  <dd className="font-mono">{formatBytes(storage.quotaFreeBytes)}</dd>
                </>
              )}
              {storage.quotaTrashedBytes !== null && storage.quotaTrashedBytes > 0 && (
                <>
                  <dt className="text-muted-foreground">{t('destinations.storage.trashed')}</dt>
                  <dd className="font-mono">{formatBytes(storage.quotaTrashedBytes)}</dd>
                </>
              )}
            </dl>
          </div>
          {storage.warning && (
            <p role="alert" className="text-warning flex items-start gap-1.5 text-xs font-semibold">
              <AlertTriangle aria-hidden className="mt-px size-3.5 shrink-0" />
              {t('destinations.storage.warning', { percent: warningPercent })}
            </p>
          )}
          {hasQuota && (
            <p className="text-muted-foreground text-xs">{t('destinations.storage.accountHint')}</p>
          )}
          <p className="text-muted-foreground text-xs">
            {t('destinations.storage.measured', {
              when: formatRelative(new Date(storage.collectedAt), now, i18n.language),
            })}
          </p>
          {storage.trend.length > 1 && <TrendChart points={storage.trend} />}
        </>
      )}
      <ul className="flex flex-col gap-2">
        {storage.repositories.map((repository) => (
          <RepositoryLine
            key={repository.repositoryId}
            repository={repository}
            agentName={agentNames.get(repository.agentId) ?? repository.agentId}
            isAdmin={isAdmin}
          />
        ))}
      </ul>
    </section>
  )
}

function TrendChart({ points }: { points: StoragePoint[] }) {
  const { t, i18n } = useTranslation()
  const formatBytes = useFormatBytes()
  const reduced = useReducedMotion() ?? false
  const day = (value: string) =>
    new Date(`${value}T00:00:00Z`).toLocaleDateString(i18n.language, {
      day: 'numeric',
      month: 'short',
      timeZone: 'UTC',
    })
  return (
    <figure aria-label={t('destinations.storage.trend')} data-testid="storage-trend" className="h-28">
      <ResponsiveContainer width="100%" height="100%">
        <AreaChart data={points} margin={{ top: 4, right: 4, bottom: 0, left: 0 }}>
          <defs>
            <linearGradient id="storage-fill" x1="0" y1="0" x2="0" y2="1">
              <stop offset="0%" stopColor="var(--accent)" stopOpacity={0.35} />
              <stop offset="100%" stopColor="var(--accent)" stopOpacity={0} />
            </linearGradient>
          </defs>
          <XAxis
            dataKey="day"
            tickFormatter={day}
            tick={{ fill: 'var(--muted)', fontSize: 11 }}
            axisLine={false}
            tickLine={false}
            minTickGap={24}
          />
          <YAxis hide domain={[0, 'auto']} />
          <Tooltip
            cursor={{ stroke: 'var(--border)' }}
            contentStyle={{
              background: 'var(--ink)',
              color: 'var(--ink-fg)',
              border: 'none',
              borderRadius: 12,
              fontSize: 12,
            }}
            labelStyle={{ color: 'var(--ink-fg)' }}
            itemStyle={{ color: 'var(--ink-fg)' }}
            labelFormatter={(label) => (typeof label === 'string' ? day(label) : '')}
            formatter={(value) => [formatBytes(Number(value)), t('destinations.storage.backups')]}
          />
          <Area
            type="monotone"
            dataKey="storedBytes"
            stroke="var(--accent)"
            strokeWidth={2}
            fill="url(#storage-fill)"
            isAnimationActive={!reduced}
          />
        </AreaChart>
      </ResponsiveContainer>
    </figure>
  )
}

const lineButtonClass =
  'rounded-pill hover:bg-surface inline-flex items-center gap-1 px-2 py-1 font-semibold disabled:opacity-50'

function RepositoryLine({
  repository,
  agentName,
  isAdmin,
}: {
  repository: RepositoryStorage
  agentName: string
  isAdmin: boolean
}) {
  const { t } = useTranslation()
  const formatBytes = useFormatBytes()
  const { integer } = useFormatters()
  const refresh = useRefreshStorage()
  const [asked, setAsked] = useState(false)
  const [revealing, setRevealing] = useState(false)
  const error = refresh.error
  const code =
    error instanceof ApiError
      ? (refreshErrorCodes.find((known) => known === error.code) ?? 'unknown')
      : error === null
        ? null
        : 'unknown'
  return (
    <li
      className="bg-surface-2 flex flex-col gap-1 rounded-xl px-3 py-2 text-xs"
      data-testid="storage-repository"
    >
      <div className="flex flex-wrap items-center justify-between gap-2">
        <span className="min-w-0 truncate font-semibold">{agentName}</span>
        {isAdmin && (
          <div className="flex flex-wrap items-center gap-1">
            <button
              type="button"
              className={lineButtonClass}
              aria-label={t('destinations.reveal.openFor', { agent: agentName })}
              onClick={() => {
                setRevealing(true)
              }}
            >
              <Eye aria-hidden className="size-3.5" />
              {t('destinations.reveal.open')}
            </button>
            <button
              type="button"
              className={lineButtonClass}
              disabled={refresh.isPending || asked}
              aria-label={t('destinations.storage.refreshFor', { agent: agentName })}
              onClick={() => {
                refresh.mutate(repository.repositoryId, {
                  onSuccess: () => {
                    setAsked(true)
                  },
                })
              }}
            >
              <RefreshCw aria-hidden className={cn('size-3.5', refresh.isPending && 'animate-spin')} />
              {t('destinations.storage.refresh')}
            </button>
          </div>
        )}
      </div>
      <span className="text-muted-foreground font-mono break-all">{repository.path}</span>
      {repository.storedBytes === null ? (
        <span className="text-muted-foreground">{t('destinations.storage.notMeasured')}</span>
      ) : (
        <span>
          {t('destinations.storage.repository', {
            stored: formatBytes(repository.storedBytes),
            raw: formatBytes(repository.uncompressedBytes ?? 0),
            snapshots: integer(repository.snapshotCount ?? 0),
            count: repository.snapshotCount ?? 0,
          })}
        </span>
      )}
      {asked && (
        <span role="status" className="text-muted-foreground">
          {t('destinations.storage.requested')}
        </span>
      )}
      {code !== null && (
        <span role="alert" className="text-danger">
          {t(`destinations.storage.errors.${code}`)}
        </span>
      )}
      {revealing && (
        <RevealPasswordDialog
          repository={repository}
          agentName={agentName}
          onClose={() => {
            setRevealing(false)
          }}
        />
      )}
    </li>
  )
}
