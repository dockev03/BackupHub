import { AlertTriangle } from 'lucide-react'
import { useMemo, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { dangerButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import type { BackupJob } from '@/jobs/jobsApi'
import { SnapshotError } from '@/snapshots/SnapshotError'
import { snapshotKindOf, useSnapshots } from '@/snapshots/snapshotsApi'
import { MaintenanceError } from './MaintenanceError'
import { useScheduleDeletion } from './maintenanceApi'
import { codeOf, isCodeComplete } from '@/lib/totpCode'
import { ReauthCodeField } from '@/components/ReauthCodeField'
import { useDateTime } from './useDateTime'

const dayMs = 86_400_000
/** The API takes 1 to 100 snapshots per request. */
const maxSnapshots = 100

/**
 * Asks to delete snapshots (F26). Nothing is deleted at once: the request waits its grace period and can be cancelled.
 * Snapshots younger than the minimum age are shown but cannot be chosen (the server and the agent check it again, S15),
 * and the current TOTP code is asked for.
 */
export function DeletionRequestDialog({
  job,
  minimumAgeDays,
  graceHours,
  onClose,
}: {
  job: BackupJob
  minimumAgeDays: number
  graceHours: number
  onClose: () => void
}) {
  const { t } = useTranslation()
  const dateTime = useDateTime()
  const list = useSnapshots(job.id, { kind: 'all' }, true, 0)
  const schedule = useScheduleDeletion(job.id)
  const [chosen, setChosen] = useState<readonly string[]>([])
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)
  // Read once: the age of a snapshot does not need to tick while the dialog is open.
  const [now] = useState(() => Date.now())
  const snapshots = useMemo(
    () => [...(list.data?.snapshots ?? [])].sort((a, b) => Date.parse(b.time) - Date.parse(a.time)),
    [list.data],
  )
  const tooRecent = (time: string) => now - Date.parse(time) < minimumAgeDays * dayMs
  const issues = { none: chosen.length === 0, code: !isCodeComplete(code) }

  function toggle(id: string) {
    setChosen((current) =>
      current.includes(id)
        ? current.filter((c) => c !== id)
        : current.length < maxSnapshots
          ? [...current, id]
          : current,
    )
  }

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (issues.none || issues.code) return
    schedule.mutate(
      { snapshotIds: [...chosen], code: codeOf(code) },
      {
        onSuccess: onClose,
        // A wrong code must be typed again: never kept for the next try.
        onError: () => {
          setCode('')
        },
      },
    )
  }

  let choices
  if (list.isPending) {
    choices = <p role="status">{t('maintenance.deletions.loadingSnapshots')}</p>
  } else if (list.isError) {
    choices = (
      <SnapshotError
        error={list.error}
        retrying={list.isFetching}
        onRetry={() => {
          void list.refetch()
        }}
      />
    )
  } else if (snapshots.length === 0) {
    choices = <p className="text-muted-foreground text-sm">{t('maintenance.deletions.noSnapshots')}</p>
  } else {
    choices = (
      <ul
        className="border-border flex max-h-64 flex-col overflow-y-auto rounded-2xl border"
        aria-label={t('maintenance.deletions.snapshots')}
      >
        {snapshots.map((snapshot) => {
          const young = tooRecent(snapshot.time)
          return (
            <li key={snapshot.id} className="border-border border-b last:border-b-0">
              <label className={`flex items-center gap-3 px-3 py-2 text-sm ${young ? 'opacity-60' : ''}`}>
                <input
                  type="checkbox"
                  disabled={young}
                  checked={chosen.includes(snapshot.id)}
                  aria-label={t('maintenance.deletions.choose', { id: snapshot.shortId })}
                  onChange={() => {
                    toggle(snapshot.id)
                  }}
                />
                <span className="font-mono text-xs">{snapshot.shortId}</span>
                <span>{dateTime(snapshot.time)}</span>
                <span className="text-muted-foreground text-xs">
                  {t(`snapshots.kinds.${snapshotKindOf(snapshot)}`)}
                </span>
                {young && (
                  <span className="bg-surface-2 text-muted-foreground rounded-pill ml-auto px-2 py-0.5 text-xs">
                    {t('maintenance.deletions.tooRecent', { days: minimumAgeDays })}
                  </span>
                )}
              </label>
            </li>
          )
        })}
      </ul>
    )
  }

  return (
    <Dialog
      title={t('maintenance.deletions.dialogTitle')}
      onClose={onClose}
      busy={schedule.isPending}
      className="max-w-[640px]"
    >
      <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
        <div className="bg-danger-soft text-danger flex items-start gap-2 rounded-2xl p-4 text-sm">
          <AlertTriangle aria-hidden className="mt-0.5 size-4 shrink-0" />
          <p>{t('maintenance.deletions.warning', { hours: graceHours })}</p>
        </div>
        {choices}
        {submitted && issues.none && (
          <p role="alert" className="text-danger text-xs">
            {t('maintenance.deletions.noneChosen')}
          </p>
        )}
        <p className="text-muted-foreground text-xs">
          {t('maintenance.deletions.chosen', { count: chosen.length })}
        </p>
        <ReauthCodeField
          value={code}
          onChange={setCode}
          invalid={submitted && issues.code}
          help={t('maintenance.code.help')}
        />
        <MaintenanceError error={schedule.error} />
        <div className="flex flex-wrap gap-2">
          <button type="submit" className={dangerButtonClass} disabled={schedule.isPending}>
            {t('maintenance.deletions.submit')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={schedule.isPending}
            onClick={onClose}
          >
            {t('maintenance.deletions.dismiss')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}
