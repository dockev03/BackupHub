import { useCallback, useRef, useState } from 'react'

const prefix = 'bh-draft:'

function read(key: string): unknown {
  try {
    const raw = window.sessionStorage.getItem(prefix + key)
    return raw === null ? undefined : JSON.parse(raw)
  } catch {
    return undefined
  }
}

/** Forgets every saved draft (sign-out: a draft must not outlive the person who typed it). */
export function clearAllDrafts(): void {
  try {
    for (const key of Object.keys(window.sessionStorage)) {
      if (key.startsWith(prefix)) {
        window.sessionStorage.removeItem(key)
      }
    }
  } catch {
    // Storage unavailable: nothing was saved.
  }
}

/**
 * Form state kept in sessionStorage, so a form survives the redirect to the sign-in page when the session expires.
 * Only for non-secret fields: never a password or a code. `restored` tells the screen a saved draft was applied.
 */
export interface Draft<T> {
  value: T
  setValue: (next: T | ((previous: T) => T)) => void
  clear: () => void
  /** A saved draft was applied at mount. */
  restored: boolean
}

export function useDraft<T extends object>(key: string, initial: T): Draft<T> {
  const [initialState] = useState(() => {
    const saved = read(key) as Partial<T> | undefined
    return { value: saved === undefined ? initial : { ...initial, ...saved }, restored: saved !== undefined }
  })
  const [value, setValueState] = useState<T>(initialState.value)
  // Written synchronously (not inside a state updater): a `clear()` right after a `setValue()` must win.
  const current = useRef<T>(initialState.value)

  const setValue = useCallback(
    (next: T | ((previous: T) => T)) => {
      const resolved = typeof next === 'function' ? next(current.current) : next
      current.current = resolved
      try {
        window.sessionStorage.setItem(prefix + key, JSON.stringify(resolved))
      } catch {
        // Draft simply not kept.
      }
      setValueState(resolved)
    },
    [key],
  )

  const clear = useCallback(() => {
    try {
      window.sessionStorage.removeItem(prefix + key)
    } catch {
      // Nothing to forget.
    }
  }, [key])

  return { value, setValue, clear, restored: initialState.restored }
}
