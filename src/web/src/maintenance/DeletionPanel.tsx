import { Trash2 } from 'lucide-react'
import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { dangerButtonClass, secondaryButtonClass } from '@/agents/controls'
import type { BackupJob } from '@/jobs/jobsApi'
import { relativeFromNow } from './deletionTime'
import { DeletionRequestDialog } from './DeletionRequestDialog'
import { MaintenanceError } from './MaintenanceError'
import { useCancelDeletion, useDeletionRequests, useProtection, type DeletionRequest } from './maintenanceApi'
import { OperationBadge } from './OperationBadge'
import { useDateTime } from './useDateTime'

/** Pending and past deletions of a job (F26): each one waits its grace period and can be cancelled until it is sent. */
export function DeletionPanel({ job, isAdmin }: { job: BackupJob; isAdmin: boolean }) {
  const { t } = useTranslation()
  const requests = useDeletionRequests(job.id)
  const protection = useProtection()
  const cancel = useCancelDeletion(job.id)
  const [asking, setAsking] = useState(false)

  let list
  if (requests.isPending) {
    list = <p role="status">{t('maintenance.deletions.loading')}</p>
  } else if (requests.isError) {
    list = (
      <p role="alert" className="text-danger text-sm">
        {t('maintenance.deletions.loadError')}
      </p>
    )
  } else if (requests.data.length === 0) {
    list = <p className="text-muted-foreground text-sm">{t('maintenance.deletions.empty')}</p>
  } else {
    list = (
      <ul className="flex flex-col gap-3">
        {requests.data.map((request) => (
          <DeletionRow
            key={request.id}
            request={request}
            isAdmin={isAdmin}
            cancelling={cancel.isPending}
            onCancel={() => {
              cancel.mutate(request.id)
            }}
          />
        ))}
      </ul>
    )
  }

  return (
    <section
      className="bg-card rounded-card shadow-card flex flex-col gap-4 p-[22px]"
      aria-label={t('maintenance.deletions.title')}
    >
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div>
          <h2 className="text-base font-semibold">{t('maintenance.deletions.title')}</h2>
          <p className="text-muted-foreground mt-1 max-w-2xl text-sm">
            {t('maintenance.deletions.intro', {
              days: protection.data?.effectiveMinimumRetentionDays ?? 7,
              hours: protection.data?.effectiveDeletionGraceHours ?? 24,
            })}
          </p>
        </div>
        {isAdmin && (
          <button
            type="button"
            className={`${dangerButtonClass} inline-flex items-center gap-1.5`}
            onClick={() => {
              setAsking(true)
            }}
          >
            <Trash2 aria-hidden className="size-4" />
            {t('maintenance.deletions.ask')}
          </button>
        )}
      </div>
      <MaintenanceError error={cancel.error} />
      {list}
      {asking && (
        <DeletionRequestDialog
          job={job}
          minimumAgeDays={protection.data?.effectiveMinimumRetentionDays ?? 7}
          graceHours={protection.data?.effectiveDeletionGraceHours ?? 24}
          onClose={() => {
            setAsking(false)
          }}
        />
      )}
    </section>
  )
}

function DeletionRow({
  request,
  isAdmin,
  cancelling,
  onCancel,
}: {
  request: DeletionRequest
  isAdmin: boolean
  cancelling: boolean
  onCancel: () => void
}) {
  const { t, i18n } = useTranslation()
  const dateTime = useDateTime()
  const waiting = request.status === 'Scheduled'
  return (
    <li
      data-testid="deletion-request"
      className="border-border flex flex-col gap-2 border-b pb-3 last:border-b-0 last:pb-0"
    >
      <div className="flex flex-wrap items-center gap-2">
        <OperationBadge status={request.status} />
        <span className="text-sm font-medium">
          {t('maintenance.deletions.count', { count: request.snapshotIds.length })}
        </span>
        <span className="text-muted-foreground text-xs">{dateTime(request.requestedAt)}</span>
        {isAdmin && waiting && (
          <button
            type="button"
            className={`${secondaryButtonClass} ml-auto px-3 py-1.5 text-xs`}
            disabled={cancelling}
            onClick={onCancel}
          >
            {t('maintenance.deletions.cancel')}
          </button>
        )}
      </div>
      {waiting && (
        <p className="text-sm" data-testid="deletion-effective">
          {t('maintenance.deletions.effective', {
            date: dateTime(request.effectiveAt),
            delay: relativeFromNow(request.effectiveAt, i18n.language),
          })}
        </p>
      )}
      <ul className="flex flex-wrap gap-1.5" aria-label={t('maintenance.deletions.snapshots')}>
        {request.snapshotIds.map((id) => (
          <li key={id} className="bg-surface-2 rounded-pill px-2.5 py-1 font-mono text-xs">
            {id.slice(0, 8)}
          </li>
        ))}
      </ul>
      {request.status === 'Failed' && request.message !== null && (
        <p className="text-danger text-xs break-all">{request.message}</p>
      )}
      {request.status === 'Succeeded' && request.message !== null && (
        <p className="text-muted-foreground text-xs break-all">{request.message}</p>
      )}
    </li>
  )
}
