import { motion, useReducedMotion } from 'framer-motion'
import { useId } from 'react'
import { easeOutSoft } from '@/lib/motion'

const arcLength = 283

/** Thick semicircular gauge with an accent gradient and an ink needle. `ratio` is 0..1. */
export function Gauge({ ratio, className }: { ratio: number; className?: string }) {
  const gradientId = useId()
  const reduced = useReducedMotion() ?? false
  const clamped = Math.min(Math.max(ratio, 0), 1)
  const transition = { duration: reduced ? 0 : 1.4, ease: easeOutSoft, delay: reduced ? 0 : 0.3 }

  return (
    <svg viewBox="0 0 220 125" aria-hidden className={className}>
      <defs>
        <linearGradient id={gradientId} x1="0" x2="1">
          <stop offset="0" stopColor="var(--accent-2)" />
          <stop offset="1" stopColor="var(--accent)" />
        </linearGradient>
      </defs>
      <path d="M20 110a90 90 0 0 1 180 0" fill="none" stroke="var(--surface-2)" strokeWidth="30" />
      <motion.path
        d="M20 110a90 90 0 0 1 180 0"
        fill="none"
        stroke={`url(#${gradientId})`}
        strokeWidth="30"
        strokeDasharray={arcLength}
        initial={{ strokeDashoffset: arcLength }}
        animate={{ strokeDashoffset: arcLength * (1 - clamped) }}
        transition={transition}
      />
      <motion.g
        // Rotate around the needle base (bottom center of its own bounding box = gauge center).
        style={{ originX: 0.5, originY: 1 }}
        initial={{ rotate: -90 }}
        animate={{ rotate: -90 + 180 * clamped }}
        transition={transition}
      >
        <path d="M105 110 110 44 115 110Z" fill="var(--ink)" />
      </motion.g>
      <circle cx="110" cy="110" r="9" fill="var(--ink)" />
      <circle cx="110" cy="110" r="3.5" fill="var(--surface)" />
    </svg>
  )
}
