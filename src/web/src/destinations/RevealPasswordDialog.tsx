import { useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { ReauthCodeField } from '@/components/ReauthCodeField'
import { Dialog } from '@/components/ui/dialog'
import { RepositoryPasswordDialog } from '@/jobs/RepositoryPasswordDialog'
import { codeOf, isCodeComplete, reauthFailureOf } from '@/lib/totpCode'
import { FormMessage } from '@/pages/auth/fields'
import { useRevealRepositoryPassword, type RepositoryStorage } from './destinationsApi'

/**
 * Reveals the password of a repository again (SECURITY.md S1, S5, S7): the administrator gives their current TOTP
 * code, the server audits the attempt. The password lives only in the state of this dialog and goes with it, so
 * opening it again asks for a new code.
 */
export function RevealPasswordDialog({
  repository,
  agentName,
  onClose,
}: {
  repository: RepositoryStorage
  agentName: string
  onClose: () => void
}) {
  const { t } = useTranslation()
  const reveal = useRevealRepositoryPassword()
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const [password, setPassword] = useState<string | null>(null)

  if (password !== null) {
    return (
      <RepositoryPasswordDialog
        repository={{ id: repository.repositoryId, path: repository.path, password }}
        onClose={onClose}
      />
    )
  }

  const failure = reauthFailureOf(reveal.error)
  const unreadable = reveal.error instanceof ApiError && reveal.error.code === 'password_unreadable'

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (!isCodeComplete(code)) return
    reveal.mutate(
      { repositoryId: repository.repositoryId, code: codeOf(code) },
      {
        onSuccess: (answer) => {
          setPassword(answer.password)
          // Detaches the finished call: with `gcTime: 0`, the mutation cache forgets the password at once.
          reveal.reset()
        },
        // A code is never kept for another try.
        onSettled: () => {
          setCode('')
          setSubmitted(false)
        },
      },
    )
  }

  let message: string | null = null
  if (failure !== null) message = t(`reauth.errors.${failure}`)
  else if (unreadable) message = t('destinations.reveal.unreadable')
  else if (reveal.isError) message = t('destinations.reveal.failed')

  return (
    <Dialog
      title={t('destinations.reveal.title', { agent: agentName })}
      onClose={onClose}
      busy={reveal.isPending}
    >
      <form noValidate onSubmit={onSubmit} className="flex flex-col gap-4">
        <p className="text-sm">{t('destinations.reveal.body')}</p>
        <ReauthCodeField value={code} onChange={setCode} invalid={submitted && !isCodeComplete(code)} />
        {message !== null && <FormMessage tone="error">{message}</FormMessage>}
        <div className="flex flex-wrap gap-2">
          <button type="submit" className={primaryButtonClass} disabled={reveal.isPending}>
            {t('destinations.reveal.submit')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={reveal.isPending}
            onClick={onClose}
          >
            {t('destinations.cancel')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}
