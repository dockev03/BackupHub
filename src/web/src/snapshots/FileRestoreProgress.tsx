import { useTranslation } from 'react-i18next'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { RestoreStatusBadge } from '@/databases/RestoreStatusBadge'
import { FormMessage } from '@/pages/auth/fields'
import { useFormatBytes, useFormatters } from '@/lib/format'
import { formatDuration } from '@/runs/duration'
import {
  failureOf,
  isRestoreActive,
  useCancelFileRestore,
  useFileRestore,
  type FileRestore,
} from './snapshotsApi'

/** What a finished or running restore says: its folder on the target agent, then the counters or the agent's message. */
export function FileRestoreOutcome({ restore }: { restore: FileRestore }) {
  const { t } = useTranslation()
  const formatBytes = useFormatBytes()
  const { integer } = useFormatters()
  return (
    <div className="flex flex-col gap-2 text-sm">
      {restore.restoreDirectory !== null && (
        <p>
          <span className="text-muted-foreground">{t('snapshots.restore.directory')} </span>
          <span className="font-mono text-xs break-all" data-testid="restore-directory">
            {restore.restoreDirectory}
          </span>
        </p>
      )}
      {restore.status === 'succeeded' && (
        <p role="status">
          {t('snapshots.restore.done', {
            entries: restore.entriesRestored === null ? t('common.none') : integer(restore.entriesRestored),
            size: restore.bytesRestored === null ? t('common.none') : formatBytes(restore.bytesRestored),
            duration: restore.durationMs === null ? t('common.none') : formatDuration(restore.durationMs),
          })}
        </p>
      )}
      {restore.message !== null && restore.message !== '' && (
        <p
          role={restore.status === 'failed' ? 'alert' : 'status'}
          className={
            restore.status === 'failed'
              ? 'bg-danger-soft text-danger rounded-xl px-3 py-2'
              : 'bg-surface-2 rounded-xl px-3 py-2'
          }
        >
          {restore.message}
        </p>
      )}
    </div>
  )
}

/** Follows one restore just requested, with a way to stop it while it runs. */
export function FileRestoreProgress({ restoreId, onClose }: { restoreId: string; onClose: () => void }) {
  const { t } = useTranslation()
  const tracked = useFileRestore(restoreId)
  const cancel = useCancelFileRestore()
  const current = tracked.data
  const active = current === undefined || isRestoreActive(current.status)
  const cancelFailure = failureOf(cancel.error)
  return (
    <div className="flex flex-col gap-4" data-testid="file-restore-progress">
      <div className="flex flex-wrap items-center gap-3">
        {current !== undefined ? (
          <RestoreStatusBadge status={current.status} />
        ) : (
          <span role="status">{t('snapshots.loading')}</span>
        )}
        {current?.crossAgent === true && (
          <span className="bg-surface-2 rounded-pill px-2.5 py-1 text-xs font-semibold">
            {t('snapshots.restores.crossAgent')}
          </span>
        )}
      </div>
      {active && (
        <p role="status" className="text-muted-foreground text-sm">
          {t('snapshots.restore.inProgress')}
        </p>
      )}
      {current !== undefined && <FileRestoreOutcome restore={current} />}
      {cancelFailure !== null && (
        <FormMessage tone="error">
          {t(
            cancelFailure === 'restore_not_running'
              ? 'snapshots.restore.errors.api.restore_not_running'
              : 'snapshots.restore.cancelFailed',
          )}
        </FormMessage>
      )}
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
            {t('snapshots.restore.stop')}
          </button>
        )}
        <button
          type="button"
          className={active ? secondaryButtonClass : primaryButtonClass}
          onClick={onClose}
        >
          {t('snapshots.restore.close')}
        </button>
      </div>
    </div>
  )
}
