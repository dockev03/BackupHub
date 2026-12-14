import { Pencil, Play, Plus, Trash2, Briefcase, FileStack } from 'lucide-react'
import { useMemo, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, useSearchParams } from 'react-router'
import { ApiError } from '@/api/client'
import { useAgents } from '@/agents/agentsApi'
import { dangerButtonClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { useMe } from '@/auth/session'
import { Card } from '@/components/ui/card'
import { Dialog } from '@/components/ui/dialog'
import { useDatabaseInstances } from '@/databases/databasesApi'
import { useDestinations } from '@/destinations/destinationsApi'
import { cn } from '@/lib/utils'
import { RunProgressBar } from '@/runs/RunProgressBar'
import { RunStatusBadge } from '@/runs/RunStatusBadge'
import { useRuns, type JobRun } from '@/runs/runsApi'
import { bandwidthSummary } from './bandwidthLabel'
import { formatInZone } from './schedule'
import { retentionSummary, scheduleSummary } from './scheduleLabel'
import { JobEditor, type JobPrefill } from './JobEditor'
import { sourcePaths, useDeleteJob, useJobs, useRunJob, type BackupJob, type NewRepository } from './jobsApi'
import { RepositoryPasswordDialog } from './RepositoryPasswordDialog'
import { TemplatePickerDialog } from '@/templates/TemplatePickerDialog'

const iconButtonClass =
  'rounded-pill hover:bg-surface-2 text-foreground inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold transition-colors disabled:opacity-50'

/** Answers of `POST /jobs/{id}/run` the page explains; any other gets the generic text. */
const runCodes = ['job_disabled', 'run_in_progress', 'agent_offline', 'agent_error'] as const

function runErrorKey(error: unknown): (typeof runCodes)[number] | 'timeout' | 'generic' {
  if (error instanceof ApiError) {
    const code = runCodes.find((c) => c === error.code)
    if (code !== undefined) return code
    if (error.status === 504) return 'timeout'
  }
  return 'generic'
}

/** Query parameters the agent's file browser uses to open the editor with a selection: `?new=1&agent=<id>&source=...`. */
export const newJobParam = 'new'

/** Pages > Jobs (docs/UI.md): the backup jobs, their upload limit and last run, with run now, edit and delete. */
export function JobsPage() {
  const { t, i18n } = useTranslation()
  const isAdmin = useMe().data?.roles.includes('Admin') ?? false
  const jobs = useJobs()
  const agents = useAgents({})
  const destinations = useDestinations()
  const instances = useDatabaseInstances()
  const runs = useRuns({}, 200)
  const [params, setParams] = useSearchParams()
  const [editing, setEditing] = useState<BackupJob | 'new' | null>(() =>
    params.get(newJobParam) === null ? null : 'new',
  )
  const [prefill] = useState<JobPrefill>(() => {
    const agentId = params.get('agent')
    const sources = params.getAll('source')
    return {
      ...(agentId === null ? {} : { agentId }),
      sources,
      databases: params.getAll('database'),
      compose: params.getAll('compose'),
    }
  })
  const [deleting, setDeleting] = useState<BackupJob | null>(null)
  const [fromTemplate, setFromTemplate] = useState(false)
  const [revealed, setRevealed] = useState<NewRepository | null>(null)
  const run = useRunJob()
  const [runningJob, setRunningJob] = useState<string | null>(null)
  const [runFailure, setRunFailure] = useState<{ job: string; key: ReturnType<typeof runErrorKey> } | null>(
    null,
  )

  const agentName = useMemo(() => new Map((agents.data ?? []).map((a) => [a.id, a.name])), [agents.data])
  const instanceName = useMemo(
    () => new Map((instances.data ?? []).map((i) => [i.id, i.name])),
    [instances.data],
  )
  const destinationName = useMemo(
    () => new Map((destinations.data ?? []).map((d) => [d.id, d.name])),
    [destinations.data],
  )
  // Latest run of each job (the list is latest first).
  const lastRun = useMemo(() => {
    const byJob = new Map<string, JobRun>()
    for (const item of runs.data?.pages.flatMap((p) => p.items) ?? []) {
      if (!byJob.has(item.jobId)) byJob.set(item.jobId, item)
    }
    return byJob
  }, [runs.data])

  function closeEditor() {
    setEditing(null)
    if (params.has(newJobParam)) {
      setParams(
        (current) => {
          const next = new URLSearchParams(current)
          for (const key of [newJobParam, 'agent', 'source', 'database', 'compose']) next.delete(key)
          return next
        },
        { replace: true },
      )
    }
  }

  function startRun(job: BackupJob) {
    setRunFailure(null)
    setRunningJob(job.id)
    run.mutate(job.id, {
      onError: (error) => {
        setRunFailure({ job: job.id, key: runErrorKey(error) })
      },
      onSettled: () => {
        setRunningJob(null)
      },
    })
  }

  let body
  if (jobs.isPending) {
    body = <p role="status">{t('jobs.loading')}</p>
  } else if (jobs.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('jobs.failed')}
      </p>
    )
  } else if (jobs.data.length === 0) {
    body = (
      <Card className="flex flex-col items-start gap-3">
        <Briefcase aria-hidden className="text-muted-foreground size-6" />
        <p className="text-muted-foreground text-sm">{t('jobs.empty')}</p>
        {isAdmin && (
          <button
            type="button"
            className={primaryButtonClass}
            onClick={() => {
              setEditing('new')
            }}
          >
            {t('jobs.add')}
          </button>
        )}
      </Card>
    )
  } else {
    body = (
      <ul className="flex flex-col gap-3">
        {jobs.data.map((job, index) => {
          const last = lastRun.get(job.id)
          const failure = runFailure?.job === job.id ? runFailure.key : null
          return (
            <li key={job.id}>
              <Card index={index} className="flex flex-col gap-3" data-testid="job-card">
                <div className="flex flex-wrap items-start justify-between gap-3">
                  <div className="min-w-0">
                    <h2 className="truncate text-base font-semibold tracking-[-0.01em]">
                      <Link to={`/jobs/${job.id}`} className="hover:text-accent">
                        {job.name}
                      </Link>
                    </h2>
                    <p className="text-muted-foreground text-xs">
                      {agentName.get(job.agentId) ?? t('jobs.unknownAgent')}
                      {' → '}
                      {destinationName.get(job.destinationId) ?? t('jobs.unknownDestination')}
                    </p>
                  </div>
                  <div className="flex flex-wrap items-center gap-2">
                    {!job.enabled && (
                      <span
                        data-status="disabled"
                        className="bg-surface-2 text-muted-foreground rounded-pill px-2.5 py-1 text-xs font-semibold"
                      >
                        {t('jobs.disabled')}
                      </span>
                    )}
                    {last !== undefined ? (
                      <RunStatusBadge status={last.status} />
                    ) : (
                      <span className="text-muted-foreground text-xs">{t('jobs.neverRun')}</span>
                    )}
                  </div>
                </div>
                <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-xs">
                  <dt className="text-muted-foreground">{t('jobs.fields.sources')}</dt>
                  <dd className="font-mono break-all">{sourcePaths(job.sources).join('  ')}</dd>
                  {job.sources.some((s) => s.type === 'database') && (
                    <>
                      <dt className="text-muted-foreground">{t('jobs.fields.databases')}</dt>
                      <dd data-testid="job-databases" className="font-mono break-all">
                        {job.sources
                          .flatMap((s) =>
                            s.type === 'database'
                              ? [
                                  `${instanceName.get(s.instanceId) ?? t('jobs.unknownInstance')} : ${
                                    s.databases.length === 0
                                      ? t('jobs.typed.allDatabases')
                                      : s.databases.join(', ')
                                  }`,
                                ]
                              : [],
                          )
                          .join('  ')}
                      </dd>
                    </>
                  )}
                  {job.sources.some((s) => s.type === 'compose') && (
                    <>
                      <dt className="text-muted-foreground">{t('jobs.fields.compose')}</dt>
                      <dd data-testid="job-compose" className="font-mono break-all">
                        {job.sources.flatMap((s) => (s.type === 'compose' ? [s.project] : [])).join('  ')}
                      </dd>
                    </>
                  )}
                  {job.dockerConsistency !== null && job.dockerConsistency !== undefined && (
                    <>
                      <dt className="text-muted-foreground">{t('jobs.fields.consistency')}</dt>
                      <dd data-testid="job-consistency">
                        {t('jobs.typed.consistencySummary', {
                          project: job.dockerConsistency.project,
                          seconds: job.dockerConsistency.maxStopSeconds,
                        })}
                      </dd>
                    </>
                  )}
                  <dt className="text-muted-foreground">{t('jobs.fields.schedule')}</dt>
                  <dd data-testid="job-schedule">{scheduleSummary(t, job.schedule)}</dd>
                  {job.nextRunAt !== null && job.schedule !== null && (
                    <>
                      <dt className="text-muted-foreground">{t('jobs.fields.nextRun')}</dt>
                      <dd data-testid="job-next-run">
                        <time dateTime={job.nextRunAt}>
                          {formatInZone(job.nextRunAt, job.schedule.timeZone, i18n.language)}
                        </time>
                      </dd>
                    </>
                  )}
                  <dt className="text-muted-foreground">{t('jobs.fields.retention')}</dt>
                  <dd data-testid="job-retention">{retentionSummary(t, job.retention)}</dd>
                  <dt className="text-muted-foreground">{t('jobs.fields.bandwidth')}</dt>
                  <dd data-testid="job-bandwidth">{bandwidthSummary(t, job.bandwidth)}</dd>
                  {(job.hooks.preHook !== null || job.hooks.postHook !== null) && (
                    <>
                      <dt className="text-muted-foreground">{t('jobs.hooks.title')}</dt>
                      <dd data-testid="job-hooks" className="font-mono">
                        {[job.hooks.preHook, job.hooks.postHook].filter((h) => h !== null).join(' → ')}
                      </dd>
                    </>
                  )}
                </dl>
                {last?.status === 'Running' && <RunProgressBar runId={last.id} />}
                {failure !== null && (
                  <p role="alert" className="text-danger text-xs">
                    {t(`jobs.run.errors.${failure}`)}
                  </p>
                )}
                {isAdmin && (
                  <div className={cn('mt-auto flex flex-wrap gap-1 border-t pt-3')}>
                    <button
                      type="button"
                      className={iconButtonClass}
                      disabled={!job.enabled || runningJob === job.id || last?.status === 'Running'}
                      aria-label={t('jobs.actions.runFor', { name: job.name })}
                      onClick={() => {
                        startRun(job)
                      }}
                    >
                      <Play aria-hidden className="size-3.5" />
                      {t('jobs.actions.run')}
                    </button>
                    <button
                      type="button"
                      className={iconButtonClass}
                      aria-label={t('jobs.actions.editFor', { name: job.name })}
                      onClick={() => {
                        setEditing(job)
                      }}
                    >
                      <Pencil aria-hidden className="size-3.5" />
                      {t('jobs.actions.edit')}
                    </button>
                    <button
                      type="button"
                      className={cn(iconButtonClass, 'text-danger')}
                      aria-label={t('jobs.actions.deleteFor', { name: job.name })}
                      onClick={() => {
                        setDeleting(job)
                      }}
                    >
                      <Trash2 aria-hidden className="size-3.5" />
                      {t('jobs.actions.delete')}
                    </button>
                  </div>
                )}
              </Card>
            </li>
          )
        })}
      </ul>
    )
  }

  return (
    <main className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-2xl font-bold tracking-tight">{t('jobs.title')}</h1>
        {isAdmin && (
          <div className="flex flex-wrap gap-2">
            <button
              type="button"
              className={secondaryButtonClass}
              onClick={() => {
                setFromTemplate(true)
              }}
            >
              <FileStack aria-hidden className="mr-1 inline size-4 align-text-bottom" />
              {t('jobs.fromTemplate')}
            </button>
            <button
              type="button"
              className={primaryButtonClass}
              onClick={() => {
                setEditing('new')
              }}
            >
              <Plus aria-hidden className="mr-1 inline size-4 align-text-bottom" />
              {t('jobs.add')}
            </button>
          </div>
        )}
      </div>
      {body}
      {fromTemplate && (
        <TemplatePickerDialog
          onClose={() => {
            setFromTemplate(false)
          }}
        />
      )}
      {editing !== null && (
        <JobEditor
          {...(editing === 'new' ? { prefill } : { job: editing })}
          onClose={closeEditor}
          onCreated={(created) => {
            closeEditor()
            if (created.repository !== null) setRevealed(created.repository)
          }}
        />
      )}
      {deleting !== null && (
        <DeleteJobDialog
          job={deleting}
          onClose={() => {
            setDeleting(null)
          }}
        />
      )}
      {revealed !== null && (
        <RepositoryPasswordDialog
          repository={revealed}
          onClose={() => {
            setRevealed(null)
          }}
        />
      )}
    </main>
  )
}

function DeleteJobDialog({ job, onClose }: { job: BackupJob; onClose: () => void }) {
  const { t } = useTranslation()
  const remove = useDeleteJob()
  return (
    <Dialog title={t('jobs.delete.title', { name: job.name })} onClose={onClose} busy={remove.isPending}>
      <div className="flex flex-col gap-4">
        <p className="text-sm">{t('jobs.delete.body')}</p>
        {remove.isError && (
          <p role="alert" className="text-danger text-sm">
            {t('jobs.delete.failed')}
          </p>
        )}
        <div className="flex flex-wrap gap-2">
          <button
            type="button"
            className={dangerButtonClass}
            disabled={remove.isPending}
            onClick={() => {
              remove.mutate(job.id, { onSuccess: onClose })
            }}
          >
            {t('jobs.delete.confirm')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={remove.isPending}
            onClick={onClose}
          >
            {t('jobs.cancel')}
          </button>
        </div>
      </div>
    </Dialog>
  )
}
