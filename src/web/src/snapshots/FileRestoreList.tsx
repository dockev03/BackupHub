import { useMemo } from 'react'
import { useTranslation } from 'react-i18next'
import { useAgents } from '@/agents/agentsApi'
import { secondaryButtonClass } from '@/agents/controls'
import { RestoreStatusBadge } from '@/databases/RestoreStatusBadge'
import { FileRestoreOutcome } from './FileRestoreProgress'
import { SnapshotError } from './SnapshotError'
import { isRestoreActive, useCancelFileRestore, useFileRestores } from './snapshotsApi'

/** The file restores of a job, newest first, with a way for an administrator to stop one that runs. */
export function FileRestoreList({ jobId, isAdmin }: { jobId: string; isAdmin: boolean }) {
  const { t, i18n } = useTranslation()
  const restores = useFileRestores(jobId)
  const agents = useAgents({})
  const cancel = useCancelFileRestore()
  const agentName = useMemo(() => new Map((agents.data ?? []).map((a) => [a.id, a.name])), [agents.data])
  const dateTime = useMemo(
    () => new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium', timeStyle: 'medium' }),
    [i18n.language],
  )

  let content
  if (restores.isPending) {
    content = (
      <p role="status" className="text-muted-foreground text-sm">
        {t('snapshots.loading')}
      </p>
    )
  } else if (restores.isError) {
    content = (
      <SnapshotError
        error={restores.error}
        retrying={restores.isFetching}
        onRetry={() => {
          void restores.refetch()
        }}
      />
    )
  } else if (restores.data.length === 0) {
    content = <p className="text-muted-foreground text-sm">{t('snapshots.restores.empty')}</p>
  } else {
    content = (
      <ul className="flex flex-col gap-3">
        {restores.data.map((restore) => (
          <li
            key={restore.id}
            data-testid="file-restore"
            className="border-border flex flex-col gap-2 border-b pb-3 last:border-b-0 last:pb-0"
          >
            <div className="flex flex-wrap items-center gap-2">
              <RestoreStatusBadge status={restore.status} />
              <span className="text-sm">{dateTime.format(new Date(restore.requestedAt))}</span>
              <span className="text-muted-foreground font-mono text-xs">
                {restore.snapshotId.slice(0, 8)}
              </span>
              {restore.crossAgent && (
                <span className="bg-surface-2 rounded-pill px-2.5 py-1 text-xs font-semibold">
                  {t('snapshots.restores.crossAgent')}
                </span>
              )}
              {isAdmin && isRestoreActive(restore.status) && (
                <button
                  type="button"
                  className={`${secondaryButtonClass} ml-auto px-3 py-1.5 text-xs`}
                  disabled={cancel.isPending}
                  onClick={() => {
                    cancel.mutate(restore.id)
                  }}
                >
                  {t('snapshots.restore.stop')}
                </button>
              )}
            </div>
            <p className="text-muted-foreground text-xs">
              {t('snapshots.restores.summary', {
                target: agentName.get(restore.targetAgentId) ?? t('jobs.unknownAgent'),
                what:
                  restore.paths.length === 0
                    ? t('snapshots.restores.whole')
                    : t('snapshots.restores.paths', { count: restore.paths.length }),
              })}
            </p>
            <FileRestoreOutcome restore={restore} />
          </li>
        ))}
      </ul>
    )
  }

  return (
    <section
      className="bg-card rounded-card shadow-card flex flex-col gap-4 p-[22px]"
      aria-label={t('snapshots.restores.title')}
    >
      {cancel.isError && (
        <p role="alert" className="text-danger text-sm">
          {t('snapshots.restore.cancelFailed')}
        </p>
      )}
      {content}
    </section>
  )
}
