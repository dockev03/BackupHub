import { animate, useReducedMotion } from 'framer-motion'
import { useEffect, useState } from 'react'

/** Counts from the previous value to `target` (1.2 s, cubic ease-out). Instant with reduced motion. */
export function useCountUp(target: number, durationSeconds = 1.2): number {
  const reduced = useReducedMotion() ?? false
  const [value, setValue] = useState(0)

  useEffect(() => {
    if (reduced) {
      return
    }
    const controls = animate(0, target, {
      duration: durationSeconds,
      ease: [0.33, 1, 0.68, 1],
      onUpdate: setValue,
    })
    return () => {
      controls.stop()
    }
  }, [target, durationSeconds, reduced])

  return reduced ? target : value
}
