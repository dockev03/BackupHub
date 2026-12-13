import { useId, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { MaintenanceError } from '@/maintenance/MaintenanceError'
import { useSaveIntegritySettings, type IntegritySettings } from '@/maintenance/maintenanceApi'
import { Field } from '@/pages/auth/fields'

const inRange = (value: string, min: number, max: number) => {
  const n = Number(value)
  return value.trim() !== '' && Number.isInteger(n) && n >= min && n <= max
}

/** How often a repository is checked, how much of its data is read back, and the monthly full read (F20). */
export function IntegritySettingsDialog({
  repositoryId,
  title,
  settings,
  onClose,
}: {
  repositoryId: string
  title: string
  settings: IntegritySettings
  onClose: () => void
}) {
  const { t } = useTranslation()
  const ids = { enabled: useId(), full: useId() }
  const save = useSaveIntegritySettings(repositoryId)
  const [enabled, setEnabled] = useState(settings.enabled)
  const [interval, setIntervalDays] = useState(String(settings.intervalDays))
  const [subset, setSubset] = useState(String(settings.subsetPercent))
  const [fullMonthly, setFullMonthly] = useState(settings.fullMonthly)
  const [submitted, setSubmitted] = useState(false)
  const issues = { interval: !inRange(interval, 1, 90), subset: !inRange(subset, 0, 100) }

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (issues.interval || issues.subset) return
    save.mutate(
      { enabled, intervalDays: Number(interval), subsetPercent: Number(subset), fullMonthly },
      { onSuccess: onClose },
    )
  }

  return (
    <Dialog title={title} onClose={onClose} busy={save.isPending} className="max-w-[520px]">
      <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
        <label htmlFor={ids.enabled} className="flex items-start gap-2 text-sm">
          <input
            id={ids.enabled}
            type="checkbox"
            className="mt-0.5"
            checked={enabled}
            onChange={(event) => {
              setEnabled(event.target.checked)
            }}
          />
          <span>
            {t('integrity.settings.enabled')}
            <span className="text-muted-foreground block text-xs">{t('integrity.settings.enabledHelp')}</span>
          </span>
        </label>
        <div>
          <Field
            id={useId()}
            label={t('integrity.settings.interval')}
            type="number"
            min={1}
            max={90}
            value={interval}
            disabled={!enabled}
            aria-invalid={submitted && issues.interval}
            onChange={(event) => {
              setIntervalDays(event.target.value)
            }}
          />
          {submitted && issues.interval && (
            <p role="alert" className="text-danger mt-1 text-xs">
              {t('integrity.settings.intervalInvalid')}
            </p>
          )}
        </div>
        <div>
          <Field
            id={useId()}
            label={t('integrity.settings.subset')}
            type="number"
            min={0}
            max={100}
            value={subset}
            disabled={!enabled}
            aria-invalid={submitted && issues.subset}
            onChange={(event) => {
              setSubset(event.target.value)
            }}
          />
          <p className="text-muted-foreground mt-1 text-xs">{t('integrity.settings.subsetHelp')}</p>
          {submitted && issues.subset && (
            <p role="alert" className="text-danger mt-1 text-xs">
              {t('integrity.settings.subsetInvalid')}
            </p>
          )}
        </div>
        <label htmlFor={ids.full} className="flex items-start gap-2 text-sm">
          <input
            id={ids.full}
            type="checkbox"
            className="mt-0.5"
            checked={fullMonthly}
            disabled={!enabled}
            onChange={(event) => {
              setFullMonthly(event.target.checked)
            }}
          />
          <span>
            {t('integrity.settings.fullMonthly')}
            <span className="text-muted-foreground block text-xs">
              {t('integrity.settings.fullMonthlyHelp')}
            </span>
          </span>
        </label>
        <MaintenanceError error={save.error} />
        <div className="flex flex-wrap gap-2">
          <button type="submit" className={primaryButtonClass} disabled={save.isPending}>
            {t('integrity.settings.save')}
          </button>
          <button type="button" className={secondaryButtonClass} disabled={save.isPending} onClick={onClose}>
            {t('integrity.settings.cancel')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}
