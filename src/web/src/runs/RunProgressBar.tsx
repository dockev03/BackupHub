import { useTranslation } from 'react-i18next'
import { useFormatBytes, useFormatters } from '@/lib/format'
import { formatDuration } from './duration'
import { useRunProgress } from './runsApi'

/** Live progress of a running run, fed by the `run` events (numbers only: no file name). */
export function RunProgressBar({ runId }: { runId: string }) {
  const { t } = useTranslation()
  const progress = useRunProgress(runId)
  const bytes = useFormatBytes()
  const { integer } = useFormatters()
  if (progress === undefined || progress === null) {
    return <p className="text-muted-foreground text-xs">{t('runs.progress.waiting')}</p>
  }
  const percent = Math.min(100, Math.max(0, Math.round(progress.percentDone * 100)))
  return (
    <div className="flex min-w-48 flex-col gap-1">
      <div
        role="progressbar"
        aria-label={t('runs.progress.label')}
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={percent}
        className="bg-surface-2 h-2 overflow-hidden rounded-full"
      >
        <div
          className="bg-accent h-full rounded-full transition-[width] duration-500"
          style={{ width: `${String(percent)}%` }}
        />
      </div>
      <p className="text-muted-foreground font-mono text-xs">
        {t('runs.progress.summary', {
          percent,
          bytes: bytes(progress.bytesDone),
          total: progress.totalBytes > 0 ? bytes(progress.totalBytes) : t('common.none'),
          files: integer(progress.filesDone),
        })}
        {progress.secondsRemaining > 0 && (
          <> · {t('runs.progress.remaining', { time: formatDuration(progress.secondsRemaining * 1000) })}</>
        )}
      </p>
    </div>
  )
}
