import type { ReactNode } from 'react'
import { cn } from '@/lib/utils'

/**
 * Pill with a tinted round icon, a title and a subtitle (e.g. latest failure).
 * Failures use the danger tint: the accent is never used for an error state.
 */
export function ToastPill({
  icon,
  title,
  subtitle,
  tone = 'danger',
}: {
  icon: ReactNode
  title: ReactNode
  subtitle: ReactNode
  tone?: 'danger' | 'accent'
}) {
  return (
    <div className="flex items-center gap-2.5 rounded-pill border py-1.5 pr-3.5 pl-1.5 text-xs">
      <span
        className={cn(
          'grid size-8 place-items-center rounded-full',
          tone === 'danger' ? 'bg-danger-soft text-danger' : 'bg-accent-soft text-accent',
        )}
      >
        {icon}
      </span>
      <div>
        <b className="block text-xs font-semibold">{title}</b>
        <span className="text-muted-foreground text-[11px]">{subtitle}</span>
      </div>
    </div>
  )
}
