import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'
import { setPendingRecoveryCodes } from './recoveryCodes'
import { refreshMe } from './session'

/** POST /api/v1/auth/2fa/setup: the otpauth URI (the QR code is drawn client-side from it) and the shared key. */
export interface TwoFactorSetup {
  sharedKey: string
  authenticatorUri: string
}

export const twoFactorSetupKey = ['auth', '2fa-setup'] as const

/**
 * Asks the server for a key once per enrolment. Every call makes a fresh key (a key shown earlier stops being valid),
 * so the answer is never refetched on its own: not on focus, not on reconnect, not on remount.
 */
export function useTwoFactorSetup() {
  return useQuery({
    queryKey: twoFactorSetupKey,
    queryFn: ({ signal }) => apiRequest<TwoFactorSetup>('/api/v1/auth/2fa/setup', { method: 'POST', signal }),
    staleTime: Infinity,
    retry: false,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  })
}

/** POST /api/v1/auth/2fa/verify: turns the second factor on and returns the recovery codes (shown once). */
export function useVerifyTwoFactor() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (code: string) =>
      apiRequest<{ recoveryCodes: string[] }>('/api/v1/auth/2fa/verify', { method: 'POST', json: { code } }),
    onSuccess: async ({ recoveryCodes }) => {
      // Before the session is read again: the guard lets the codes screen stay while codes are pending.
      setPendingRecoveryCodes(recoveryCodes)
      client.removeQueries({ queryKey: twoFactorSetupKey })
      await refreshMe(client)
    },
  })
}
