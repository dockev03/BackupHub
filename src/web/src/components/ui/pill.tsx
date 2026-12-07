import { ChevronDown } from 'lucide-react'
import type { ComponentProps } from 'react'
import { cn } from '@/lib/utils'

/** Thin outlined pill with a chevron, used as a selector ("14 derniers jours"). */
export function Pill({ className, children, type = 'button', ...props }: ComponentProps<'button'>) {
  return (
    <button
      type={type}
      className={cn(
        'bg-surface text-muted-foreground hover:text-foreground inline-flex items-center gap-1.5 rounded-pill border px-3 py-[7px] text-xs transition-colors',
        className,
      )}
      {...props}
    >
      {children}
      <ChevronDown aria-hidden className="size-3.5" />
    </button>
  )
}
