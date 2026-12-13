import { useId, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { controlClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { ApiError } from '@/api/client'
import { useDateTime } from '@/maintenance/useDateTime'
import { FormMessage } from '@/pages/auth/fields'
import { NotificationError } from './NotificationError'
import {
  anomalyFactorRange,
  reportDays,
  useNotificationSettings,
  useSaveNotificationSettings,
  useSendReportNow,
  type NotificationSettings,
  type ReportDay,
} from './templatesApi'

const hours = Array.from({ length: 24 }, (_, hour) => hour)
const timeZones = (() => {
  try {
    return Intl.supportedValuesOf('timeZone')
  } catch {
    return []
  }
})()

/** The weekly report (F33) and the anomaly factor (F35): when the report goes out, and a send right now. */
export function ReportTab({ onShowRules }: { onShowRules: () => void }) {
  const { t } = useTranslation()
  const settings = useNotificationSettings()
  // Held here: the form starts again from the saved settings, and the confirmation must outlive it.
  const save = useSaveNotificationSettings()
  let body
  if (settings.isPending) {
    body = <p role="status">{t('notifications.loading')}</p>
  } else if (settings.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('notifications.loadError')}
      </p>
    )
  } else {
    const { reportDay, reportHour, reportTimeZone, anomalyFactor } = settings.data
    body = (
      <ReportForm
        key={`${reportDay}|${reportHour}|${reportTimeZone}|${anomalyFactor}`}
        settings={settings.data}
        save={save}
        onShowRules={onShowRules}
      />
    )
  }
  return (
    <section className="flex flex-col gap-4" aria-label={t('notifications.tabs.report')}>
      <p className="text-muted-foreground max-w-2xl text-sm">{t('notifications.report.intro')}</p>
      {body}
    </section>
  )
}

function ReportForm({
  settings,
  save,
  onShowRules,
}: {
  settings: NotificationSettings
  save: ReturnType<typeof useSaveNotificationSettings>
  onShowRules: () => void
}) {
  const { t } = useTranslation()
  const dateTime = useDateTime()
  const send = useSendReportNow()
  const ids = { day: useId(), hour: useId(), zone: useId(), factor: useId(), zones: useId() }
  const [day, setDay] = useState<ReportDay>(settings.reportDay)
  const [hour, setHour] = useState(String(settings.reportHour))
  const [zone, setZone] = useState(settings.reportTimeZone)
  const [factor, setFactor] = useState(String(settings.anomalyFactor))
  const [submitted, setSubmitted] = useState(false)

  const factorValue = Number(factor)
  const factorInvalid =
    factor.trim() === '' ||
    !Number.isInteger(factorValue) ||
    factorValue < anomalyFactorRange.min ||
    factorValue > anomalyFactorRange.max
  const zoneInvalid = zone.trim() === ''
  const dirty =
    day !== settings.reportDay ||
    Number(hour) !== settings.reportHour ||
    zone.trim() !== settings.reportTimeZone ||
    factorValue !== settings.anomalyFactor

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (factorInvalid || zoneInvalid) return
    save.mutate({
      reportDay: day,
      reportHour: Number(hour),
      reportTimeZone: zone.trim(),
      anomalyFactor: factorValue,
    })
  }

  const noRule = send.error instanceof ApiError && send.error.code === 'no_report_rule'

  return (
    <div className="grid grid-cols-2 gap-4 max-[900px]:grid-cols-1">
      <form
        onSubmit={onSubmit}
        noValidate
        data-testid="report-form"
        className="bg-card rounded-card shadow-card flex flex-col gap-4 p-4"
      >
        <h2 className="text-lg font-semibold">{t('notifications.report.title')}</h2>
        <div className="grid grid-cols-2 gap-3 max-[480px]:grid-cols-1">
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.day} className="text-sm font-medium">
              {t('notifications.report.day')}
            </label>
            <select
              id={ids.day}
              className={controlClass}
              value={day}
              onChange={(e) => {
                setDay(e.target.value as ReportDay)
              }}
            >
              {reportDays.map((value) => (
                <option key={value} value={value}>
                  {t(`notifications.report.days.${value}`)}
                </option>
              ))}
            </select>
          </div>
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.hour} className="text-sm font-medium">
              {t('notifications.report.hour')}
            </label>
            <select
              id={ids.hour}
              className={controlClass}
              value={hour}
              onChange={(e) => {
                setHour(e.target.value)
              }}
            >
              {hours.map((value) => (
                <option key={value} value={value}>
                  {t('notifications.report.hourValue', { hour: String(value).padStart(2, '0') })}
                </option>
              ))}
            </select>
          </div>
        </div>
        <div className="flex flex-col gap-1.5">
          <label htmlFor={ids.zone} className="text-sm font-medium">
            {t('notifications.report.timeZone')}
          </label>
          <input
            id={ids.zone}
            list={ids.zones}
            className={`${controlClass} font-mono`}
            value={zone}
            autoComplete="off"
            onChange={(e) => {
              setZone(e.target.value)
            }}
          />
          <datalist id={ids.zones}>
            {timeZones.map((name) => (
              <option key={name} value={name} />
            ))}
          </datalist>
          {submitted && zoneInvalid && (
            <p role="alert" className="text-danger text-xs">
              {t('notifications.report.timeZoneInvalid')}
            </p>
          )}
        </div>
        <div className="flex flex-col gap-1.5">
          <label htmlFor={ids.factor} className="text-sm font-medium">
            {t('notifications.report.factor')}
          </label>
          <input
            id={ids.factor}
            type="number"
            inputMode="numeric"
            min={anomalyFactorRange.min}
            max={anomalyFactorRange.max}
            className={controlClass}
            value={factor}
            onChange={(e) => {
              setFactor(e.target.value)
            }}
          />
          <p className="text-muted-foreground text-xs">
            {t('notifications.report.factorHelp', anomalyFactorRange)}
          </p>
          {submitted && factorInvalid && (
            <p role="alert" className="text-danger text-xs">
              {t('notifications.report.factorInvalid', anomalyFactorRange)}
            </p>
          )}
        </div>
        <NotificationError error={save.error} />
        {save.isSuccess && !dirty && <FormMessage tone="info">{t('notifications.report.saved')}</FormMessage>}
        <div>
          <button type="submit" className={primaryButtonClass} disabled={save.isPending || !dirty}>
            {t('notifications.report.save')}
          </button>
        </div>
      </form>

      <div className="bg-card rounded-card shadow-card flex flex-col gap-4 p-4">
        <h2 className="text-lg font-semibold">{t('notifications.report.scheduleTitle')}</h2>
        <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-2 text-sm">
          <dt className="text-muted-foreground">{t('notifications.report.next')}</dt>
          <dd data-testid="report-next" className="font-semibold">
            {dateTime(settings.nextReportAt)}
          </dd>
          <dt className="text-muted-foreground">{t('notifications.report.last')}</dt>
          <dd data-testid="report-last">
            {settings.lastReportAt === null
              ? t('notifications.report.never')
              : dateTime(settings.lastReportAt)}
          </dd>
        </dl>
        <p className="text-muted-foreground text-xs">{t('notifications.report.rulesHelp')}</p>
        <div className="flex flex-wrap gap-2">
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={send.isPending}
            onClick={() => {
              send.mutate()
            }}
          >
            {t('notifications.report.sendNow')}
          </button>
          <button type="button" className={secondaryButtonClass} onClick={onShowRules}>
            {t('notifications.report.showRules')}
          </button>
        </div>
        {send.isSuccess && (
          <FormMessage tone="info">{t('notifications.report.sent', { count: send.data.queued })}</FormMessage>
        )}
        {noRule && <FormMessage tone="error">{t('notifications.report.noRule')}</FormMessage>}
        {send.isError && !noRule && <NotificationError error={send.error} />}
      </div>
    </div>
  )
}
