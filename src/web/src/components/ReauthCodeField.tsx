import { useId } from 'react'
import { useTranslation } from 'react-i18next'
import { Field } from '@/pages/auth/fields'

/**
 * The current code of the authenticator app, asked again before every critical action (10c-2, SECURITY.md S1):
 * revealing a repository password, revoking an agent, deleting a destination or snapshots, overwriting a database,
 * restoring on another agent, updating agents, exporting with secrets, importing, managing passkeys and accounts.
 * The one field of the application for it: same input, same help, same error.
 */
export function ReauthCodeField({
  value,
  onChange,
  invalid,
  help,
  label,
  error,
  id,
}: {
  value: string
  onChange: (value: string) => void
  invalid: boolean
  /** Replaces the default help text where the action deserves its own explanation. */
  help?: string
  /** Replaces the default label. */
  label?: string
  /** Replaces the default message shown while the code is incomplete. */
  error?: string
  /** For a form that labels its fields from outside. */
  id?: string
}) {
  const { t } = useTranslation()
  const ownId = useId()
  const fieldId = id ?? ownId
  return (
    <div>
      <Field
        id={fieldId}
        label={label ?? t('reauth.label')}
        value={value}
        inputMode="numeric"
        autoComplete="one-time-code"
        maxLength={16}
        aria-invalid={invalid}
        onChange={(event) => {
          onChange(event.target.value)
        }}
      />
      <p className="text-muted-foreground mt-1 text-xs">{help ?? t('reauth.help')}</p>
      {invalid && (
        <p role="alert" className="text-danger mt-1 text-xs">
          {error ?? t('reauth.required')}
        </p>
      )}
    </div>
  )
}
