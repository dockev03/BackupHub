import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Navigate, useNavigate } from 'react-router'
import { usePendingRecoveryCodes } from '@/auth/recoveryCodes'
import { useMe } from '@/auth/session'
import { cn } from '@/lib/utils'
import { AuthShell } from '@/pages/auth/AuthShell'
import { EnrollmentFlow } from '@/pages/auth/EnrollmentFlow'
import { setupProgress, setupSteps, type SetupStep } from './setupStep'
import { useSetupStatus } from './setupApi'
import { AdminStep, BrandStep, DestinationStep, LanguageStep, UrlStep } from './steps'

/**
 * First-run wizard (W06): language, administrator, second factor, public URL, brand, first destination. Public route: open while the
 * server has no account (`/setup/status`), then 404 and the wizard only continues for the session it opened.
 * The steps after the administrator use the regular authenticated endpoints.
 */
export function SetupPage() {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const status = useSetupStatus()
  const me = useMe()
  const codesPending = usePendingRecoveryCodes().length > 0
  const [chosen, setChosen] = useState<SetupStep | null>(null)

  if (status.isPending || me.isPending) {
    return (
      <AuthShell title={t('setup.title')}>
        <p role="status">{t('auth.loading')}</p>
      </AuthShell>
    )
  }

  const user = me.data ?? null
  // Open while the server has no account; once the administrator exists (a session is open), the wizard goes on.
  const open = status.isSuccess && user === null
  const verified = user?.secondFactorVerified === true

  let step: SetupStep
  if (open) {
    // No account yet: only the first two steps exist.
    step = chosen === 'admin' ? 'admin' : 'language'
  } else if (user === null) {
    // Setup is over and nobody is signed in: back to the regular sign-in.
    return <Navigate to="/login" replace />
  } else {
    step = chosen ?? setupProgress.read() ?? 'totp'
    if (!verified) {
      step = 'totp'
    } else if (step === 'language' || step === 'admin' || (step === 'totp' && !codesPending)) {
      // Second factor done and codes kept (or lost by a reload): on to the next step.
      step = 'url'
    }
  }

  function go(next: SetupStep) {
    setupProgress.write(next)
    setChosen(next)
  }

  function finish() {
    setupProgress.clear()
    void navigate('/', { replace: true })
  }

  let content
  switch (step) {
    case 'language':
      content = (
        <LanguageStep
          onNext={() => {
            go('admin')
          }}
        />
      )
      break
    case 'admin':
      content = (
        <AdminStep
          onDone={() => {
            go('totp')
          }}
        />
      )
      break
    case 'totp':
      content = (
        <EnrollmentFlow
          onDone={() => {
            go('url')
          }}
        />
      )
      break
    case 'url':
      content = (
        <UrlStep
          onNext={() => {
            go('brand')
          }}
        />
      )
      break
    case 'brand':
      content = (
        <BrandStep
          onDone={() => {
            go('destination')
          }}
        />
      )
      break
    case 'destination':
      content = <DestinationStep onDone={finish} />
      break
  }

  const index = setupSteps.indexOf(step)
  return (
    <AuthShell title={t(`setup.steps.${step}`)} wide>
      <ol aria-label={t('setup.progress')} className="flex gap-1.5">
        {setupSteps.map((name, position) => (
          <li
            key={name}
            aria-current={name === step ? 'step' : undefined}
            className={cn('h-1.5 flex-1 rounded-full', position <= index ? 'bg-accent' : 'bg-surface-2')}
          >
            <span className="sr-only">{t(`setup.steps.${name}`)}</span>
          </li>
        ))}
      </ol>
      {content}
    </AuthShell>
  )
}
