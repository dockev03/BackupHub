import { useTranslation } from 'react-i18next'
import { StatusBadge } from '@/components/ui/status-badge'
import type { RunStatus } from './runsApi'

/** The status pill of a run; cancelled and lost runs are neutral (red is for failures). */
export function RunStatusBadge({ status }: { status: RunStatus }) {
  const { t } = useTranslation()
  const text = t(`runs.status.${status}`)
  if (status === 'Succeeded') return <StatusBadge status="success">{text}</StatusBadge>
  if (status === 'Failed') return <StatusBadge status="failure">{text}</StatusBadge>
  if (status === 'Running') return <StatusBadge status="running">{text}</StatusBadge>
  return (
    <span
      data-status={status.toLowerCase()}
      className="bg-surface-2 text-muted-foreground rounded-pill inline-flex items-center px-2.5 py-1 text-xs font-semibold whitespace-nowrap"
    >
      {text}
    </span>
  )
}
