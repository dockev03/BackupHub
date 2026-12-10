import { ExternalLink, Loader2 } from 'lucide-react'
import { useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { primaryButtonClass } from '@/agents/controls'
import { FormMessage, inputClass } from '@/pages/auth/fields'
import {
  useOAuthAvailability,
  useSetDestinationToken,
  useStartOAuth,
  type Destination,
} from './destinationsApi'

type Mode = 'integrated' | 'paste'

/**
 * Gives a destination its token. The integrated flow (redirect to Google and back) is the default when the server
 * says it can run; otherwise the fallback is the default: the administrator runs `rclone authorize` on their own
 * computer and pastes what it prints. Both paths end in a `Connected` destination (`onConnected`).
 */
export function AuthorizeStep({
  destination,
  onConnected,
  onLeave,
}: {
  destination: Destination
  onConnected: (destination: Destination) => void
  /** Called just before the browser leaves for Google (the caller may drop what would not survive the trip). */
  onLeave?: (() => void) | undefined
}) {
  const { t } = useTranslation()
  const availability = useOAuthAvailability()
  const [chosen, setChosen] = useState<Mode | null>(null)

  if (availability.isPending) {
    return <p role="status">{t('destinations.loading')}</p>
  }

  // An availability that cannot be read leaves the fallback, which needs nothing from the server configuration.
  const integratedAvailable = availability.data?.available === true
  const mode: Mode = chosen ?? (integratedAvailable ? 'integrated' : 'paste')

  return (
    <div className="flex flex-col gap-4">
      {!integratedAvailable && (
        <FormMessage tone="info">
          {t(`destinations.authorize.unavailable.${availability.data?.reason ?? 'unknown'}`, {
            defaultValue: t('destinations.authorize.unavailable.unknown'),
          })}
        </FormMessage>
      )}
      {mode === 'integrated' ? (
        <IntegratedFlow destination={destination} onLeave={onLeave} />
      ) : (
        <PasteFlow destination={destination} onConnected={onConnected} />
      )}
      {integratedAvailable && (
        <button
          type="button"
          className="text-muted-foreground self-start text-xs underline"
          onClick={() => {
            setChosen(mode === 'integrated' ? 'paste' : 'integrated')
          }}
        >
          {t(
            mode === 'integrated'
              ? 'destinations.authorize.usePaste'
              : 'destinations.authorize.useIntegrated',
          )}
        </button>
      )}
    </div>
  )
}

function IntegratedFlow({
  destination,
  onLeave,
}: {
  destination: Destination
  onLeave: (() => void) | undefined
}) {
  const { t } = useTranslation()
  const start = useStartOAuth()

  function go() {
    start.mutate(destination.id, {
      onSuccess: ({ authorizationUrl }) => {
        onLeave?.()
        window.location.assign(authorizationUrl)
      },
    })
  }

  return (
    <div className="flex flex-col gap-3">
      <p className="text-sm">{t('destinations.authorize.integratedHelp')}</p>
      {start.isError && (
        <FormMessage tone="error">
          {start.error instanceof ApiError && start.error.code === 'oauth_unavailable'
            ? t('destinations.authorize.unavailable.unknown')
            : t('destinations.errors.generic')}
        </FormMessage>
      )}
      <button
        type="button"
        className={`${primaryButtonClass} self-start`}
        disabled={start.isPending}
        onClick={go}
      >
        {start.isPending ? (
          <Loader2 aria-hidden className="mr-1.5 inline size-4 animate-spin align-text-bottom" />
        ) : (
          <ExternalLink aria-hidden className="mr-1.5 inline size-4 align-text-bottom" />
        )}
        {t('destinations.authorize.start')}
      </button>
    </div>
  )
}

function PasteFlow({
  destination,
  onConnected,
}: {
  destination: Destination
  onConnected: (destination: Destination) => void
}) {
  const { t } = useTranslation()
  const save = useSetDestinationToken()
  const [token, setToken] = useState('')
  // The secret is never shown back by the API: the command carries a placeholder the administrator replaces.
  const command = `rclone authorize "drive" "${destination.clientId}" "<client_secret>"`

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    save.mutate({ id: destination.id, token }, { onSuccess: onConnected })
  }

  // The server explains a refused token in English: the UI shows its own text for the case, never the server's.
  const tokenRefused = save.error instanceof ApiError && save.error.status === 400

  return (
    <form onSubmit={onSubmit} className="flex flex-col gap-3" noValidate>
      <ol className="flex list-decimal flex-col gap-2 pl-5 text-sm">
        <li>{t('destinations.authorize.paste.step1')}</li>
        <li>
          {t('destinations.authorize.paste.step2')}
          <code
            data-testid="authorize-command"
            className="bg-surface-2 mt-1 block overflow-x-auto rounded-xl px-3 py-2 font-mono text-xs break-all whitespace-pre-wrap"
          >
            {command}
          </code>
        </li>
        <li>{t('destinations.authorize.paste.step3')}</li>
      </ol>
      <label className="flex flex-col gap-1.5 text-sm font-medium">
        {t('destinations.authorize.paste.label')}
        <textarea
          className={`${inputClass} min-h-28 font-mono text-xs`}
          value={token}
          maxLength={8192}
          spellCheck={false}
          autoComplete="off"
          placeholder={t('destinations.authorize.paste.placeholder')}
          onChange={(event) => {
            setToken(event.target.value)
          }}
        />
      </label>
      {save.isError && (
        <FormMessage tone="error">
          {tokenRefused ? t('destinations.authorize.paste.invalid') : t('destinations.errors.generic')}
        </FormMessage>
      )}
      <button
        type="submit"
        className={`${primaryButtonClass} self-start`}
        disabled={save.isPending || token.trim() === ''}
      >
        {t('destinations.authorize.paste.submit')}
      </button>
    </form>
  )
}
