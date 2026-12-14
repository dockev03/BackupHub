import { useId } from 'react'
import { useTranslation } from 'react-i18next'
import { Field } from '@/pages/auth/fields'

/** The current code of the authenticator app, asked again for every deletion and every change of protection (S15). */
export function TotpField({
  value,
  onChange,
  invalid,
  help,
}: {
  value: string
  onChange: (value: string) => void
  invalid: boolean
  /** Replaces the default help text (deletions and protection changes) where the code is asked for another action. */
  help?: string
}) {
  const { t } = useTranslation()
  const id = useId()
  return (
    <div>
      <Field
        id={id}
        label={t('maintenance.code.label')}
        value={value}
        inputMode="numeric"
        autoComplete="one-time-code"
        maxLength={16}
        aria-invalid={invalid}
        onChange={(event) => {
          onChange(event.target.value)
        }}
      />
      <p className="text-muted-foreground mt-1 text-xs">{help ?? t('maintenance.code.help')}</p>
      {invalid && (
        <p role="alert" className="text-danger mt-1 text-xs">
          {t('maintenance.code.required')}
        </p>
      )}
    </div>
  )
}
