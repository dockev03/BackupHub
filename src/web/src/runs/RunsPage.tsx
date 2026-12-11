import { History, Square } from 'lucide-react'
import { useMemo, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useSearchParams } from 'react-router'
import { ApiError } from '@/api/client'
import { useAgents } from '@/agents/agentsApi'
import { controlClass, secondaryButtonClass } from '@/agents/controls'
import { useMe } from '@/auth/session'
import { Card } from '@/components/ui/card'
import { useJobs } from '@/jobs/jobsApi'
import { useFormatBytes } from '@/lib/format'
import { formatRelative } from '@/lib/relativeTime'
import { cn } from '@/lib/utils'
import { formatDuration } from './duration'
import { RunDetailDialog } from './RunDetailDialog'
import { RunProgressBar } from './RunProgressBar'
import { RunStatusBadge } from './RunStatusBadge'
import { useCancelRun, useRuns, type JobRun } from './runsApi'

const cancelCodes = ['run_not_running', 'agent_offline', 'agent_error'] as const

function cancelErrorKey(error: unknown): (typeof cancelCodes)[number] | 'timeout' | 'generic' {
  if (error instanceof ApiError) {
    const code = cancelCodes.find((c) => c === error.code)
    if (code !== undefined) return code
    if (error.status === 504) return 'timeout'
  }
  return 'generic'
}

/** Pages > Executions (docs/UI.md): the history of runs, latest first, filtered by job and agent, with live progress. */
export function RunsPage() {
  const { t, i18n } = useTranslation()
  const isAdmin = useMe().data?.roles.includes('Admin') ?? false
  const [params, setParams] = useSearchParams()
  const jobId = params.get('job') ?? undefined
  const agentId = params.get('agent') ?? undefined
  const runs = useRuns({ jobId, agentId })
  const jobs = useJobs()
  const agents = useAgents({})
  const bytes = useFormatBytes()
  const cancel = useCancelRun()
  const [cancelling, setCancelling] = useState<string | null>(null)
  const [cancelFailure, setCancelFailure] = useState<{
    run: string
    key: ReturnType<typeof cancelErrorKey>
  } | null>(null)
  const [selected, setSelected] = useState<string | null>(params.get('run'))

  const jobName = useMemo(() => new Map((jobs.data ?? []).map((j) => [j.id, j.name])), [jobs.data])
  const agentName = useMemo(() => new Map((agents.data ?? []).map((a) => [a.id, a.name])), [agents.data])
  const items = useMemo(() => runs.data?.pages.flatMap((p) => p.items) ?? [], [runs.data])
  const detail = selected === null ? undefined : items.find((r) => r.id === selected)

  function setFilter(key: 'job' | 'agent', value: string) {
    setParams(
      (current) => {
        const next = new URLSearchParams(current)
        if (value === '') next.delete(key)
        else next.set(key, value)
        return next
      },
      { replace: true },
    )
  }

  function startCancel(run: JobRun) {
    setCancelFailure(null)
    setCancelling(run.id)
    cancel.mutate(run.id, {
      onError: (error) => {
        setCancelFailure({ run: run.id, key: cancelErrorKey(error) })
      },
      onSettled: () => {
        setCancelling(null)
      },
    })
  }

  const now = new Date()
  const dateTime = new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium', timeStyle: 'short' })

  let body
  if (runs.isPending) {
    body = <p role="status">{t('runs.loading')}</p>
  } else if (runs.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('runs.failed')}
      </p>
    )
  } else if (items.length === 0) {
    body = (
      <Card className="flex flex-col items-start gap-3">
        <History aria-hidden className="text-muted-foreground size-6" />
        <p className="text-muted-foreground text-sm">
          {t(jobId !== undefined || agentId !== undefined ? 'runs.emptyFiltered' : 'runs.empty')}
        </p>
      </Card>
    )
  } else {
    body = (
      <Card className="flex flex-col gap-3 overflow-x-auto">
        <table className="w-full min-w-[720px] text-left text-sm">
          <thead>
            <tr className="text-muted-foreground text-xs">
              <th className="py-2 pr-3 font-medium">{t('runs.columns.job')}</th>
              <th className="py-2 pr-3 font-medium">{t('runs.columns.agent')}</th>
              <th className="py-2 pr-3 font-medium">{t('runs.columns.status')}</th>
              <th className="py-2 pr-3 font-medium">{t('runs.columns.started')}</th>
              <th className="py-2 pr-3 font-medium">{t('runs.columns.duration')}</th>
              <th className="py-2 pr-3 font-medium">{t('runs.columns.added')}</th>
              <th className="py-2 font-medium">
                <span className="sr-only">{t('runs.columns.actions')}</span>
              </th>
            </tr>
          </thead>
          <tbody>
            {items.map((run) => {
              const failure = cancelFailure?.run === run.id ? cancelFailure.key : null
              return (
                <tr
                  key={run.id}
                  data-testid="run-row"
                  className="hover:bg-surface-2 border-t align-top transition-colors"
                >
                  <td className="py-3 pr-3 font-medium">
                    <button
                      type="button"
                      className="text-left font-semibold hover:underline"
                      onClick={() => {
                        setSelected(run.id)
                      }}
                    >
                      {jobName.get(run.jobId) ?? t('runs.deletedJob')}
                    </button>
                  </td>
                  <td className="py-3 pr-3">{agentName.get(run.agentId) ?? t('runs.unknownAgent')}</td>
                  <td className="py-3 pr-3">
                    <div className="flex flex-col gap-1.5">
                      <RunStatusBadge status={run.status} />
                      {run.status === 'Running' && <RunProgressBar runId={run.id} />}
                      {failure !== null && (
                        <p role="alert" className="text-danger text-xs">
                          {t(`runs.cancel.errors.${failure}`)}
                        </p>
                      )}
                    </div>
                  </td>
                  <td className="py-3 pr-3" title={dateTime.format(new Date(run.startedAt))}>
                    {formatRelative(new Date(run.startedAt), now, i18n.language)}
                  </td>
                  <td className="py-3 pr-3 font-mono text-xs">
                    {run.durationMs === null ? t('common.none') : formatDuration(run.durationMs)}
                  </td>
                  <td className="py-3 pr-3 font-mono text-xs">
                    {run.dataAddedBytes === null ? t('common.none') : bytes(run.dataAddedBytes)}
                  </td>
                  <td className="py-3 text-right">
                    {isAdmin && run.status === 'Running' && (
                      <button
                        type="button"
                        className={cn(
                          'rounded-pill hover:bg-surface-2 text-danger inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold transition-colors disabled:opacity-50',
                        )}
                        disabled={cancelling === run.id}
                        aria-label={t('runs.cancel.for', {
                          name: jobName.get(run.jobId) ?? t('runs.deletedJob'),
                        })}
                        onClick={() => {
                          startCancel(run)
                        }}
                      >
                        <Square aria-hidden className="size-3.5" />
                        {t('runs.cancel.action')}
                      </button>
                    )}
                  </td>
                </tr>
              )
            })}
          </tbody>
        </table>
        {runs.hasNextPage && (
          <div>
            <button
              type="button"
              className={secondaryButtonClass}
              disabled={runs.isFetchingNextPage}
              onClick={() => {
                void runs.fetchNextPage()
              }}
            >
              {t('runs.loadMore')}
            </button>
          </div>
        )}
      </Card>
    )
  }

  return (
    <main className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-2xl font-bold tracking-tight">{t('runs.title')}</h1>
        <div className="flex flex-wrap gap-2">
          <select
            aria-label={t('runs.filters.job')}
            className={controlClass}
            value={jobId ?? ''}
            onChange={(event) => {
              setFilter('job', event.target.value)
            }}
          >
            <option value="">{t('runs.filters.allJobs')}</option>
            {(jobs.data ?? []).map((j) => (
              <option key={j.id} value={j.id}>
                {j.name}
              </option>
            ))}
          </select>
          <select
            aria-label={t('runs.filters.agent')}
            className={controlClass}
            value={agentId ?? ''}
            onChange={(event) => {
              setFilter('agent', event.target.value)
            }}
          >
            <option value="">{t('runs.filters.allAgents')}</option>
            {(agents.data ?? []).map((a) => (
              <option key={a.id} value={a.id}>
                {a.name}
              </option>
            ))}
          </select>
        </div>
      </div>
      {body}
      {detail !== undefined && (
        <RunDetailDialog
          run={detail}
          jobName={jobName.get(detail.jobId) ?? t('runs.deletedJob')}
          agentName={agentName.get(detail.agentId) ?? t('runs.unknownAgent')}
          onClose={() => {
            setSelected(null)
          }}
        />
      )}
    </main>
  )
}
