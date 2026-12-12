import { TriangleAlert } from 'lucide-react'
import { useTranslation } from 'react-i18next'
import { primaryButtonClass } from '@/agents/controls'
import { agentDetailOf, failureOf } from './snapshotsApi'

/** What replaces a snapshot screen that could not be read, worded from the `code` of the problem details. */
export function SnapshotError({
  error,
  retrying,
  onRetry,
}: {
  error: unknown
  retrying: boolean
  onRetry?: () => void
}) {
  const { t } = useTranslation()
  const failure = failureOf(error) ?? 'generic'
  const detail = agentDetailOf(error)
  return (
    <div
      role="alert"
      data-snapshot-error={failure}
      className="bg-surface-2 flex flex-col items-center gap-3 rounded-2xl px-6 py-8 text-center"
    >
      <TriangleAlert aria-hidden className="text-muted-foreground size-7" />
      <p className="max-w-md text-sm font-semibold">{t(`snapshots.errors.${failure}`)}</p>
      {detail !== undefined && detail !== '' && (
        <p className="text-muted-foreground max-w-md font-mono text-xs break-all">{detail}</p>
      )}
      {onRetry !== undefined && (
        <button type="button" className={primaryButtonClass} disabled={retrying} onClick={onRetry}>
          {t('snapshots.retry')}
        </button>
      )}
    </div>
  )
}
