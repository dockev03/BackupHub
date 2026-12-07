import { useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { useTwoFactorSetup, useVerifyTwoFactor } from '@/auth/enrollment'
import { clearPendingRecoveryCodes, usePendingRecoveryCodes } from '@/auth/recoveryCodes'
import { QrCode } from '@/components/QrCode'
import { Field, FormMessage, PrimaryButton } from './fields'
import { RecoveryCodesView } from './RecoveryCodesView'

/** The key in groups of four, easier to type into an authenticator app. */
function groupKey(key: string): string {
  return key
    .replace(/\s+/g, '')
    .replace(/(.{4})/g, '$1 ')
    .trim()
}

/**
 * Mandatory second-factor enrolment: QR code (drawn here from the otpauth URI), then the first code, then the recovery
 * codes, shown once. Used by the `/enroll` page and by the first-run wizard; `onDone` runs once the codes are kept.
 */
export function EnrollmentFlow({ onDone }: { onDone: () => void }) {
  const { t } = useTranslation()
  const codes = usePendingRecoveryCodes()
  const setup = useTwoFactorSetup()
  const verify = useVerifyTwoFactor()
  const [code, setCode] = useState('')

  if (codes.length > 0) {
    return (
      <RecoveryCodesView
        codes={codes}
        onAcknowledge={() => {
          clearPendingRecoveryCodes()
          onDone()
        }}
      />
    )
  }

  if (setup.isPending) {
    return (
      <p role="status" className="text-muted-foreground text-sm">
        {t('auth.loading')}
      </p>
    )
  }
  if (setup.isError) {
    return (
      <div className="flex flex-col gap-3">
        <FormMessage tone="error">{t('auth.enroll.setupFailed')}</FormMessage>
        <PrimaryButton type="button" onClick={() => void setup.refetch()}>
          {t('auth.retry')}
        </PrimaryButton>
      </div>
    )
  }

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    verify.mutate(code.trim())
  }

  const status = verify.error instanceof ApiError ? verify.error.status : undefined
  let errorKey: 'invalidCode' | 'tooMany' | 'generic' = 'generic'
  if (status === 400) errorKey = 'invalidCode'
  else if (status === 429) errorKey = 'tooMany'

  return (
    <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
      <p className="text-sm">{t('auth.enroll.scan')}</p>
      <QrCode
        value={setup.data.authenticatorUri}
        label={t('auth.enroll.qrLabel')}
        className="mx-auto size-52 rounded-xl"
      />
      <div className="flex flex-col gap-1">
        <span className="text-muted-foreground text-xs">{t('auth.enroll.manualKey')}</span>
        <code
          data-testid="shared-key"
          className="bg-surface-2 rounded-xl px-3 py-2 font-mono text-sm break-all"
        >
          {groupKey(setup.data.sharedKey)}
        </code>
      </div>
      <Field
        id="enroll-code"
        label={t('auth.enroll.code')}
        autoComplete="one-time-code"
        inputMode="numeric"
        autoCapitalize="none"
        spellCheck={false}
        required
        value={code}
        onChange={(event) => {
          setCode(event.target.value)
        }}
      />
      {verify.isError && <FormMessage tone="error">{t(`auth.enroll.errors.${errorKey}`)}</FormMessage>}
      <PrimaryButton disabled={verify.isPending || code.trim().length === 0}>
        {t('auth.enroll.submit')}
      </PrimaryButton>
    </form>
  )
}
