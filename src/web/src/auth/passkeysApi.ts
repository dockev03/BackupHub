import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiError, apiRequest } from '@/api/client'
import { refreshMe, type LoginStatus } from './session'
import {
  createPasskey,
  getPasskey,
  isCancelled,
  type CreationOptionsJson,
  type RequestOptionsJson,
} from './webauthn'

/** One passkey of the signed-in account (10c-1). `id`: the credential id, base64url. */
export interface Passkey {
  id: string
  name: string
  createdAt: string
  backedUp: boolean
}

/** `available`: the server accepts passkeys from this address (HTTPS and a host name, not an IP address). */
export interface PasskeyList {
  available: boolean
  max: number
  items: Passkey[]
}

export const passkeysQueryKey = ['auth', 'passkeys'] as const

export function usePasskeys() {
  return useQuery({
    queryKey: passkeysQueryKey,
    queryFn: ({ signal }) => apiRequest<PasskeyList>('/api/v1/auth/passkeys', { signal }),
  })
}

/** Why a passkey action failed, as a stable key of `passkeys.errors`. */
export type PasskeyFailure =
  | 'cancelled'
  | 'invalidCode'
  | 'locked'
  | 'unavailable'
  | 'limit'
  | 'exists'
  | 'invalidName'
  | 'expired'
  | 'rejected'
  | 'tooMany'
  | 'generic'

export function passkeyFailureOf(error: unknown): PasskeyFailure | null {
  if (error === null || error === undefined) return null
  if (isCancelled(error)) return 'cancelled'
  if (!(error instanceof ApiError)) return 'generic'
  switch (error.code) {
    case 'invalid_code':
    case 'code_required':
      return 'invalidCode'
    case 'locked_out':
      return 'locked'
    case 'passkeys_unavailable':
    case 'no_passkey':
      return 'unavailable'
    case 'passkey_limit':
      return 'limit'
    case 'passkey_exists':
      return 'exists'
    case 'invalid_name':
      return 'invalidName'
    case 'passkey_state_invalid':
      return 'expired'
    case 'invalid_credential':
      return 'rejected'
    default:
      break
  }
  if (error.status === 401) return 'rejected'
  if (error.status === 423) return 'locked'
  if (error.status === 429) return 'tooMany'
  return 'generic'
}

/** Adds a passkey: the TOTP code opens the ceremony, the browser creates the key, the server stores it. */
export function useAddPasskey() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: async ({ name, code }: { name: string; code: string }) => {
      const options = await apiRequest<CreationOptionsJson>('/api/v1/auth/passkeys/options', {
        method: 'POST',
        json: { code },
      })
      const credential = await createPasskey(options)
      return apiRequest<Passkey>('/api/v1/auth/passkeys', { method: 'POST', json: { name, credential } })
    },
    onSettled: () => client.invalidateQueries({ queryKey: passkeysQueryKey }),
  })
}

export function useRenamePasskey() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: ({ id, name }: { id: string; name: string }) =>
      apiRequest<Passkey>(`/api/v1/auth/passkeys/${encodeURIComponent(id)}`, {
        method: 'PATCH',
        json: { name },
      }),
    onSettled: () => client.invalidateQueries({ queryKey: passkeysQueryKey }),
  })
}

export function useRemovePasskey() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: ({ id, code }: { id: string; code: string }) =>
      apiRequest<undefined>(`/api/v1/auth/passkeys/${encodeURIComponent(id)}/remove`, {
        method: 'POST',
        json: { code },
      }),
    onSettled: () => client.invalidateQueries({ queryKey: passkeysQueryKey }),
  })
}

/** Second sign-in step with a passkey, in place of the TOTP code. Refreshes the session on success. */
export function usePasskeySignIn() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: async () => {
      const options = await apiRequest<RequestOptionsJson>('/api/v1/auth/login/passkey/options', {
        method: 'POST',
      })
      const credential = await getPasskey(options)
      return apiRequest<{ status: LoginStatus }>('/api/v1/auth/login/passkey', {
        method: 'POST',
        json: { credential },
      })
    },
    onSuccess: () => refreshMe(client),
  })
}
