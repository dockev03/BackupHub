import { AlertTriangle } from 'lucide-react'
import { useId, useMemo, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { dangerButtonClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { useFormatBytes } from '@/lib/format'
import { formatDuration } from '@/runs/duration'
import { useJobs } from '@/jobs/jobsApi'
import { Field, FormMessage, inputClass } from '@/pages/auth/fields'
import {
  isActive,
  useCancelRestore,
  useDatabaseRestore,
  useRestoreDatabase,
  type DatabaseInstance,
  type RestoreRequest,
} from './databasesApi'
import { canRestore, databaseNamePattern, defaultRestoreName } from './engines'
import { ManualRestore } from './ManualRestore'
import { RestoreStatusBadge } from './RestoreStatusBadge'
import { failureOf as snapshotFailureOf, useSnapshots } from '@/snapshots/snapshotsApi'

const knownCodes = [
  'database_not_backed_up',
  'restore_target_not_found',
  'restore_engine_mismatch',
  'restore_not_supported',
  'overwrite_required',
  'agent_revoked',
  'run_in_progress',
  'agent_too_old',
  'invalid_code',
  'locked_out',
  'agent_offline',
  'agent_timeout',
  'agent_error',
] as const

type Failure = (typeof knownCodes)[number] | 'invalid' | 'generic'

function failureOf(error: unknown): Failure | null {
  if (error === null || error === undefined) return null
  if (error instanceof ApiError) {
    const code = knownCodes.find((c) => c === error.code)
    if (code !== undefined) return code
    if (error.status === 400) return 'invalid'
  }
  return 'generic'
}

const snapshotPattern = /^[0-9a-f]{8,64}$/

/** What the TOTP field accepts: six digits, spaces and dashes ignored (the server strips them too). */
const codeOf = (typed: string) => typed.replaceAll(/[\s-]/g, '')

/**
 * Restores a database from a snapshot (F22). By default into a NEW database (`<base>_restore_<date>`) of the same
 * instance or of another instance of the same agent and engine. Over an existing database only on explicit
 * confirmation: its name typed again and the current TOTP code (the server checks both, audits, and counts a wrong
 * code like a failed sign-in). Redis and SQLite are restored by hand: the manual procedure replaces the form.
 */
export function RestoreDialog({
  source,
  instances,
  onClose,
}: {
  source: DatabaseInstance
  /** Every instance of the tenant: the targets are those of the source's agent and engine. */
  instances: readonly DatabaseInstance[]
  onClose: () => void
}) {
  const { t, i18n } = useTranslation()
  const ids = {
    job: useId(),
    database: useId(),
    snapshot: useId(),
    target: useId(),
    targetDatabase: useId(),
    confirm: useId(),
    code: useId(),
  }
  const formatBytes = useFormatBytes()
  const jobs = useJobs()
  const restore = useRestoreDatabase(source.id)
  const cancel = useCancelRestore()
  const [restoreId, setRestoreId] = useState<string | null>(null)
  const tracked = useDatabaseRestore(restoreId)

  // The jobs that back up databases of this instance.
  const candidates = useMemo(
    () =>
      (jobs.data ?? []).filter(
        (job) =>
          job.agentId === source.agentId &&
          job.sources.some((s) => s.type === 'database' && s.instanceId === source.id),
      ),
    [jobs.data, source.agentId, source.id],
  )
  const [jobId, setJobId] = useState('')
  const [database, setDatabase] = useState('')
  const [advanced, setAdvanced] = useState(false)
  const [snapshot, setSnapshot] = useState('')
  const [targetInstanceId, setTargetInstanceId] = useState(source.id)
  const [overwrite, setOverwrite] = useState(false)
  const [targetDatabase, setTargetDatabase] = useState('')
  const [confirmDatabase, setConfirmDatabase] = useState('')
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)

  const targets = instances.filter((i) => i.agentId === source.agentId && i.engine === source.engine)
  const job = candidates.find((j) => j.id === (jobId === '' ? candidates[0]?.id : jobId))
  const listed = useMemo(() => {
    const names = new Set<string>()
    for (const s of job?.sources ?? []) {
      if (s.type === 'database' && s.instanceId === source.id) for (const name of s.databases) names.add(name)
    }
    return [...names]
  }, [job, source.id])
  const databaseName =
    listed.length > 0 ? (listed.includes(database) ? database : (listed[0] ?? '')) : database
  const proposed = databaseName === '' ? '' : defaultRestoreName(databaseName)
  // F24: the snapshots of this database in the job's repository, read through the agent when asked for.
  const snapshots = useSnapshots(
    job?.id,
    { kind: 'database', instanceId: source.id, database: databaseName },
    advanced && databaseNamePattern.test(databaseName),
  )
  const snapshotTime = useMemo(
    () => new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium', timeStyle: 'short' }),
    [i18n.language],
  )

  const issues = {
    job: job === undefined,
    database: !databaseNamePattern.test(databaseName),
    snapshot: advanced && snapshot !== '' && !snapshotPattern.test(snapshot),
    targetDatabase:
      (overwrite && !databaseNamePattern.test(targetDatabase)) ||
      (!overwrite && targetDatabase !== '' && !databaseNamePattern.test(targetDatabase)),
    confirm: overwrite && confirmDatabase !== targetDatabase,
    code: overwrite && !/^\d{6}$/.test(codeOf(code)),
  }
  const invalid = Object.values(issues).some(Boolean)
  const failure = failureOf(restore.error)
  const manual = failure === 'restore_not_supported' || !canRestore(source.engine)

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (invalid || job === undefined) return
    const request: RestoreRequest = {
      jobId: job.id,
      database: databaseName,
      ...(advanced && snapshot !== '' ? { snapshot } : {}),
      ...(targetInstanceId !== source.id ? { targetInstanceId } : {}),
      ...(targetDatabase !== '' ? { targetDatabase } : {}),
      ...(overwrite ? { overwrite: true, confirmDatabase, code: codeOf(code) } : {}),
    }
    restore.mutate(request, {
      onSuccess: (created) => {
        setRestoreId(created.id)
      },
      // A wrong code must be typed again: never kept for the next try.
      onError: () => {
        setCode('')
      },
    })
  }

  const shown = (key: keyof typeof issues) =>
    submitted &&
    issues[key] && (
      <p role="alert" className="text-danger mt-1 text-xs">
        {t(`databases.restore.errors.${key}`)}
      </p>
    )

  let body
  if (manual) {
    body = (
      <>
        <ManualRestore engine={source.engine === 'redis' ? 'redis' : 'sqlite'} instance={source.name} />
        <div>
          <button type="button" className={secondaryButtonClass} onClick={onClose}>
            {t('databases.restore.close')}
          </button>
        </div>
      </>
    )
  } else if (restoreId !== null) {
    const current = tracked.data
    const active = current === undefined || isActive(current.status)
    body = (
      <div className="flex flex-col gap-4" data-testid="restore-progress">
        <div className="flex flex-wrap items-center gap-3">
          {current !== undefined ? (
            <RestoreStatusBadge status={current.status} />
          ) : (
            <span role="status">{t('databases.loading')}</span>
          )}
          <span className="font-mono text-sm">
            {current?.database ?? databaseName} → {current?.targetDatabase ?? proposed}
          </span>
        </div>
        {current?.status === 'succeeded' && (
          <p role="status" className="text-sm">
            {t('databases.restore.done', {
              database: current.targetDatabase,
              size: current.bytesRestored === null ? t('common.none') : formatBytes(current.bytesRestored),
              duration: current.durationMs === null ? t('common.none') : formatDuration(current.durationMs),
            })}
          </p>
        )}
        {active && (
          <p role="status" className="text-muted-foreground text-sm">
            {t('databases.restore.inProgress')}
          </p>
        )}
        {current?.message != null && current.message !== '' && (
          <p
            role={current.status === 'failed' ? 'alert' : 'status'}
            className={
              current.status === 'failed'
                ? 'bg-danger-soft text-danger rounded-xl px-3 py-2 text-sm'
                : 'bg-surface-2 rounded-xl px-3 py-2 text-sm'
            }
          >
            {current.message}
          </p>
        )}
        {cancel.isError && <FormMessage tone="error">{t('databases.restore.cancelFailed')}</FormMessage>}
        <div className="flex flex-wrap gap-2">
          {active && current !== undefined && (
            <button
              type="button"
              className={secondaryButtonClass}
              disabled={cancel.isPending}
              onClick={() => {
                cancel.mutate(current.id)
              }}
            >
              {t('databases.restore.cancel')}
            </button>
          )}
          <button
            type="button"
            className={active ? secondaryButtonClass : primaryButtonClass}
            onClick={onClose}
          >
            {t('databases.restore.close')}
          </button>
        </div>
      </div>
    )
  } else {
    body = (
      <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
        <p className="text-muted-foreground text-sm">{t('databases.restore.intro', { name: source.name })}</p>
        {!jobs.isPending && candidates.length === 0 ? (
          <FormMessage tone="info">{t('databases.restore.noJob')}</FormMessage>
        ) : (
          <>
            <div className="grid gap-4 sm:grid-cols-2">
              <div className="flex flex-col gap-1.5">
                <label htmlFor={ids.job} className="text-sm font-medium">
                  {t('databases.restore.job')}
                </label>
                <select
                  id={ids.job}
                  className={inputClass}
                  value={job?.id ?? ''}
                  onChange={(event) => {
                    setJobId(event.target.value)
                    setSnapshot('')
                  }}
                >
                  {candidates.map((j) => (
                    <option key={j.id} value={j.id}>
                      {j.name}
                    </option>
                  ))}
                </select>
              </div>
              <div className="flex flex-col gap-1.5">
                <label htmlFor={ids.database} className="text-sm font-medium">
                  {t('databases.restore.database')}
                </label>
                {listed.length > 0 ? (
                  <select
                    id={ids.database}
                    className={inputClass}
                    value={databaseName}
                    onChange={(event) => {
                      setDatabase(event.target.value)
                      setSnapshot('')
                    }}
                  >
                    {listed.map((name) => (
                      <option key={name} value={name}>
                        {name}
                      </option>
                    ))}
                  </select>
                ) : (
                  <input
                    id={ids.database}
                    className={`${inputClass} font-mono`}
                    value={database}
                    autoComplete="off"
                    spellCheck={false}
                    aria-invalid={submitted && issues.database}
                    onChange={(event) => {
                      setDatabase(event.target.value)
                      setSnapshot('')
                    }}
                  />
                )}
                {listed.length === 0 && (
                  <p className="text-muted-foreground text-xs">{t('databases.restore.databaseHelp')}</p>
                )}
                {shown('database')}
              </div>
            </div>
            <div className="flex flex-col gap-1.5">
              <label htmlFor={ids.target} className="text-sm font-medium">
                {t('databases.restore.target')}
              </label>
              <select
                id={ids.target}
                className={inputClass}
                value={targetInstanceId}
                onChange={(event) => {
                  setTargetInstanceId(event.target.value)
                }}
              >
                {targets.map((i) => (
                  <option key={i.id} value={i.id}>
                    {i.name}
                    {i.id === source.id ? ` (${t('databases.restore.sameInstance')})` : ''}
                  </option>
                ))}
              </select>
            </div>
            <fieldset className="flex flex-col gap-2">
              <legend className="mb-1 text-sm font-medium">{t('databases.restore.destination')}</legend>
              <label className="flex items-start gap-2 text-sm">
                <input
                  type="radio"
                  name="restore-mode"
                  className="mt-0.5"
                  checked={!overwrite}
                  onChange={() => {
                    setOverwrite(false)
                  }}
                />
                <span>
                  {t('databases.restore.modeNew')}
                  <span className="text-muted-foreground block text-xs">
                    {t('databases.restore.modeNewHelp')}
                  </span>
                </span>
              </label>
              <label className="flex items-start gap-2 text-sm">
                <input
                  type="radio"
                  name="restore-mode"
                  className="mt-0.5"
                  checked={overwrite}
                  onChange={() => {
                    setOverwrite(true)
                  }}
                />
                <span>
                  {t('databases.restore.modeOverwrite')}
                  <span className="text-muted-foreground block text-xs">
                    {t('databases.restore.modeOverwriteHelp')}
                  </span>
                </span>
              </label>
            </fieldset>
            <div>
              <Field
                id={ids.targetDatabase}
                label={t(
                  overwrite
                    ? 'databases.restore.targetDatabaseOverwrite'
                    : 'databases.restore.targetDatabase',
                )}
                value={targetDatabase}
                autoComplete="off"
                spellCheck={false}
                placeholder={overwrite ? '' : proposed}
                aria-invalid={submitted && issues.targetDatabase}
                onChange={(event) => {
                  setTargetDatabase(event.target.value)
                }}
              />
              {!overwrite && (
                <p className="text-muted-foreground mt-1 text-xs">
                  {t('databases.restore.targetDatabaseHelp')}
                </p>
              )}
              {shown('targetDatabase')}
            </div>
            {overwrite && (
              <div
                className="bg-danger-soft flex flex-col gap-3 rounded-2xl p-4"
                data-testid="overwrite-confirmation"
              >
                <p className="text-danger flex items-start gap-2 text-sm font-semibold">
                  <AlertTriangle aria-hidden className="mt-0.5 size-4 shrink-0" />
                  {t('databases.restore.overwriteWarning', {
                    engine: t(`databases.engines.${source.engine}`),
                  })}
                </p>
                <div>
                  <Field
                    id={ids.confirm}
                    label={t('databases.restore.confirmName')}
                    value={confirmDatabase}
                    autoComplete="off"
                    spellCheck={false}
                    aria-invalid={submitted && issues.confirm}
                    onChange={(event) => {
                      setConfirmDatabase(event.target.value)
                    }}
                  />
                  {shown('confirm')}
                </div>
                <div>
                  <Field
                    id={ids.code}
                    label={t('databases.restore.code')}
                    value={code}
                    inputMode="numeric"
                    autoComplete="one-time-code"
                    maxLength={16}
                    aria-invalid={submitted && issues.code}
                    onChange={(event) => {
                      setCode(event.target.value)
                    }}
                  />
                  <p className="text-muted-foreground mt-1 text-xs">{t('databases.restore.codeHelp')}</p>
                  {shown('code')}
                </div>
              </div>
            )}
            <div>
              <label className="flex items-center gap-2 text-sm">
                <input
                  type="checkbox"
                  checked={advanced}
                  onChange={(event) => {
                    setAdvanced(event.target.checked)
                  }}
                />
                {t('databases.restore.advanced')}
              </label>
              {advanced && (
                <div className="mt-2 flex flex-col gap-1.5">
                  <label htmlFor={ids.snapshot} className="text-sm font-medium">
                    {t('databases.restore.snapshot')}
                  </label>
                  <select
                    id={ids.snapshot}
                    className={inputClass}
                    value={snapshot}
                    disabled={snapshots.isPending && snapshots.isFetching}
                    onChange={(event) => {
                      setSnapshot(event.target.value)
                    }}
                  >
                    <option value="">{t('databases.restore.latestSnapshot')}</option>
                    {[...(snapshots.data?.snapshots ?? [])]
                      .sort((a, b) => b.time.localeCompare(a.time))
                      .map((s) => (
                        <option key={s.id} value={s.id}>
                          {t('databases.restore.snapshotOption', {
                            time: snapshotTime.format(new Date(s.time)),
                            id: s.shortId,
                          })}
                        </option>
                      ))}
                  </select>
                  {snapshots.isFetching && (
                    <p role="status" className="text-muted-foreground text-xs">
                      {t('databases.restore.snapshotsLoading')}
                    </p>
                  )}
                  {snapshots.isError && (
                    <p role="alert" className="text-danger text-xs">
                      {t(`snapshots.errors.${snapshotFailureOf(snapshots.error) ?? 'generic'}`)}
                    </p>
                  )}
                  {snapshots.data?.snapshots.length === 0 && (
                    <p className="text-muted-foreground text-xs">{t('databases.restore.noSnapshot')}</p>
                  )}
                  {shown('snapshot')}
                </div>
              )}
            </div>
          </>
        )}
        {failure !== null && (
          <FormMessage tone="error">{t(`databases.restore.errors.api.${failure}`)}</FormMessage>
        )}
        <div className="flex flex-wrap gap-2">
          <button
            type="submit"
            className={overwrite ? dangerButtonClass : primaryButtonClass}
            disabled={restore.isPending || candidates.length === 0}
          >
            {t(overwrite ? 'databases.restore.submitOverwrite' : 'databases.restore.submit')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={restore.isPending}
            onClick={onClose}
          >
            {t('databases.cancel')}
          </button>
        </div>
      </form>
    )
  }

  return (
    <Dialog
      title={t(manual ? 'databases.manual.title' : 'databases.restore.title', { name: source.name })}
      onClose={onClose}
      busy={restore.isPending}
      className="max-w-[680px]"
    >
      {body}
    </Dialog>
  )
}
