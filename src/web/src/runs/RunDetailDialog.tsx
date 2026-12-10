import { useTranslation } from 'react-i18next'
import { secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { useFormatBytes, useFormatters } from '@/lib/format'
import { formatDuration } from './duration'
import { RunProgressBar } from './RunProgressBar'
import { RunStatusBadge } from './RunStatusBadge'
import type { JobRun } from './runsApi'

/**
 * One run: timeline, restic statistics, snapshot, and the agent's message. The message is shown as data (it is
 * masked by the agent, never the server's English text), and as a warning when the run succeeded.
 */
export function RunDetailDialog({
  run,
  jobName,
  agentName,
  onClose,
}: {
  run: JobRun
  jobName: string
  agentName: string
  onClose: () => void
}) {
  const { t, i18n } = useTranslation()
  const bytes = useFormatBytes()
  const { integer } = useFormatters()
  const dateTime = new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium', timeStyle: 'medium' })
  const count = (value: number | null) => (value === null ? t('common.none') : integer(value))
  const size = (value: number | null) => (value === null ? t('common.none') : bytes(value))
  const rows: [string, string][] = [
    [t('runs.detail.job'), jobName],
    [t('runs.detail.agent'), agentName],
    [t('runs.detail.trigger'), t(`runs.trigger.${run.trigger}`)],
    [t('runs.detail.started'), dateTime.format(new Date(run.startedAt))],
    [
      t('runs.detail.finished'),
      run.finishedAt === null ? t('common.none') : dateTime.format(new Date(run.finishedAt)),
    ],
    [t('runs.detail.duration'), run.durationMs === null ? t('common.none') : formatDuration(run.durationMs)],
    [t('runs.detail.snapshot'), run.snapshotId ?? t('common.none')],
    [t('runs.detail.filesNew'), count(run.filesNew)],
    [t('runs.detail.filesChanged'), count(run.filesChanged)],
    [t('runs.detail.filesUnmodified'), count(run.filesUnmodified)],
    [t('runs.detail.dataAdded'), size(run.dataAddedBytes)],
    [t('runs.detail.totalProcessed'), size(run.totalBytesProcessed)],
  ]
  return (
    <Dialog title={t('runs.detail.title', { name: jobName })} onClose={onClose}>
      <div className="flex flex-col gap-4">
        <div className="flex items-center gap-2">
          <RunStatusBadge status={run.status} />
          {run.status === 'Lost' && (
            <p className="text-muted-foreground text-xs">{t('runs.detail.lostHelp')}</p>
          )}
        </div>
        {run.status === 'Running' && <RunProgressBar runId={run.id} />}
        <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1.5 text-sm">
          {rows.map(([label, value]) => (
            <div key={label} className="contents">
              <dt className="text-muted-foreground">{label}</dt>
              <dd className="font-mono text-xs break-all">{value}</dd>
            </div>
          ))}
        </dl>
        {run.errorMessage !== null && run.errorMessage !== '' && (
          <div
            role={run.status === 'Succeeded' ? 'status' : 'alert'}
            className="bg-surface-2 rounded-xl px-3 py-2"
          >
            <p className="mb-1 text-xs font-semibold">
              {t(run.status === 'Succeeded' ? 'runs.detail.warning' : 'runs.detail.error')}
            </p>
            <p className="font-mono text-xs break-words whitespace-pre-wrap">{run.errorMessage}</p>
          </div>
        )}
        <div>
          <button type="button" className={secondaryButtonClass} onClick={onClose}>
            {t('runs.detail.close')}
          </button>
        </div>
      </div>
    </Dialog>
  )
}
