import { useEffect, useState } from 'react'

/** Waits for the typing to settle before the value is used (a preview asked from the server, for example). */
export function useSettled<T>(value: T, delayMs = 500): T {
  const [settled, setSettled] = useState(value)
  useEffect(() => {
    const timer = setTimeout(() => {
      setSettled(value)
    }, delayMs)
    return () => {
      clearTimeout(timer)
    }
  }, [value, delayMs])
  return settled
}
