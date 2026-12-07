import { useMemo } from 'react'
import { useTranslation } from 'react-i18next'
import { useSearchParams } from 'react-router'
import { ApiError } from '@/api/client'
import { auditActions, useAuditList, type AuditEntry, type AuditFilters } from '@/audit/auditApi'
import { StatusBadge } from '@/components/ui/status-badge'
import { cn } from '@/lib/utils'

const pageSize = 25
const columns = ['time', 'action', 'user', 'result', 'ip', 'details'] as const

const controlClass =
  'bg-surface text-foreground focus-visible:ring-ring rounded-xl border px-3 py-2 text-sm outline-none focus-visible:ring-2'

/** A calendar day typed in the filter, read in the browser's time zone. */
function startOfDay(day: string): Date | undefined {
  const date = new Date(`${day}T00:00:00`)
  return Number.isNaN(date.getTime()) ? undefined : date
}

/** Filters live in the URL: shareable, kept by the back button, and kept when the session expires (returnTo). */
function readFilters(params: URLSearchParams): { filters: AuditFilters; fromDay: string; toDay: string } {
  const page = Number.parseInt(params.get('page') ?? '1', 10)
  const action = params.get('action') ?? undefined
  const success = params.get('success')
  const fromDay = params.get('from') ?? ''
  const toDay = params.get('to') ?? ''
  const from = fromDay === '' ? undefined : startOfDay(fromDay)
  const to = toDay === '' ? undefined : startOfDay(toDay)
  // "To" is a day: the whole day counts, so the API's exclusive bound is the start of the next one.
  if (to !== undefined) to.setDate(to.getDate() + 1)
  return {
    filters: {
      page: Number.isFinite(page) && page > 0 ? page : 1,
      pageSize,
      action:
        action !== undefined && (auditActions as readonly string[]).includes(action) ? action : undefined,
      success: success === 'true' ? true : success === 'false' ? false : undefined,
      from: from?.toISOString(),
      to: to?.toISOString(),
    },
    fromDay,
    toDay,
  }
}

/** Audit log: paginated, newest first, with the filters the API supports (action, outcome, period). */
export function AuditPage() {
  const { t, i18n } = useTranslation()
  const [params, setParams] = useSearchParams()
  const { filters, fromDay, toDay } = readFilters(params)
  const query = useAuditList(filters)
  const dateTime = useMemo(
    () => new Intl.DateTimeFormat(i18n.language, { dateStyle: 'short', timeStyle: 'medium' }),
    [i18n.language],
  )

  function setFilter(name: 'action' | 'success' | 'from' | 'to', value: string) {
    setParams(
      (current) => {
        const next = new URLSearchParams(current)
        if (value === '') next.delete(name)
        else next.set(name, value)
        // A new filter starts again from the first page.
        next.delete('page')
        return next
      },
      { replace: true },
    )
  }

  function goTo(page: number) {
    setParams(
      (current) => {
        const next = new URLSearchParams(current)
        if (page <= 1) next.delete('page')
        else next.set('page', String(page))
        return next
      },
      { replace: true },
    )
  }

  const actionLabel = (action: string) => t(`audit.actions.${action}`, { defaultValue: action })

  let body
  if (query.isPending) {
    body = <p role="status">{t('audit.loading')}</p>
  } else if (query.isError) {
    const denied = query.error instanceof ApiError && query.error.status === 403
    body = (
      <p role="alert" className="text-danger text-sm">
        {t(denied ? 'audit.denied' : 'audit.failed')}
      </p>
    )
  } else {
    const { items, totalCount } = query.data
    const pages = Math.max(1, Math.ceil(totalCount / pageSize))
    body =
      items.length === 0 ? (
        <p className="text-muted-foreground text-sm">{t('audit.empty')}</p>
      ) : (
        <>
          <div className={cn('overflow-x-auto', query.isPlaceholderData && 'opacity-60')}>
            <table className="w-full text-left text-sm">
              <caption className="sr-only">{t('audit.title')}</caption>
              <thead className="text-muted-foreground text-xs">
                <tr>
                  {columns.map((column) => (
                    <th key={column} scope="col" className="px-3 py-2 font-medium whitespace-nowrap">
                      {t(`audit.columns.${column}`)}
                    </th>
                  ))}
                </tr>
              </thead>
              <tbody>
                {items.map((entry) => (
                  <Row key={entry.id} entry={entry} time={dateTime} actionLabel={actionLabel} />
                ))}
              </tbody>
            </table>
          </div>
          <nav
            aria-label={t('audit.pagination')}
            className="mt-4 flex flex-wrap items-center justify-between gap-3 text-sm"
          >
            <span data-testid="audit-total">{t('audit.total', { count: totalCount })}</span>
            <span className="flex items-center gap-2">
              <button
                type="button"
                disabled={filters.page <= 1}
                onClick={() => {
                  goTo(filters.page - 1)
                }}
                className="bg-surface-2 rounded-pill px-4 py-2 font-medium disabled:opacity-50"
              >
                {t('audit.previous')}
              </button>
              <span>{t('audit.page', { page: filters.page, pages })}</span>
              <button
                type="button"
                disabled={filters.page >= pages}
                onClick={() => {
                  goTo(filters.page + 1)
                }}
                className="bg-surface-2 rounded-pill px-4 py-2 font-medium disabled:opacity-50"
              >
                {t('audit.next')}
              </button>
            </span>
          </nav>
        </>
      )
  }

  return (
    <main className="flex flex-col gap-4">
      <h1 className="text-2xl font-bold tracking-tight">{t('audit.title')}</h1>
      <form
        aria-label={t('audit.filters.label')}
        className="flex flex-wrap items-end gap-3"
        onSubmit={(event) => {
          event.preventDefault()
        }}
      >
        <label className="flex flex-col gap-1 text-xs">
          {t('audit.filters.action')}
          <select
            className={controlClass}
            value={filters.action ?? ''}
            onChange={(event) => {
              setFilter('action', event.target.value)
            }}
          >
            <option value="">{t('audit.filters.allActions')}</option>
            {auditActions.map((action) => (
              <option key={action} value={action}>
                {actionLabel(action)}
              </option>
            ))}
          </select>
        </label>
        <label className="flex flex-col gap-1 text-xs">
          {t('audit.filters.result')}
          <select
            className={controlClass}
            value={params.get('success') ?? ''}
            onChange={(event) => {
              setFilter('success', event.target.value)
            }}
          >
            <option value="">{t('audit.filters.allResults')}</option>
            <option value="true">{t('audit.result.success')}</option>
            <option value="false">{t('audit.result.failure')}</option>
          </select>
        </label>
        <label className="flex flex-col gap-1 text-xs">
          {t('audit.filters.from')}
          <input
            type="date"
            className={controlClass}
            value={fromDay}
            onChange={(event) => {
              setFilter('from', event.target.value)
            }}
          />
        </label>
        <label className="flex flex-col gap-1 text-xs">
          {t('audit.filters.to')}
          <input
            type="date"
            className={controlClass}
            value={toDay}
            onChange={(event) => {
              setFilter('to', event.target.value)
            }}
          />
        </label>
      </form>
      <section className="bg-card rounded-card shadow-card p-[22px]">{body}</section>
    </main>
  )
}

function Row({
  entry,
  time,
  actionLabel,
}: {
  entry: AuditEntry
  time: Intl.DateTimeFormat
  actionLabel: (action: string) => string
}) {
  const { t } = useTranslation()
  const details = Object.entries(entry.details)
  return (
    <tr className="border-t align-top">
      <td className="px-3 py-2 whitespace-nowrap">
        <time dateTime={entry.timestamp}>{time.format(new Date(entry.timestamp))}</time>
      </td>
      <td className="px-3 py-2">{actionLabel(entry.action)}</td>
      <td className="px-3 py-2">{entry.userName ?? entry.target ?? t('audit.noUser')}</td>
      <td className="px-3 py-2">
        <StatusBadge status={entry.success ? 'success' : 'failure'}>
          {t(entry.success ? 'audit.result.success' : 'audit.result.failure')}
        </StatusBadge>
      </td>
      <td className="px-3 py-2 font-mono text-xs whitespace-nowrap">{entry.sourceIp ?? ''}</td>
      <td className="px-3 py-2 font-mono text-xs">
        {details.map(([key, value]) => (
          <div key={key}>{`${key}: ${value}`}</div>
        ))}
      </td>
    </tr>
  )
}
