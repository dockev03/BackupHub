import type { ReactNode } from 'react'
import { useCountUp } from '@/lib/useCountUp'

export interface KpiStatProps {
  label: ReactNode
  value: number
  /** Formats the animated value (locale-aware formatting is the caller's job). */
  format: (value: number) => string
  /** Muted suffix, e.g. "/14" or a unit. */
  suffix?: ReactNode
  badge?: ReactNode
}

/** Header KPI: small grey label, large animated figure, optional delta badge. */
export function KpiStat({ label, value, format, suffix, badge }: KpiStatProps) {
  const current = useCountUp(value)
  return (
    <div>
      <small className="text-muted-foreground mb-1 block text-xs">{label}</small>
      <div className="flex items-center gap-2 text-[34px] font-semibold tracking-[-0.03em] tabular-nums max-[720px]:text-[28px]">
        <span>{format(current)}</span>
        {suffix}
        {badge}
      </div>
    </div>
  )
}
