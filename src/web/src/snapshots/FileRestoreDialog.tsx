import { AlertTriangle, FolderInput } from 'lucide-react'
import { useId, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { useAgents } from '@/agents/agentsApi'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { Field, FormMessage, inputClass } from '@/pages/auth/fields'
import type { BackupJob } from '@/jobs/jobsApi'
import { FileRestoreProgress } from './FileRestoreProgress'
import {
  agentDetailOf,
  failureOf,
  useRestoreFiles,
  type FileRestoreRequest,
  type Snapshot,
} from './snapshotsApi'

/** What the TOTP field accepts: six digits, spaces and dashes ignored (the server strips them too). */
const codeOf = (typed: string) => typed.replaceAll(/[\s-]/g, '')

/**
 * Restores a whole snapshot or a selection of it (F21), into a new dated folder that the agent names under its own
 * restoreDirectory: never over the files in place, and no folder is typed here. To another agent of the tenant (F25,
 * a lost or revoked machine) only with the current TOTP code: the server checks it, counts a wrong one like a failed
 * sign-in, and hands that agent the source repository's secrets for this restore only.
 */
export function FileRestoreDialog({
  job,
  snapshot,
  paths,
  onClose,
}: {
  job: BackupJob
  snapshot: Snapshot
  /** Empty: the whole snapshot. */
  paths: readonly string[]
  onClose: () => void
}) {
  const { t, i18n } = useTranslation()
  const ids = { target: useId(), code: useId() }
  const agents = useAgents({})
  const restore = useRestoreFiles(job.id, snapshot.id)
  const [restoreId, setRestoreId] = useState<string | null>(null)
  const [other, setOther] = useState(false)
  const [targetAgentId, setTargetAgentId] = useState('')
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)

  const sourceName = agents.data?.find((a) => a.id === job.agentId)?.name ?? t('jobs.unknownAgent')
  const targets = (agents.data ?? []).filter((a) => a.id !== job.agentId && a.presence !== 'Revoked')
  const target = targets.find((a) => a.id === (targetAgentId === '' ? targets[0]?.id : targetAgentId))
  const issues = {
    target: other && target === undefined,
    code: other && !/^\d{6}$/.test(codeOf(code)),
  }
  const invalid = Object.values(issues).some(Boolean)
  const failure = failureOf(restore.error)
  const detail = agentDetailOf(restore.error)
  const when = new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium', timeStyle: 'medium' }).format(
    new Date(snapshot.time),
  )

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (invalid) return
    const request: FileRestoreRequest = {
      ...(paths.length > 0 ? { paths: [...paths] } : {}),
      ...(other && target !== undefined ? { targetAgentId: target.id, code: codeOf(code) } : {}),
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
        {t(`snapshots.restore.errors.${key}`)}
      </p>
    )

  return (
    <Dialog
      title={t('snapshots.restore.title', { time: when })}
      onClose={onClose}
      busy={restore.isPending}
      className="max-w-[640px]"
    >
      {restoreId !== null ? (
        <FileRestoreProgress restoreId={restoreId} onClose={onClose} />
      ) : (
        <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
          <div className="bg-surface-2 flex flex-col gap-2 rounded-2xl p-4">
            <p className="text-sm font-semibold">
              {paths.length === 0
                ? t('snapshots.restore.whole')
                : t('snapshots.restore.selection', { count: paths.length })}
            </p>
            {paths.length > 0 && (
              <ul
                className="flex max-h-32 flex-col gap-0.5 overflow-y-auto"
                aria-label={t('snapshots.restore.pathsLabel')}
              >
                {paths.map((path) => (
                  <li key={path} className="font-mono text-xs break-all">
                    {path}
                  </li>
                ))}
              </ul>
            )}
            <p className="text-muted-foreground flex items-start gap-1.5 text-xs">
              <FolderInput aria-hidden className="mt-0.5 size-3.5 shrink-0" />
              {t('snapshots.restore.folderNotice')}
            </p>
          </div>
          <fieldset className="flex flex-col gap-2">
            <legend className="mb-1 text-sm font-medium">{t('snapshots.restore.destination')}</legend>
            <label className="flex items-start gap-2 text-sm">
              <input
                type="radio"
                name="file-restore-target"
                className="mt-0.5"
                checked={!other}
                onChange={() => {
                  setOther(false)
                }}
              />
              <span>
                {t('snapshots.restore.sameAgent', { name: sourceName })}
                <span className="text-muted-foreground block text-xs">
                  {t('snapshots.restore.sameAgentHelp')}
                </span>
              </span>
            </label>
            <label className="flex items-start gap-2 text-sm">
              <input
                type="radio"
                name="file-restore-target"
                className="mt-0.5"
                checked={other}
                onChange={() => {
                  setOther(true)
                }}
              />
              <span>
                {t('snapshots.restore.otherAgent')}
                <span className="text-muted-foreground block text-xs">
                  {t('snapshots.restore.otherAgentHelp')}
                </span>
              </span>
            </label>
          </fieldset>
          {other && (
            <div
              className="bg-danger-soft flex flex-col gap-3 rounded-2xl p-4"
              data-testid="cross-agent-confirmation"
            >
              <p className="text-danger flex items-start gap-2 text-sm font-semibold">
                <AlertTriangle aria-hidden className="mt-0.5 size-4 shrink-0" />
                {t('snapshots.restore.crossWarning', { name: sourceName })}
              </p>
              <div className="flex flex-col gap-1.5">
                <label htmlFor={ids.target} className="text-sm font-medium">
                  {t('snapshots.restore.targetAgent')}
                </label>
                {targets.length === 0 ? (
                  <FormMessage tone="info">{t('snapshots.restore.noTarget')}</FormMessage>
                ) : (
                  <select
                    id={ids.target}
                    className={inputClass}
                    value={target?.id ?? ''}
                    onChange={(event) => {
                      setTargetAgentId(event.target.value)
                    }}
                  >
                    {targets.map((a) => (
                      <option key={a.id} value={a.id}>
                        {a.presence === 'Online'
                          ? a.name
                          : t('snapshots.restore.offlineAgent', { name: a.name })}
                      </option>
                    ))}
                  </select>
                )}
                {shown('target')}
              </div>
              <div>
                <Field
                  id={ids.code}
                  label={t('snapshots.restore.code')}
                  value={code}
                  inputMode="numeric"
                  autoComplete="one-time-code"
                  maxLength={16}
                  aria-invalid={submitted && issues.code}
                  onChange={(event) => {
                    setCode(event.target.value)
                  }}
                />
                <p className="text-muted-foreground mt-1 text-xs">{t('snapshots.restore.codeHelp')}</p>
                {shown('code')}
              </div>
            </div>
          )}
          {failure !== null && (
            <FormMessage tone="error">
              {t(`snapshots.restore.errors.api.${failure}`)}
              {detail !== undefined && detail !== '' && (
                <span className="mt-1 block font-mono text-xs break-all">{detail}</span>
              )}
            </FormMessage>
          )}
          <div className="flex flex-wrap gap-2">
            <button type="submit" className={primaryButtonClass} disabled={restore.isPending}>
              {t(other ? 'snapshots.restore.submitOther' : 'snapshots.restore.submit')}
            </button>
            <button
              type="button"
              className={secondaryButtonClass}
              disabled={restore.isPending}
              onClick={onClose}
            >
              {t('snapshots.restore.cancel')}
            </button>
          </div>
        </form>
      )}
    </Dialog>
  )
}
