import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useAlertThresholds, useSaveAlertThresholds, type AlertThresholds } from '@/alerts/alertsApi'
import { FormMessage, inputClass } from '@/pages/auth/fields'

/** Settings > Alert thresholds: quota warning and lateness factor of the instance. Readers see them; admins edit. */
export function AlertThresholdsCard({ canEdit }: { canEdit: boolean }) {
  const { t } = useTranslation()
  const query = useAlertThresholds()
  if (query.isPending) return <p role="status">{t('emailAdmin.loading')}</p>
  if (query.isError) return <p role="alert">{t('settings.alertThresholds.loadError')}</p>
  return <ThresholdsForm thresholds={query.data} canEdit={canEdit} />
}

function ThresholdsForm({ thresholds, canEdit }: { thresholds: AlertThresholds; canEdit: boolean }) {
  const { t } = useTranslation()
  const save = useSaveAlertThresholds()
  const [quota, setQuota] = useState(String(thresholds.quotaWarningPercent))
  const [factor, setFactor] = useState(String(thresholds.lateFactor))

  function submit(values: { quotaWarningPercent: number | null; lateFactor: number | null }) {
    save.mutate(values, {
      onSuccess: (next) => {
        setQuota(String(next.quotaWarningPercent))
        setFactor(String(next.lateFactor))
      },
    })
  }

  return (
    <form
      noValidate
      aria-labelledby="alert-thresholds-title"
      className="bg-card rounded-card shadow-card flex max-w-xl flex-col gap-4 px-[22px] py-5"
      onSubmit={(event) => {
        event.preventDefault()
        submit({
          quotaWarningPercent: Number.parseInt(quota, 10) || null,
          lateFactor: Number.parseInt(factor, 10) || null,
        })
      }}
    >
      <h2 id="alert-thresholds-title" className="text-sm font-semibold">
        {t('settings.alertThresholds.title')}
      </h2>
      <div className="flex flex-col gap-1.5">
        <label htmlFor="threshold-quota" className="text-sm font-medium">
          {t('settings.alertThresholds.quota')}
        </label>
        <input
          id="threshold-quota"
          type="number"
          min={50}
          max={99}
          className={inputClass}
          value={quota}
          disabled={!canEdit}
          onChange={(event) => {
            setQuota(event.target.value)
          }}
        />
        <p className="text-muted-foreground text-xs">
          {t('settings.alertThresholds.quotaHelp', { value: thresholds.defaultQuotaWarningPercent })}
        </p>
      </div>
      <div className="flex flex-col gap-1.5">
        <label htmlFor="threshold-late" className="text-sm font-medium">
          {t('settings.alertThresholds.lateFactor')}
        </label>
        <input
          id="threshold-late"
          type="number"
          min={1}
          max={20}
          className={inputClass}
          value={factor}
          disabled={!canEdit}
          onChange={(event) => {
            setFactor(event.target.value)
          }}
        />
        <p className="text-muted-foreground text-xs">
          {t('settings.alertThresholds.lateFactorHelp', { value: thresholds.defaultLateFactor })}
        </p>
      </div>
      {canEdit ? (
        <div className="flex flex-wrap items-center gap-3">
          <button
            type="submit"
            disabled={save.isPending}
            className="bg-accent text-accent-foreground rounded-pill px-5 py-2.5 text-sm font-semibold disabled:opacity-60"
          >
            {t('settings.alertThresholds.save')}
          </button>
          <button
            type="button"
            disabled={save.isPending}
            onClick={() => {
              submit({ quotaWarningPercent: null, lateFactor: null })
            }}
            className="text-muted-foreground rounded-pill border px-4 py-2 text-sm"
          >
            {t('settings.alertThresholds.reset')}
          </button>
          {save.isSuccess && <FormMessage tone="info">{t('settings.alertThresholds.saved')}</FormMessage>}
          {save.isError && <FormMessage tone="error">{t('settings.alertThresholds.error')}</FormMessage>}
        </div>
      ) : (
        <p className="text-muted-foreground text-xs">{t('settings.alertThresholds.readOnly')}</p>
      )}
    </form>
  )
}
