import { useSyncExternalStore } from 'react'

/**
 * Recovery codes just issued, held in memory only until the person confirms they kept them. They are shown once:
 * never in the query cache, never in storage, never in a URL. A page reload drops them (new ones can be generated).
 */
let pending: readonly string[] = []
const listeners = new Set<() => void>()

function emit() {
  for (const listener of listeners) {
    listener()
  }
}

export function setPendingRecoveryCodes(codes: readonly string[]): void {
  pending = codes
  emit()
}

export function clearPendingRecoveryCodes(): void {
  pending = []
  emit()
}

export function usePendingRecoveryCodes(): readonly string[] {
  return useSyncExternalStore(
    (listener) => {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    () => pending,
  )
}
