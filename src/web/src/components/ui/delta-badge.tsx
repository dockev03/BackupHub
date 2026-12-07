import { cva, type VariantProps } from 'class-variance-authority'
import type { ComponentProps } from 'react'
import { cn } from '@/lib/utils'

const deltaBadgeVariants = cva('rounded-pill px-2 py-[3px] text-[11px] font-bold tracking-normal', {
  variants: {
    trend: {
      up: 'bg-success text-on-status',
      down: 'bg-danger text-on-status',
      soft: 'bg-success-soft text-success',
    },
  },
  defaultVariants: { trend: 'up' },
})

export type DeltaBadgeProps = ComponentProps<'span'> & VariantProps<typeof deltaBadgeVariants>

/** Filled green/red pill showing an evolution ("+8%"). */
export function DeltaBadge({ className, trend, ...props }: DeltaBadgeProps) {
  return <span className={cn(deltaBadgeVariants({ trend }), className)} {...props} />
}

export { deltaBadgeVariants }
