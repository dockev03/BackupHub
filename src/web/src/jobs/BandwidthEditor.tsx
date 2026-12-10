import { Plus, Trash2 } from 'lucide-react'
import { useId } from 'react'
import { useTranslation } from 'react-i18next'
import { secondaryButtonClass } from '@/agents/controls'
import { inputClass } from '@/pages/auth/fields'
import { cn } from '@/lib/utils'
import {
  bandwidthLimits,
  dayKeys,
  dayPresets,
  daysOfPreset,
  newWindowDraft,
  presetOf,
  type BandwidthDraft,
  type BandwidthIssue,
  type Day,
  type RateUnit,
  type WindowDraft,
} from './bandwidth'

const iconButtonClass =
  'rounded-pill hover:bg-surface-2 text-foreground inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold transition-colors'

/** The time zones the browser knows, for the suggestions of the zone field (empty where the browser lacks the list). */
function knownTimeZones(): string[] {
  try {
    return (
      (Intl as unknown as { supportedValuesOf?: (key: string) => string[] }).supportedValuesOf?.(
        'timeZone',
      ) ?? []
    )
  } catch {
    return []
  }
}

function RateField({
  id,
  label,
  rate,
  unit,
  invalid,
  onChange,
}: {
  id: string
  label: string
  rate: string
  unit: RateUnit
  invalid: boolean
  onChange: (rate: string, unit: RateUnit) => void
}) {
  const { t } = useTranslation()
  return (
    <div className="flex flex-col gap-1.5">
      <label htmlFor={id} className="text-sm font-medium">
        {label}
      </label>
      <div className="flex gap-2">
        <input
          id={id}
          inputMode="decimal"
          className={cn(inputClass, 'min-w-0 font-mono')}
          value={rate}
          placeholder={t('jobs.bandwidth.unlimitedPlaceholder')}
          aria-invalid={invalid}
          onChange={(event) => {
            onChange(event.target.value, unit)
          }}
        />
        <select
          aria-label={t('jobs.bandwidth.unit')}
          className={cn(inputClass, 'w-28 shrink-0')}
          value={unit}
          onChange={(event) => {
            onChange(rate, event.target.value as RateUnit)
          }}
        >
          <option value="kib">{t('jobs.bandwidth.units.kib')}</option>
          <option value="mib">{t('jobs.bandwidth.units.mib')}</option>
        </select>
      </div>
    </div>
  )
}

function WindowRow({
  window,
  position,
  issues,
  onChange,
  onRemove,
}: {
  window: WindowDraft
  position: number
  issues: BandwidthIssue[]
  onChange: (next: WindowDraft) => void
  onRemove: () => void
}) {
  const { t } = useTranslation()
  const ids = { start: useId(), end: useId(), rate: useId() }
  const preset = presetOf(window.days)
  const toggle = (day: Day) => {
    onChange({
      ...window,
      days: window.days.includes(day) ? window.days.filter((d) => d !== day) : [...window.days, day],
    })
  }
  const label = t('jobs.bandwidth.windowN', { number: position + 1 })
  return (
    <li className="bg-surface-2 flex flex-col gap-3 rounded-2xl p-4" aria-label={label}>
      <div className="flex items-center justify-between gap-2">
        <h4 className="text-sm font-semibold">{label}</h4>
        <button
          type="button"
          className={cn(iconButtonClass, 'text-danger')}
          aria-label={t('jobs.bandwidth.removeWindow', { number: position + 1 })}
          onClick={onRemove}
        >
          <Trash2 aria-hidden className="size-3.5" />
          {t('jobs.bandwidth.remove')}
        </button>
      </div>
      <div className="grid gap-3 sm:grid-cols-3">
        <div className="flex flex-col gap-1.5">
          <label htmlFor={ids.start} className="text-sm font-medium">
            {t('jobs.bandwidth.from')}
          </label>
          <input
            id={ids.start}
            type="time"
            className={cn(inputClass, 'font-mono')}
            value={window.start}
            onChange={(event) => {
              onChange({ ...window, start: event.target.value })
            }}
          />
        </div>
        <div className="flex flex-col gap-1.5">
          <label htmlFor={ids.end} className="text-sm font-medium">
            {t('jobs.bandwidth.to')}
          </label>
          <input
            id={ids.end}
            type="time"
            className={cn(inputClass, 'font-mono')}
            value={window.end}
            onChange={(event) => {
              onChange({ ...window, end: event.target.value })
            }}
          />
        </div>
        <RateField
          id={ids.rate}
          label={t('jobs.bandwidth.windowRate')}
          rate={window.rate}
          unit={window.unit}
          invalid={issues.some((i) => i.code === 'windowRange')}
          onChange={(rate, unit) => {
            onChange({ ...window, rate, unit })
          }}
        />
      </div>
      <fieldset className="flex flex-col gap-2">
        <legend className="mb-1 text-sm font-medium">{t('jobs.bandwidth.days')}</legend>
        <div className="flex flex-wrap gap-1.5" role="group" aria-label={t('jobs.bandwidth.presets')}>
          {dayPresets.map((name) => (
            <button
              key={name}
              type="button"
              aria-pressed={preset === name}
              className={cn(
                'rounded-pill border px-3 py-1 text-xs font-semibold transition-colors',
                preset === name
                  ? 'bg-ink text-ink-foreground border-transparent'
                  : 'bg-surface hover:bg-surface-2',
              )}
              onClick={() => {
                onChange({ ...window, days: daysOfPreset(name) })
              }}
            >
              {t(`jobs.dayPresets.${name}`)}
            </button>
          ))}
        </div>
        <div className="flex flex-wrap gap-1.5">
          {dayKeys.map((day) => (
            <label
              key={day}
              className={cn(
                'rounded-pill inline-flex cursor-pointer items-center gap-1.5 border px-3 py-1 text-xs font-semibold',
                window.days.includes(day) ? 'border-accent bg-accent-soft text-accent' : 'bg-surface',
              )}
            >
              <input
                type="checkbox"
                className="sr-only"
                checked={window.days.includes(day)}
                onChange={() => {
                  toggle(day)
                }}
              />
              {t(`jobs.days.${day}`)}
            </label>
          ))}
        </div>
      </fieldset>
      {issues.map((issue) => (
        <p key={issue.code} role="alert" className="text-danger text-xs">
          {t(`jobs.bandwidth.issues.${issue.code}`)}
        </p>
      ))}
    </li>
  )
}

/**
 * The upload limit of a job (F12): a default rate and time windows with their days, in a time zone. Windows are
 * described with the labels "jours ouvrés", "week-end" and "tous les jours" when the days match them.
 */
export function BandwidthEditor({
  draft,
  issues,
  onChange,
}: {
  draft: BandwidthDraft
  issues: BandwidthIssue[]
  onChange: (next: BandwidthDraft) => void
}) {
  const { t } = useTranslation()
  const ids = { limited: useId(), rate: useId(), zone: useId(), zones: useId() }
  const global = issues.filter((i) => i.index === undefined)
  return (
    <fieldset className="flex flex-col gap-3">
      <legend className="mb-1 text-sm font-semibold">{t('jobs.bandwidth.title')}</legend>
      <label htmlFor={ids.limited} className="flex items-center gap-2 text-sm">
        <input
          id={ids.limited}
          type="checkbox"
          checked={draft.limited}
          onChange={(event) => {
            onChange({ ...draft, limited: event.target.checked })
          }}
        />
        {t('jobs.bandwidth.limit')}
      </label>
      {!draft.limited && <p className="text-muted-foreground text-xs">{t('jobs.bandwidth.unlimitedHelp')}</p>}
      {draft.limited && (
        <>
          <div className="grid gap-3 sm:grid-cols-2">
            <RateField
              id={ids.rate}
              label={t('jobs.bandwidth.defaultRate')}
              rate={draft.defaultRate}
              unit={draft.defaultUnit}
              invalid={global.some((i) => i.code === 'defaultRange')}
              onChange={(defaultRate, defaultUnit) => {
                onChange({ ...draft, defaultRate, defaultUnit })
              }}
            />
            <div className="flex flex-col gap-1.5">
              <label htmlFor={ids.zone} className="text-sm font-medium">
                {t('jobs.bandwidth.timeZone')}
              </label>
              <input
                id={ids.zone}
                list={ids.zones}
                className={cn(inputClass, 'font-mono')}
                value={draft.timeZone}
                autoComplete="off"
                onChange={(event) => {
                  onChange({ ...draft, timeZone: event.target.value })
                }}
              />
              <datalist id={ids.zones}>
                {knownTimeZones().map((zone) => (
                  <option key={zone} value={zone} />
                ))}
              </datalist>
            </div>
          </div>
          <p className="text-muted-foreground text-xs">
            {t('jobs.bandwidth.help', { min: bandwidthLimits.minKiB })}
          </p>
          <ul className="flex flex-col gap-3" aria-label={t('jobs.bandwidth.windows')}>
            {draft.windows.map((window, position) => (
              <WindowRow
                key={window.key}
                window={window}
                position={position}
                issues={issues.filter((i) => i.index === position)}
                onChange={(next) => {
                  onChange({ ...draft, windows: draft.windows.map((w) => (w.key === window.key ? next : w)) })
                }}
                onRemove={() => {
                  onChange({ ...draft, windows: draft.windows.filter((w) => w.key !== window.key) })
                }}
              />
            ))}
          </ul>
          {global.map((issue) => (
            <p key={issue.code} role="alert" className="text-danger text-xs">
              {t(`jobs.bandwidth.issues.${issue.code}`)}
            </p>
          ))}
          <div>
            <button
              type="button"
              className={cn(secondaryButtonClass, 'inline-flex items-center gap-1.5')}
              disabled={draft.windows.length >= bandwidthLimits.maxWindows}
              onClick={() => {
                onChange({ ...draft, windows: [...draft.windows, newWindowDraft()] })
              }}
            >
              <Plus aria-hidden className="size-4" />
              {t('jobs.bandwidth.addWindow')}
            </button>
          </div>
        </>
      )}
    </fieldset>
  )
}
