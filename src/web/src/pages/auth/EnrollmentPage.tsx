import { useQueryClient } from '@tanstack/react-query'
import { useTranslation } from 'react-i18next'
import { useNavigate } from 'react-router'
import { useLogout } from '@/auth/session'
import { AuthShell } from './AuthShell'
import { EnrollmentFlow } from './EnrollmentFlow'

/** Mandatory second-factor enrolment for a session opened with the password only. */
export function EnrollmentPage() {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const client = useQueryClient()
  const logout = useLogout()
  return (
    <AuthShell title={t('auth.enroll.title')}>
      <p className="text-muted-foreground text-sm">{t('auth.enroll.intro')}</p>
      <EnrollmentFlow
        onDone={() => {
          // Codes kept: the session is already complete, the guard lets the person into the application.
          void client.invalidateQueries({ queryKey: ['auth', 'me'] })
          void navigate('/', { replace: true })
        }}
      />
      <button
        type="button"
        className="text-muted-foreground self-start text-sm"
        onClick={() => {
          logout.mutate(undefined, {
            onSettled: () => {
              void navigate('/login', { replace: true })
            },
          })
        }}
      >
        {t('actions.signOut')}
      </button>
    </AuthShell>
  )
}
