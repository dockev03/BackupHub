import { motion, useReducedMotion } from 'framer-motion'
import { easeOutSoft } from '@/lib/motion'

const radius = 34
const circumference = 2 * Math.PI * radius

/** 12 px accent ring with a rounded end. `ratio` is 0..1; `tone` turns it amber for a warning (never the accent). */
export function RingProgress({
  ratio,
  size = 86,
  tone = 'accent',
}: {
  ratio: number
  size?: number
  tone?: 'accent' | 'warning'
}) {
  const reduced = useReducedMotion() ?? false
  const clamped = Math.min(Math.max(ratio, 0), 1)
  return (
    <svg width={size} height={size} viewBox="0 0 86 86" aria-hidden className="flex-none">
      <circle cx="43" cy="43" r={radius} fill="none" stroke="var(--surface-2)" strokeWidth="12" />
      <motion.circle
        cx="43"
        cy="43"
        r={radius}
        fill="none"
        stroke={tone === 'warning' ? 'var(--warning)' : 'var(--accent)'}
        strokeWidth="12"
        strokeLinecap="round"
        strokeDasharray={circumference}
        transform="rotate(-90 43 43)"
        initial={{ strokeDashoffset: circumference }}
        animate={{ strokeDashoffset: circumference * (1 - clamped) }}
        transition={{ duration: reduced ? 0 : 1.4, ease: easeOutSoft, delay: reduced ? 0 : 0.3 }}
      />
    </svg>
  )
}
