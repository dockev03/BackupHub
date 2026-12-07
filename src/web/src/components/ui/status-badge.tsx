import { cva } from 'class-variance-authority'
import type { ReactNode } from 'react'
import { cn } from '@/lib/utils'

export type RunStatus = 'success' | 'failure' | 'running'

const statusBadgeVariants = cva(
  'inline-flex items-center gap-1.5 rounded-pill px-2.5 py-1 text-xs font-semibold whitespace-nowrap',
  {
    variants: {
      status: {
        success: 'bg-success-soft text-success',
        failure: 'bg-danger-soft text-danger',
        // Running uses the accent; failures never do (red and amber are reserved for alerts).
        running: 'bg-accent-soft text-accent',
      },
    },
  },
)

/** Tinted status pill. "Running" carries the only looping animation allowed: a pulsing dot. */
export function StatusBadge({
  status,
  children,
  className,
}: {
  status: RunStatus
  children: ReactNode
  className?: string
}) {
  return (
    <span data-status={status} className={cn(statusBadgeVariants({ status }), className)}>
      {status === 'running' && (
        <span aria-hidden className="bg-accent animate-status-pulse size-1.5 rounded-full" />
      )}
      {children}
    </span>
  )
}
