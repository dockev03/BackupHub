import { ApiError } from '@/api/client'
import { safeReturnTo } from '@/auth/returnTo'

/** The `auth.errors.*` key for a failed sign-in step. The server decides; the front only translates the status. */
export function signInErrorKey(error: unknown): 'invalid' | 'locked' | 'tooMany' | 'disabled' | 'generic' {
  if (error instanceof ApiError) {
    // Said only after the right password (10c-2): the account exists and an administrator disabled it.
    if (error.status === 403 && error.code === 'account_disabled') return 'disabled'
    if (error.status === 401 || error.status === 400) return 'invalid'
    if (error.status === 423) return 'locked'
    if (error.status === 429) return 'tooMany'
  }
  return 'generic'
}

/** Query string kept across the sign-in steps (the page asked for before the redirect). */
export function carryReturnTo(params: URLSearchParams): string {
  const returnTo = safeReturnTo(params.get('returnTo'))
  return returnTo === '/' ? '' : `?returnTo=${encodeURIComponent(returnTo)}`
}
