import { useId } from 'react'
import { useTranslation } from 'react-i18next'
import { inputClass } from '@/pages/auth/fields'
import type { AlertsDraft, AlertsIssue } from './alertsDraft'
import { recipientList } from './alertsDraft'

/** E-mail alerts of a job (F36): which events send a mail, to whom, and when a scheduled job counts as late. */
export function AlertsEditor({
  draft,
  issues,
  recipientsError,
  onChange,
}: {
  draft: AlertsDraft
  issues: AlertsIssue[]
  /** Server refusal of the recipients, shown under the field. */
  recipientsError?: string | undefined
  onChange: (next: AlertsDraft) => void
}) {
  const { t } = useTranslation()
  const prefix = useId()
  const anyEvent = draft.onFailure || draft.onSuccess || draft.onLate
  const noRecipient = recipientList(draft.recipients).length === 0

  function box(key: 'onFailure' | 'onSuccess' | 'onLate') {
    return (
      <label htmlFor={`${prefix}-${key}`} className="flex items-center gap-2 text-sm">
        <input
          id={`${prefix}-${key}`}
          type="checkbox"
          checked={draft[key]}
          onChange={(event) => {
            onChange({ ...draft, [key]: event.target.checked })
          }}
        />
        {t(`jobs.alerts.${key}`)}
      </label>
    )
  }

  return (
    <fieldset className="flex flex-col gap-3">
      <legend className="mb-1 text-sm font-semibold">{t('jobs.alerts.title')}</legend>
      <div className="flex flex-col gap-2">
        {box('onFailure')}
        {box('onSuccess')}
        {box('onLate')}
      </div>
      <div className="flex flex-col gap-1.5">
        <label htmlFor={`${prefix}-recipients`} className="text-sm font-medium">
          {t('jobs.alerts.recipients')}
        </label>
        <textarea
          id={`${prefix}-recipients`}
          className={inputClass}
          rows={2}
          value={draft.recipients}
          aria-invalid={recipientsError !== undefined}
          placeholder={t('jobs.alerts.recipientsPlaceholder')}
          onChange={(event) => {
            onChange({ ...draft, recipients: event.target.value })
          }}
        />
        {recipientsError !== undefined && (
          <p role="alert" className="text-danger text-xs">
            {recipientsError}
          </p>
        )}
      </div>
      <div className="flex flex-col gap-1.5 sm:max-w-[260px]">
        <label htmlFor={`${prefix}-late`} className="text-sm font-medium">
          {t('jobs.alerts.lateAfterHours')}
        </label>
        <input
          id={`${prefix}-late`}
          type="number"
          min={1}
          max={8760}
          className={inputClass}
          value={draft.lateAfterHours}
          disabled={!draft.onLate}
          aria-invalid={issues.includes('lateAfterHours')}
          placeholder={t('jobs.alerts.lateAuto')}
          onChange={(event) => {
            onChange({ ...draft, lateAfterHours: event.target.value })
          }}
        />
        {issues.includes('lateAfterHours') && (
          <p role="alert" className="text-danger text-xs">
            {t('jobs.alerts.lateInvalid')}
          </p>
        )}
      </div>
      <p className="text-muted-foreground text-xs">{t('jobs.alerts.help')}</p>
      {anyEvent && noRecipient && (
        <p role="status" className="text-warning text-xs">
          {t('jobs.alerts.noRecipient')}
        </p>
      )}
    </fieldset>
  )
}
