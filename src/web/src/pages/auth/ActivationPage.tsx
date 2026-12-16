import { useQueryClient } from '@tanstack/react-query'
import { useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, useNavigate } from 'react-router'
import { ApiError } from '@/api/client'
import { refreshMe } from '@/auth/session'
import { useActivate, useActivationCheck } from '@/users/usersApi'
import { AuthShell } from './AuthShell'
import { Field, FormMessage, PrimaryButton } from './fields'

/** The token is in the fragment of the link: browsers never send it to a server, nor in a `Referer`. */
function tokenOfLocation(): string {
  return window.location.hash.replace(/^#/, '')
}

/**
 * `/activate#<token>` (10c-2): the person invited by an administrator, or whose second factor was reset, chooses the
 * password of their account, then goes on to the mandatory second-factor enrolment. A used, expired or unknown link
 * says so and sends to the sign-in page.
 */
export function ActivationPage() {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const client = useQueryClient()
  const [token] = useState(tokenOfLocation)
  const check = useActivationCheck(token)
  const activate = useActivate()
  const [password, setPassword] = useState('')
  const [confirm, setConfirm] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const mismatch = confirm !== password

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (password.length === 0 || mismatch) return
    activate.mutate(
      { token, password },
      {
        onSuccess: () => {
          // The token is spent: it leaves the address bar before anything else is shown.
          window.history.replaceState(null, '', '/activate')
          void refreshMe(client).then(() => navigate('/enroll', { replace: true }))
        },
      },
    )
  }

  if (token === '' || check.isError) {
    return (
      <AuthShell title={t('activation.title')}>
        <FormMessage tone="error">{t('activation.invalid')}</FormMessage>
        <Link to="/login" className="text-accent text-sm font-semibold">
          {t('activation.toLogin')}
        </Link>
      </AuthShell>
    )
  }

  if (check.isPending) {
    return (
      <AuthShell title={t('activation.title')}>
        <p role="status">{t('activation.loading')}</p>
      </AuthShell>
    )
  }

  let failure: string | null = null
  if (activate.error instanceof ApiError) {
    const codes = Object.entries(activate.error.errors)
    failure =
      activate.error.code === 'invalid_link'
        ? t('activation.invalid')
        : activate.error.status === 429
          ? t('auth.errors.tooMany')
          : codes.length > 0
            ? codes
                .map(([code, details]) =>
                  t(`setup.admin.errors.codes.${code}`, { defaultValue: details[0] ?? code }),
                )
                .join(' ')
            : t('auth.errors.generic')
  } else if (activate.isError) {
    failure = t('auth.errors.generic')
  }

  return (
    <AuthShell title={t('activation.title')}>
      <p className="text-sm">
        {t('activation.intro', { name: check.data.displayName ?? check.data.userName })}
      </p>
      <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
        <Field
          id="activation-user"
          label={t('auth.login.userName')}
          value={check.data.userName}
          autoComplete="username"
          readOnly
        />
        <Field
          id="activation-password"
          label={t('activation.password')}
          type="password"
          autoComplete="new-password"
          value={password}
          aria-invalid={submitted && password.length === 0}
          onChange={(event) => {
            setPassword(event.target.value)
          }}
        />
        <Field
          id="activation-confirm"
          label={t('activation.confirm')}
          type="password"
          autoComplete="new-password"
          value={confirm}
          aria-invalid={submitted && mismatch}
          onChange={(event) => {
            setConfirm(event.target.value)
          }}
        />
        {submitted && mismatch && (
          <p role="alert" className="text-danger -mt-2 text-xs">
            {t('activation.mismatch')}
          </p>
        )}
        <p className="text-muted-foreground text-xs">{t('activation.help')}</p>
        {failure !== null && <FormMessage tone="error">{failure}</FormMessage>}
        <PrimaryButton disabled={activate.isPending}>{t('activation.submit')}</PrimaryButton>
      </form>
    </AuthShell>
  )
}
