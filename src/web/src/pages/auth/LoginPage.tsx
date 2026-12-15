import { useQueryClient } from '@tanstack/react-query'
import { useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { Navigate, useNavigate, useSearchParams } from 'react-router'
import { safeReturnTo } from '@/auth/returnTo'
import { refreshMe, useLogin } from '@/auth/session'
import { useSetupStatus } from '@/pages/setup/setupApi'
import { AuthShell } from './AuthShell'
import { signInErrorKey, carryReturnTo } from './signIn'
import { Field, FormMessage, PrimaryButton } from './fields'

/** Step 1: user name and password. */
export function LoginPage() {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const client = useQueryClient()
  const [params] = useSearchParams()
  const login = useLogin()
  // A server with no account yet sends the visitor to the first-run wizard (404 once an account exists).
  const setup = useSetupStatus()
  const [userName, setUserName] = useState('')
  const [password, setPassword] = useState('')

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    login.mutate(
      { userName, password },
      {
        onSuccess: ({ status, passkey }) => {
          if (status === 'twoFactorRequired') {
            void navigate(`/login/2fa${carryReturnTo(params)}`, { state: { passkey: passkey === true } })
            return
          }
          // Password accepted but no second factor yet (or already signed in): read the session, then go on.
          void refreshMe(client).then(() =>
            navigate(status === 'signedIn' ? safeReturnTo(params.get('returnTo')) : '/enroll'),
          )
        },
      },
    )
  }

  if (setup.isSuccess) {
    return <Navigate to="/setup" replace />
  }

  return (
    <AuthShell title={t('auth.login.title')}>
      <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
        {params.get('expired') === '1' && <FormMessage tone="info">{t('auth.expired')}</FormMessage>}
        <Field
          id="login-user"
          label={t('auth.login.userName')}
          autoComplete="username"
          autoCapitalize="none"
          autoCorrect="off"
          spellCheck={false}
          required
          value={userName}
          onChange={(event) => {
            setUserName(event.target.value)
          }}
        />
        <Field
          id="login-password"
          label={t('auth.login.password')}
          type="password"
          autoComplete="current-password"
          required
          value={password}
          onChange={(event) => {
            setPassword(event.target.value)
          }}
        />
        {login.isError && (
          <FormMessage tone="error">{t(`auth.errors.${signInErrorKey(login.error)}`)}</FormMessage>
        )}
        <PrimaryButton disabled={login.isPending || userName.length === 0 || password.length === 0}>
          {t('auth.login.submit')}
        </PrimaryButton>
      </form>
      <p className="text-muted-foreground text-xs">{t('auth.login.hint')}</p>
    </AuthShell>
  )
}
