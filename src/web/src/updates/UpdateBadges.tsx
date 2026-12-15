import type { ReactNode } from 'react'
import { useTranslation } from 'react-i18next'
import { StatusBadge } from '@/components/ui/status-badge'
import { cn } from '@/lib/utils'
import { type AgentUpdateStatus, type RolloutStatus, type RolloutTarget } from './updatesApi'

const neutral =
  'bg-surface-2 text-muted-foreground rounded-pill inline-flex items-center px-2.5 py-1 text-xs font-semibold whitespace-nowrap'

function Neutral({ children }: { children: ReactNode }) {
  return <span className={neutral}>{children}</span>
}

/** The status of one agent's update. */
export function UpdateStatusBadge({ status }: { status: AgentUpdateStatus }) {
  const { t } = useTranslation()
  const label = t(`updates.status.${status}`)
  switch (status) {
    case 'succeeded':
      return <StatusBadge status="success">{label}</StatusBadge>
    case 'failed':
    case 'rejected':
    case 'rolledBack':
      return <StatusBadge status="failure">{label}</StatusBadge>
    default:
      return <StatusBadge status="running">{label}</StatusBadge>
  }
}

/** The state of a target of a rollout: its update status once asked, else waiting or skipped. */
export function TargetBadge({ target }: { target: RolloutTarget }) {
  const { t } = useTranslation()
  if (target.state === 'waiting') return <Neutral>{t('updates.target.waiting')}</Neutral>
  if (target.state === 'skipped') return <Neutral>{t('updates.target.skipped')}</Neutral>
  return <UpdateStatusBadge status={target.updateStatus ?? 'pending'} />
}

export function RolloutStatusBadge({ status }: { status: RolloutStatus }) {
  const { t } = useTranslation()
  const label = t(`updates.rollout.status.${status}`)
  if (status === 'running') return <StatusBadge status="running">{label}</StatusBadge>
  if (status === 'completed') return <StatusBadge status="success">{label}</StatusBadge>
  if (status === 'halted') return <StatusBadge status="failure">{label}</StatusBadge>
  return <Neutral>{label}</Neutral>
}

/** Segments of a rollout by outcome: what ended well, what is moving, what failed, what did not go. */
export function RolloutBar({
  counters,
  className,
}: {
  counters: { total: number; succeeded: number; inProgress: number; failed: number }
  className?: string
}) {
  const { t } = useTranslation()
  const share = (n: number) => (counters.total === 0 ? 0 : (n / counters.total) * 100)
  return (
    <div
      role="img"
      aria-label={t('updates.rollout.bar', {
        succeeded: counters.succeeded,
        total: counters.total,
        failed: counters.failed,
      })}
      className={cn('bg-surface-2 flex h-2 w-full overflow-hidden rounded-full', className)}
    >
      <span className="bg-success h-full" style={{ width: `${String(share(counters.succeeded))}%` }} />
      <span className="bg-accent h-full" style={{ width: `${String(share(counters.inProgress))}%` }} />
      <span className="bg-danger h-full" style={{ width: `${String(share(counters.failed))}%` }} />
    </div>
  )
}
