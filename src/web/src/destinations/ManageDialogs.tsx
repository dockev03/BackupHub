import { useId, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { dangerButtonClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { ReauthCodeField } from '@/components/ReauthCodeField'
import { Dialog } from '@/components/ui/dialog'
import { codeOf, isCodeComplete, reauthFailureOf } from '@/lib/totpCode'
import { Field, FormMessage } from '@/pages/auth/fields'
import { limits } from './destinationRules'
import { useDeleteDestination, useUpdateDestination, type Destination } from './destinationsApi'
import { AuthorizeStep } from './AuthorizeStep'

/** Renames a destination and changes its root folder (a new folder only applies to later backups). */
export function RenameDialog({ destination, onClose }: { destination: Destination; onClose: () => void }) {
  const { t } = useTranslation()
  const update = useUpdateDestination()
  const ids = { name: useId(), folder: useId() }
  const [name, setName] = useState(destination.name)
  const [rootFolder, setRootFolder] = useState(destination.rootFolder)
  const trimmed = name.trim()
  const invalid =
    trimmed === '' || trimmed.length > limits.name || rootFolder.trim().length > limits.rootFolder
  const nameTaken = update.error instanceof ApiError && update.error.code === 'name_taken'

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    if (invalid) return
    update.mutate(
      { id: destination.id, name: trimmed, rootFolder: rootFolder.trim() },
      { onSuccess: onClose },
    )
  }

  return (
    <Dialog title={t('destinations.rename.title')} onClose={onClose} busy={update.isPending}>
      <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
        <Field
          id={ids.name}
          label={t('destinations.fields.name')}
          value={name}
          maxLength={limits.name}
          required
          autoComplete="off"
          aria-invalid={nameTaken || trimmed === ''}
          onChange={(event) => {
            setName(event.target.value)
          }}
        />
        {nameTaken && (
          <p role="alert" className="text-danger -mt-2 text-xs">
            {t('destinations.errors.nameTaken')}
          </p>
        )}
        <div className="flex flex-col gap-1">
          <Field
            id={ids.folder}
            label={t('destinations.fields.rootFolder')}
            value={rootFolder}
            maxLength={limits.rootFolder}
            autoComplete="off"
            onChange={(event) => {
              setRootFolder(event.target.value)
            }}
          />
          <p className="text-muted-foreground text-xs">{t('destinations.rename.folderHelp')}</p>
        </div>
        {update.isError && !nameTaken && (
          <FormMessage tone="error">{t('destinations.errors.generic')}</FormMessage>
        )}
        <div className="flex flex-wrap gap-2">
          <button type="submit" className={primaryButtonClass} disabled={update.isPending || invalid}>
            {t('destinations.rename.submit')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={update.isPending}
            onClick={onClose}
          >
            {t('destinations.cancel')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}

/**
 * Confirms the deletion. The server refuses a destination that a job uses; losing a destination loses the server's
 * access to its backups, so the administrator gives their current TOTP code again (10c-2).
 */
export function DeleteDialog({ destination, onClose }: { destination: Destination; onClose: () => void }) {
  const { t } = useTranslation()
  const remove = useDeleteDestination()
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const failure = reauthFailureOf(remove.error)

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (!isCodeComplete(code)) return
    remove.mutate(
      { id: destination.id, code: codeOf(code) },
      {
        onSuccess: onClose,
        // A code is never kept for another try.
        onSettled: () => {
          setCode('')
          setSubmitted(false)
        },
      },
    )
  }

  return (
    <Dialog
      title={t('destinations.delete.title', { name: destination.name })}
      onClose={onClose}
      busy={remove.isPending}
    >
      <form noValidate onSubmit={onSubmit} className="flex flex-col gap-4">
        <p className="text-sm">{t('destinations.delete.body')}</p>
        <ReauthCodeField value={code} onChange={setCode} invalid={submitted && !isCodeComplete(code)} />
        {remove.isError && (
          <FormMessage tone="error">
            {failure === null ? t('destinations.errors.generic') : t(`reauth.errors.${failure}`)}
          </FormMessage>
        )}
        <div className="flex flex-wrap gap-2">
          <button type="submit" className={dangerButtonClass} disabled={remove.isPending}>
            {t('destinations.delete.confirm')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={remove.isPending}
            onClick={onClose}
          >
            {t('destinations.cancel')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}

/** Gives an existing destination a new token (the token expired or was revoked, or the destination is `Pending`). */
export function ReauthorizeDialog({
  destination,
  onClose,
}: {
  destination: Destination
  onClose: () => void
}) {
  const { t } = useTranslation()
  return (
    <Dialog title={t('destinations.reauthorize.title', { name: destination.name })} onClose={onClose}>
      <div className="flex flex-col gap-4">
        <AuthorizeStep destination={destination} onConnected={onClose} />
        <button type="button" className={`${secondaryButtonClass} self-start`} onClick={onClose}>
          {t('destinations.cancel')}
        </button>
      </div>
    </Dialog>
  )
}
