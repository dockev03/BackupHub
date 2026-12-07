import type { LucideIcon } from 'lucide-react'
import { cn } from '@/lib/utils'

/** Outlined round chip with an icon and a counter (green when healthy, red otherwise). */
export function PlatformChip({
  icon: Icon,
  count,
  healthy,
  label,
}: {
  icon: LucideIcon
  count: number
  healthy: boolean
  label: string
}) {
  return (
    <div
      title={label}
      aria-label={label}
      role="img"
      className="relative grid size-[46px] place-items-center rounded-full border"
    >
      <Icon aria-hidden className="size-[18px]" />
      <span
        className={cn(
          'text-on-status absolute -top-1 -right-1 grid h-[18px] min-w-[18px] place-items-center rounded-[9px] px-1 text-[10px] font-bold',
          healthy ? 'bg-success' : 'bg-danger',
        )}
      >
        {count}
      </span>
    </div>
  )
}
