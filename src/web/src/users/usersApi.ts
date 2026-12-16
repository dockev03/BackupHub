import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'

export type UserRole = 'Admin' | 'Viewer'

export const userRoles: readonly UserRole[] = ['Admin', 'Viewer']

/** `pending`: the activation link was not used yet (new account or second factor reset). */
export type UserStatus = 'active' | 'pending' | 'disabled'

export interface User {
  id: string
  userName: string
  displayName: string | null
  role: UserRole
  status: UserStatus
  twoFactorEnabled: boolean
  createdAt: string
  lastLoginAt: string | null
  disabledAt: string | null
  activationExpiresAt: string | null
  /** The signed-in administrator: their own account cannot be changed here. */
  isSelf: boolean
}

/** Answer to an invitation, a second-factor reset or a new link: the token is shown once, never cached. */
export interface ActivationLink {
  user: User
  token: string
  expiresAt: string
}

export interface InviteInput {
  userName: string
  displayName: string
  role: UserRole
  code: string
}

/** The actions on another account; each asks the administrator's current TOTP code (10c-2). */
export type UserAction = 'role' | 'disable' | 'enable' | 'reset-2fa' | 'activation'

const base = '/api/v1/users'
const usersKey = ['users'] as const

/** The link the administrator passes on: the token stays in the fragment, never sent to a server or a log. */
export function activationUrl(token: string, origin: string = window.location.origin): string {
  return `${origin}/activate#${token}`
}

export function useUsers() {
  return useQuery({
    queryKey: usersKey,
    queryFn: ({ signal }) => apiRequest<User[]>(base, { signal }),
  })
}

export function useInviteUser() {
  const client = useQueryClient()
  return useMutation({
    gcTime: 0,
    mutationFn: (input: InviteInput) => apiRequest<ActivationLink>(base, { method: 'POST', json: input }),
    onSuccess: () => client.invalidateQueries({ queryKey: usersKey }),
  })
}

export function useUserAction() {
  const client = useQueryClient()
  return useMutation({
    gcTime: 0,
    mutationFn: ({
      id,
      action,
      code,
      role,
    }: {
      id: string
      action: UserAction
      code: string
      role?: UserRole
    }) =>
      action === 'role'
        ? apiRequest<User>(`${base}/${id}/role`, { method: 'PUT', json: { role, code } })
        : apiRequest<User | ActivationLink>(`${base}/${id}/${action}`, { method: 'POST', json: { code } }),
    onSuccess: () => client.invalidateQueries({ queryKey: usersKey }),
  })
}

export function isActivationLink(value: unknown): value is ActivationLink {
  return typeof value === 'object' && value !== null && 'token' in value
}

/** Who the activation link belongs to, before the password is chosen. */
export function useActivationCheck(token: string) {
  return useQuery({
    queryKey: ['activation', token],
    enabled: token !== '',
    retry: false,
    gcTime: 0,
    queryFn: ({ signal }) =>
      apiRequest<{ userName: string; displayName: string | null }>('/api/v1/activation/check', {
        method: 'POST',
        json: { token },
        signal,
      }),
  })
}

export function useActivate() {
  return useMutation({
    mutationFn: ({ token, password }: { token: string; password: string }) =>
      apiRequest<{ status: string }>('/api/v1/activation', { method: 'POST', json: { token, password } }),
  })
}
