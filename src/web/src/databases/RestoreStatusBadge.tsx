import { useTranslation } from 'react-i18next'
import { StatusBadge } from '@/components/ui/status-badge'
import type { RestoreStatus } from './databasesApi'

/** The status pill of a restore: running is the accent, failures are red, cancelled and lost are neutral. */
export function RestoreStatusBadge({ status }: { status: RestoreStatus }) {
  const { t } = useTranslation()
  const text = t(`databases.restore.status.${status}`)
  if (status === 'succeeded') return <StatusBadge status="success">{text}</StatusBadge>
  if (status === 'failed') return <StatusBadge status="failure">{text}</StatusBadge>
  if (status === 'running' || status === 'pending') return <StatusBadge status="running">{text}</StatusBadge>
  return (
    <span
      data-status={status}
      className="bg-surface-2 text-muted-foreground rounded-pill inline-flex items-center px-2.5 py-1 text-xs font-semibold whitespace-nowrap"
    >
      {text}
    </span>
  )
}
