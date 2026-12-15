import { useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { KeyRound } from 'lucide-react'
import { Link, useLocation, useNavigate, useSearchParams } from 'react-router'
import { ApiError } from '@/api/client'
import { passkeyFailureOf, usePasskeySignIn } from '@/auth/passkeysApi'
import { safeReturnTo } from '@/auth/returnTo'
import { useSecondFactor } from '@/auth/session'
import { isWebAuthnSupported } from '@/auth/webauthn'
import { AuthShell } from './AuthShell'
import { Field, FormMessage, PrimaryButton } from './fields'
import { carryReturnTo } from './signIn'

/**
 * Step 2: the TOTP code or, with `method="recovery"`, a recovery code. A wrong code and a lapsed password step both
 * answer 401, so the message covers both and points back to step 1. When the password step said the account has a
 * passkey usable here, a passkey can replace the TOTP code (10c-1).
 */
export function SecondFactorPage({ method }: { method: 'totp' | 'recovery' }) {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const [params] = useSearchParams()
  const verify = useSecondFactor(method)
  const [code, setCode] = useState('')
  const recovery = method === 'recovery'
  const carry = carryReturnTo(params)
  const location = useLocation()
  const passkeySignIn = usePasskeySignIn()
  const offersPasskey =
    !recovery && (location.state as { passkey?: boolean } | null)?.passkey === true && isWebAuthnSupported()
  const passkeyFailure = passkeyFailureOf(passkeySignIn.error)

  function onPasskey() {
    passkeySignIn.mutate(undefined, {
      onSuccess: () => {
        void navigate(safeReturnTo(params.get('returnTo')), { replace: true })
      },
    })
  }

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    verify.mutate(code.trim(), {
      onSuccess: () => {
        void navigate(safeReturnTo(params.get('returnTo')), { replace: true })
      },
    })
  }

  const status = verify.error instanceof ApiError ? verify.error.status : undefined
  let errorKey: 'invalidCode' | 'locked' | 'tooMany' | 'generic' = 'generic'
  if (status === 401 || status === 400) errorKey = 'invalidCode'
  else if (status === 423) errorKey = 'locked'
  else if (status === 429) errorKey = 'tooMany'

  return (
    <AuthShell title={t(recovery ? 'auth.recovery.title' : 'auth.totp.title')}>
      <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
        <p className="text-muted-foreground text-sm">
          {t(recovery ? 'auth.recovery.help' : 'auth.totp.help')}
        </p>
        <Field
          id="second-factor-code"
          label={t(recovery ? 'auth.recovery.code' : 'auth.totp.code')}
          autoComplete="one-time-code"
          inputMode={recovery ? 'text' : 'numeric'}
          autoCapitalize="none"
          autoCorrect="off"
          spellCheck={false}
          autoFocus
          required
          value={code}
          onChange={(event) => {
            setCode(event.target.value)
          }}
        />
        {verify.isError && <FormMessage tone="error">{t(`auth.errors.${errorKey}`)}</FormMessage>}
        <PrimaryButton disabled={verify.isPending || code.trim().length === 0}>
          {t('auth.verify')}
        </PrimaryButton>
      </form>
      {offersPasskey && (
        <div className="flex flex-col gap-3">
          <p className="text-muted-foreground text-center text-xs">{t('auth.passkey.or')}</p>
          <button
            type="button"
            onClick={onPasskey}
            disabled={passkeySignIn.isPending}
            className="bg-surface-2 text-foreground rounded-pill flex items-center justify-center gap-2 px-5 py-3 text-sm font-semibold transition-opacity disabled:opacity-60"
          >
            <KeyRound aria-hidden className="size-4" />
            {t('auth.passkey.use')}
          </button>
          {passkeyFailure !== null && (
            <FormMessage tone="error">{t(`passkeys.errors.${passkeyFailure}`)}</FormMessage>
          )}
        </div>
      )}
      <nav className="flex flex-col gap-2 text-sm">
        <Link
          to={recovery ? `/login/2fa${carry}` : `/login/recovery${carry}`}
          className="text-accent font-medium"
        >
          {t(recovery ? 'auth.recovery.useTotp' : 'auth.totp.useRecovery')}
        </Link>
        <Link to={`/login${carry}`} className="text-muted-foreground">
          {t('auth.backToLogin')}
        </Link>
      </nav>
    </AuthShell>
  )
}
