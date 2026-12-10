import { useId, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Field, FormMessage } from '@/pages/auth/fields'
import { AuthorizeStep } from './AuthorizeStep'
import { defaultRootFolder, limits, validate, type FormValues } from './destinationRules'
import { useCreateDestination, useOAuthAvailability, type Destination } from './destinationsApi'

/**
 * Guided creation of a Google Drive destination in two steps: the OAuth client (the destination is created `Pending`),
 * then the authorization. Used by the page and by the first-run wizard. `onFinish` is called with the destination once
 * it is connected, or when the administrator chooses to authorize later (it then stays `Pending`).
 */
export function CreateDestinationFlow({
  onFinish,
  onCancel,
  cancelLabel,
  onLeave,
}: {
  onFinish: (destination: Destination) => void
  onCancel: () => void
  cancelLabel: string
  onLeave?: (() => void) | undefined
}) {
  const { t } = useTranslation()
  const [created, setCreated] = useState<Destination | null>(null)

  if (created !== null) {
    return (
      <div className="flex flex-col gap-4">
        <FormMessage tone="info">{t('destinations.create.created', { name: created.name })}</FormMessage>
        <AuthorizeStep destination={created} onConnected={onFinish} onLeave={onLeave} />
        <button
          type="button"
          className={`${secondaryButtonClass} self-start`}
          onClick={() => {
            onFinish(created)
          }}
        >
          {t('destinations.create.later')}
        </button>
      </div>
    )
  }
  return <DetailsForm onCreated={setCreated} onCancel={onCancel} cancelLabel={cancelLabel} />
}

function DetailsForm({
  onCreated,
  onCancel,
  cancelLabel,
}: {
  onCreated: (destination: Destination) => void
  onCancel: () => void
  cancelLabel: string
}) {
  const { t } = useTranslation()
  const create = useCreateDestination()
  const availability = useOAuthAvailability()
  const ids = { name: useId(), folder: useId(), clientId: useId(), secret: useId() }
  const [values, setValues] = useState<FormValues>({
    name: '',
    rootFolder: defaultRootFolder,
    clientId: '',
    clientSecret: '',
  })
  const [submitted, setSubmitted] = useState(false)
  const errors = submitted ? validate(values) : {}
  const nameTaken = create.error instanceof ApiError && create.error.code === 'name_taken'

  function set(field: keyof FormValues, value: string) {
    setValues((current) => ({ ...current, [field]: value }))
  }

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (Object.keys(validate(values)).length > 0) return
    create.mutate(
      {
        name: values.name.trim(),
        rootFolder: values.rootFolder.trim(),
        clientId: values.clientId.trim(),
        clientSecret: values.clientSecret.trim(),
      },
      { onSuccess: onCreated },
    )
  }

  const fieldError = (field: keyof FormValues) =>
    errors[field] === undefined ? null : (
      <p role="alert" className="text-danger text-xs">
        {t(`destinations.errors.${errors[field]}`)}
      </p>
    )

  const redirectUri = availability.data?.available === true ? availability.data.redirectUri : null

  return (
    <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
      <p className="text-sm">{t('destinations.create.help')}</p>
      <div className="flex flex-col gap-1">
        <Field
          id={ids.name}
          label={t('destinations.fields.name')}
          value={values.name}
          maxLength={limits.name}
          required
          autoComplete="off"
          aria-invalid={errors.name !== undefined || nameTaken}
          onChange={(event) => {
            set('name', event.target.value)
          }}
        />
        {fieldError('name')}
        {nameTaken && (
          <p role="alert" className="text-danger text-xs">
            {t('destinations.errors.nameTaken')}
          </p>
        )}
      </div>
      <div className="flex flex-col gap-1">
        <Field
          id={ids.folder}
          label={t('destinations.fields.rootFolder')}
          value={values.rootFolder}
          maxLength={limits.rootFolder}
          autoComplete="off"
          onChange={(event) => {
            set('rootFolder', event.target.value)
          }}
        />
        <p className="text-muted-foreground text-xs">{t('destinations.fields.rootFolderHelp')}</p>
        {fieldError('rootFolder')}
      </div>
      <fieldset className="flex flex-col gap-3 rounded-xl border p-4">
        <legend className="px-1 text-sm font-semibold">{t('destinations.create.clientTitle')}</legend>
        <p className="text-muted-foreground text-xs">{t('destinations.create.clientHelp')}</p>
        {redirectUri !== null && (
          <p className="text-xs">
            {t('destinations.create.redirectUri')}{' '}
            <code
              data-testid="redirect-uri"
              className="bg-surface-2 rounded px-1.5 py-0.5 font-mono break-all"
            >
              {redirectUri}
            </code>
          </p>
        )}
        <div className="flex flex-col gap-1">
          <Field
            id={ids.clientId}
            label={t('destinations.fields.clientId')}
            value={values.clientId}
            maxLength={limits.credential}
            required
            autoComplete="off"
            spellCheck={false}
            aria-invalid={errors.clientId !== undefined}
            onChange={(event) => {
              set('clientId', event.target.value)
            }}
          />
          {fieldError('clientId')}
        </div>
        <div className="flex flex-col gap-1">
          <Field
            id={ids.secret}
            label={t('destinations.fields.clientSecret')}
            type="password"
            value={values.clientSecret}
            maxLength={limits.credential}
            required
            autoComplete="off"
            spellCheck={false}
            aria-invalid={errors.clientSecret !== undefined}
            onChange={(event) => {
              set('clientSecret', event.target.value)
            }}
          />
          {fieldError('clientSecret')}
        </div>
      </fieldset>
      {create.isError && !nameTaken && (
        <FormMessage tone="error">{t('destinations.errors.generic')}</FormMessage>
      )}
      <div className="flex flex-wrap gap-2">
        <button type="submit" className={primaryButtonClass} disabled={create.isPending}>
          {t('destinations.create.submit')}
        </button>
        <button type="button" className={secondaryButtonClass} disabled={create.isPending} onClick={onCancel}>
          {cancelLabel}
        </button>
      </div>
    </form>
  )
}
