import { safeStorage } from '@/lib/storage'

export const setupSteps = ['language', 'admin', 'totp', 'url', 'brand', 'destination'] as const
export type SetupStep = (typeof setupSteps)[number]

const storageKey = 'bh-setup-step'

/** The wizard step reached, kept so a reload resumes it (the step name only, nothing secret). */
export const setupProgress = {
  read(): SetupStep | undefined {
    const saved = safeStorage.get(storageKey)
    return setupSteps.find((step) => step === saved)
  },
  write(step: SetupStep): void {
    safeStorage.set(storageKey, step)
  },
  clear(): void {
    try {
      window.localStorage.removeItem(storageKey)
    } catch {
      // Nothing was stored.
    }
  },
}
