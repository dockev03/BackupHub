import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { ApiError, apiRequest } from '@/api/client'
import { brandQueryKey } from '@/brand/queryKey'
import { clearAllDrafts } from './useDraft'

/** GET /api/v1/auth/me. The server is the source of truth: the front only reads this answer. */
export interface Me {
  id: string
  userName: string
  displayName: string | null
  roles: readonly string[]
  twoFactorEnabled: boolean
  secondFactorVerified: boolean
  /** The server runs in plain HTTP mode (AllowInsecureHttp): a warning banner is shown. */
  insecureHttp: boolean
}

export type LoginStatus = 'twoFactorRequired' | 'twoFactorEnrollmentRequired' | 'signedIn'

export const meQueryKey = ['auth', 'me'] as const

/** `null` when nobody is signed in (401 on this probe is an answer, not an error). */
async function fetchMe(signal?: AbortSignal): Promise<Me | null> {
  try {
    return await apiRequest<Me>('/api/v1/auth/me', { signal })
  } catch (error) {
    if (error instanceof ApiError && error.status === 401) {
      return null
    }
    throw error
  }
}

export function useMe() {
  return useQuery({
    queryKey: meQueryKey,
    queryFn: ({ signal }) => fetchMe(signal),
    staleTime: 60_000,
    retry: false,
  })
}

/** Reads the session again, so a guard never decides on the state from before a sign-in step. */
export function refreshMe(client: QueryClient): Promise<Me | null> {
  return client.query({ queryKey: meQueryKey, queryFn: ({ signal }) => fetchMe(signal), staleTime: 0 })
}

export function useLogin() {
  return useMutation({
    mutationFn: (credentials: { userName: string; password: string }) =>
      // `passkey`: with twoFactorRequired, the account has a passkey usable from this address (10c-1).
      apiRequest<{ status: LoginStatus; passkey?: boolean }>('/api/v1/auth/login', {
        method: 'POST',
        json: credentials,
      }),
  })
}

/** Second step: a TOTP code (`method: 'totp'`) or a recovery code (`'recovery'`). Refreshes the session on success. */
export function useSecondFactor(method: 'totp' | 'recovery') {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (code: string) =>
      apiRequest<{ status: LoginStatus }>(
        method === 'totp' ? '/api/v1/auth/login/2fa' : '/api/v1/auth/login/recovery',
        {
          method: 'POST',
          json: { code },
        },
      ),
    onSuccess: () => refreshMe(client),
  })
}

export function useLogout() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: () => apiRequest<undefined>('/api/v1/auth/logout', { method: 'POST' }),
    onSettled: () => {
      clearAllDrafts()
      // Nothing cached for the previous person survives, except the public brand.
      client.removeQueries({ predicate: (query) => query.queryKey[0] !== brandQueryKey[0] })
      client.setQueryData(meQueryKey, null)
    },
  })
}
