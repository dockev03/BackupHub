import { useNavigate } from 'react-router'
import { useTranslation } from 'react-i18next'
import { useLogout } from '@/auth/session'
import { AuthShell } from './AuthShell'
import { FormMessage } from './fields'

/**
 * Placeholder for the mandatory second-factor enrolment, built in sub-step 1d-2. It exists so that a password-only
 * session lands on a clear screen (and can sign out) instead of a blank page.
 */
export function EnrollmentPage() {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const logout = useLogout()
  return (
    <AuthShell title={t('auth.enroll.title')}>
      <FormMessage tone="info">{t('auth.enroll.pending')}</FormMessage>
      <button
        type="button"
        className="text-muted-foreground self-start text-sm"
        onClick={() => {
          logout.mutate(undefined, { onSettled: () => void navigate('/login', { replace: true }) })
        }}
      >
        {t('actions.signOut')}
      </button>
    </AuthShell>
  )
}
