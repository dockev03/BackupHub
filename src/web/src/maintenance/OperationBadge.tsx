import { useTranslation } from 'react-i18next'
import { StatusBadge } from '@/components/ui/status-badge'
import type { OperationStatus } from './maintenanceApi'

/** The status pill of a maintenance operation: running is the accent, failures are red, the rest is neutral. */
export function OperationBadge({ status }: { status: OperationStatus }) {
  const { t } = useTranslation()
  const text = t(`maintenance.status.${status}`)
  if (status === 'Succeeded') return <StatusBadge status="success">{text}</StatusBadge>
  if (status === 'Failed') return <StatusBadge status="failure">{text}</StatusBadge>
  if (status === 'Running' || status === 'Pending') return <StatusBadge status="running">{text}</StatusBadge>
  return <NeutralBadge status={status}>{text}</NeutralBadge>
}

export function NeutralBadge({ status, children }: { status: string; children: string }) {
  return (
    <span
      data-status={status}
      className="bg-surface-2 text-muted-foreground rounded-pill inline-flex items-center px-2.5 py-1 text-xs font-semibold whitespace-nowrap"
    >
      {children}
    </span>
  )
}
