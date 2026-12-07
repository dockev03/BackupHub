import { useQueryClient } from '@tanstack/react-query'
import { useEffect, useRef, type ReactNode } from 'react'
import { useTranslation } from 'react-i18next'
import { Navigate, Outlet, useLocation } from 'react-router'
import { setUnauthorizedHandler } from '@/api/client'
import { usePendingRecoveryCodes } from './recoveryCodes'
import { defaultReturnTo, safeReturnTo } from './returnTo'
import { meQueryKey, useMe } from './session'

function Loading() {
  const { t } = useTranslation()
  return (
    <p role="status" className="text-muted-foreground p-6 text-sm">
      {t('auth.loading')}
    </p>
  )
}

function LoadFailed({ onRetry }: { onRetry: () => void }) {
  const { t } = useTranslation()
  return (
    <div role="alert" className="mx-auto flex max-w-md flex-col items-start gap-3 p-6 text-sm">
      <p>{t('auth.sessionCheckFailed')}</p>
      <button
        type="button"
        onClick={onRetry}
        className="bg-ink text-ink-foreground rounded-pill px-4 py-2 font-medium"
      >
        {t('auth.retry')}
      </button>
    </div>
  )
}

/** Where a signed-out visitor goes, remembering the page asked for. */
function loginTarget(pathname: string, search: string): string {
  const returnTo = safeReturnTo(pathname + search)
  const params = new URLSearchParams()
  if (sessionExpired) {
    params.set('expired', '1')
  }
  if (returnTo !== defaultReturnTo) {
    params.set('returnTo', returnTo)
  }
  const query = params.toString()
  return query.length === 0 ? '/login' : `/login?${query}`
}

/** Routes of the application: a fully signed-in session (password and second factor), otherwise redirected. */
export function RequireAuth({ children }: { children?: ReactNode }) {
  const me = useMe()
  const location = useLocation()
  if (me.isPending) {
    return <Loading />
  }
  if (me.isError) {
    return <LoadFailed onRetry={() => void me.refetch()} />
  }
  if (me.data === null) {
    return <Navigate to={loginTarget(location.pathname, location.search)} replace />
  }
  if (!me.data.secondFactorVerified) {
    // Signed in with the password only: the server lets this session do nothing but enrol the second factor.
    return <Navigate to="/enroll" replace />
  }
  return children ?? <Outlet />
}

/** The enrolment screen: a password-only session. A fully signed-in one has nothing to enrol. */
export function RequireEnrollment({ children }: { children: ReactNode }) {
  const me = useMe()
  // Just enrolled: the session is complete but the recovery codes are still on screen, once.
  const codesPending = usePendingRecoveryCodes().length > 0
  if (me.isPending) {
    return <Loading />
  }
  if (me.isError) {
    return <LoadFailed onRetry={() => void me.refetch()} />
  }
  if (me.data === null) {
    return <Navigate to="/login" replace />
  }
  if (me.data.secondFactorVerified && !codesPending) {
    return <Navigate to={defaultReturnTo} replace />
  }
  return children
}

/** Sign-in screens: someone already signed in goes on to the page they asked for. */
export function RedirectIfSignedIn({ children }: { children: ReactNode }) {
  const me = useMe()
  const location = useLocation()
  if (me.isPending) {
    return <Loading />
  }
  if (me.data?.secondFactorVerified === true) {
    return <Navigate to={safeReturnTo(new URLSearchParams(location.search).get('returnTo'))} replace />
  }
  return children
}

/** Set by the 401 handler, consumed by the guard when it redirects: it says why the person is sent to sign in. */
let sessionExpired = false

/**
 * Session expired: an authenticated call got 401. The cached identity is dropped; the guard then redirects to the
 * sign-in page with the current page as `returnTo` and `expired=1`. Drafts kept by `useDraft` are restored once the
 * person is back on that page.
 */
export function SessionExpiredWatcher() {
  const client = useQueryClient()
  const location = useLocation()
  // Read at call time: the handler is registered once, the page changes.
  const current = useRef(location)
  useEffect(() => {
    current.current = location
    if (location.pathname === '/login' || location.pathname.startsWith('/login/')) {
      // Arrived on the sign-in page: the explanation has been given (or will be, by this very page).
      sessionExpired = false
    }
  }, [location])
  useEffect(
    () =>
      setUnauthorizedHandler(() => {
        const { pathname } = current.current
        if (pathname === '/login' || pathname.startsWith('/login/')) {
          return
        }
        sessionExpired = true
        client.setQueryData(meQueryKey, null)
      }),
    [client],
  )
  return null
}
