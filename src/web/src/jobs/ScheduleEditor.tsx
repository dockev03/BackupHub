import { CalendarClock } from 'lucide-react'
import { useEffect, useId, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { inputClass } from '@/pages/auth/fields'
import { cn } from '@/lib/utils'
import { dayKeys } from './bandwidth'
import { useSchedulePreview } from './jobsApi'
import {
  cronOf,
  formatInZone,
  knownTimeZones,
  retentionKeys,
  scheduleLimits,
  scheduleModes,
  type RetentionDraft,
  type RetentionIssue,
  type ScheduleDraft,
  type ScheduleIssue,
  validateSchedule,
} from './schedule'

/** Waits for the typing to settle before asking the server for a preview. */
function useSettled<T>(value: T, delayMs = 300): T {
  const [settled, setSettled] = useState(value)
  useEffect(() => {
    const timer = setTimeout(() => {
      setSettled(value)
    }, delayMs)
    return () => {
      clearTimeout(timer)
    }
  }, [value, delayMs])
  return settled
}

/** The next 5 runs, as the server (and the agent) work them out, in the job's time zone. */
function SchedulePreviewList({ cron, timeZone }: { cron: string | null; timeZone: string }) {
  const { t, i18n } = useTranslation()
  const settledCron = useSettled(cron)
  const settledZone = useSettled(timeZone)
  const preview = useSchedulePreview(settledCron, settledZone)
  const zoneRefused = preview.error instanceof ApiError && 'schedule.timeZone' in preview.error.errors
  // While the input settles, the last answer belongs to another expression: never show it next to the new one.
  const settling = cron !== settledCron || timeZone !== settledZone

  let content
  if (cron === null) {
    content = null
  } else if (settling || preview.isPending) {
    content = (
      <p role="status" className="text-muted-foreground text-xs">
        {t('jobs.schedule.previewLoading')}
      </p>
    )
  } else if (preview.isError) {
    content = (
      <p role="alert" className="text-danger text-xs">
        {t(zoneRefused ? 'jobs.schedule.issues.timeZoneUnknown' : 'jobs.schedule.issues.cronRefused', {
          minutes: 5,
        })}
      </p>
    )
  } else {
    content = (
      <ol className="flex flex-col gap-1 text-xs" aria-label={t('jobs.schedule.preview')}>
        {preview.data.occurrences.map((occurrence, index) => (
          <li key={occurrence} className="flex items-baseline gap-2">
            <span className="text-muted-foreground w-4 text-right tabular-nums">{index + 1}.</span>
            <time dateTime={occurrence} className="font-mono">
              {formatInZone(occurrence, preview.data.timeZone, i18n.language)}
            </time>
          </li>
        ))}
      </ol>
    )
  }

  return (
    <div className="bg-surface-2 flex flex-col gap-2 rounded-2xl p-4" data-testid="schedule-preview">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h4 className="flex items-center gap-1.5 text-sm font-semibold">
          <CalendarClock aria-hidden className="size-4" />
          {t('jobs.schedule.preview')}
        </h4>
        {cron !== null && (
          <span className="text-muted-foreground text-xs">
            {t('jobs.schedule.expression')} <code className="text-foreground font-mono">{cron}</code>
          </span>
        )}
      </div>
      {content}
    </div>
  )
}

/**
 * When a job runs on its own (PHASE-05): on demand only, presets ("daily at HH:MM", "every N hours", "weekly") or an
 * advanced 5-field cron expression, read in an IANA time zone on the agent's clock, with the next 5 runs.
 */
export function ScheduleEditor({
  draft,
  issues,
  onChange,
}: {
  draft: ScheduleDraft
  issues: ScheduleIssue[]
  onChange: (next: ScheduleDraft) => void
}) {
  const { t } = useTranslation()
  const ids = {
    time: useId(),
    hours: useId(),
    weekday: useId(),
    cron: useId(),
    zone: useId(),
    zones: useId(),
    catchUp: useId(),
  }
  const shown = (issue: ScheduleIssue) => issues.includes(issue)
  // Previewed as soon as the draft is complete, before any submit.
  const cron = validateSchedule(draft).length === 0 ? cronOf(draft) : null
  const set = (next: Partial<ScheduleDraft>) => {
    onChange({ ...draft, ...next })
  }

  return (
    <fieldset className="flex flex-col gap-3">
      <legend className="mb-1 text-sm font-semibold">{t('jobs.schedule.title')}</legend>
      <div role="radiogroup" aria-label={t('jobs.schedule.mode')} className="flex flex-wrap gap-1">
        {scheduleModes.map((mode) => (
          <button
            key={mode}
            type="button"
            role="radio"
            aria-checked={draft.mode === mode}
            className={cn(
              'rounded-pill px-3.5 py-1.5 text-xs font-semibold transition-colors',
              draft.mode === mode
                ? 'bg-ink text-ink-foreground'
                : 'bg-surface-2 text-muted-foreground hover:text-foreground',
            )}
            onClick={() => {
              set({ mode })
            }}
          >
            {t(`jobs.schedule.modes.${mode}`)}
          </button>
        ))}
      </div>
      {draft.mode === 'manual' && (
        <p className="text-muted-foreground text-xs">{t('jobs.schedule.manualHelp')}</p>
      )}
      {draft.mode !== 'manual' && (
        <>
          <div className="grid gap-3 sm:grid-cols-2">
            {draft.mode === 'weekly' && (
              <div className="flex flex-col gap-1.5">
                <label htmlFor={ids.weekday} className="text-sm font-medium">
                  {t('jobs.schedule.weekday')}
                </label>
                <select
                  id={ids.weekday}
                  className={inputClass}
                  value={draft.weekday}
                  onChange={(event) => {
                    set({ weekday: dayKeys.find((d) => d === event.target.value) ?? 'mon' })
                  }}
                >
                  {dayKeys.map((day) => (
                    <option key={day} value={day}>
                      {t(`jobs.schedule.weekdays.${day}`)}
                    </option>
                  ))}
                </select>
              </div>
            )}
            {(draft.mode === 'daily' || draft.mode === 'weekly') && (
              <div className="flex flex-col gap-1.5">
                <label htmlFor={ids.time} className="text-sm font-medium">
                  {t('jobs.schedule.time')}
                </label>
                <input
                  id={ids.time}
                  type="time"
                  className={cn(inputClass, 'font-mono')}
                  value={draft.time}
                  aria-invalid={shown('time')}
                  onChange={(event) => {
                    set({ time: event.target.value })
                  }}
                />
              </div>
            )}
            {draft.mode === 'hours' && (
              <div className="flex flex-col gap-1.5">
                <label htmlFor={ids.hours} className="text-sm font-medium">
                  {t('jobs.schedule.everyHours')}
                </label>
                <input
                  id={ids.hours}
                  inputMode="numeric"
                  className={cn(inputClass, 'font-mono')}
                  value={draft.everyHours}
                  aria-invalid={shown('hours')}
                  onChange={(event) => {
                    set({ everyHours: event.target.value })
                  }}
                />
              </div>
            )}
            {draft.mode === 'advanced' && (
              <div className="flex flex-col gap-1.5 sm:col-span-2">
                <label htmlFor={ids.cron} className="text-sm font-medium">
                  {t('jobs.schedule.cron')}
                </label>
                <input
                  id={ids.cron}
                  className={cn(inputClass, 'font-mono')}
                  value={draft.cron}
                  maxLength={scheduleLimits.cronLength}
                  spellCheck={false}
                  autoComplete="off"
                  placeholder={t('jobs.schedule.cronPlaceholder')}
                  aria-invalid={shown('cron')}
                  onChange={(event) => {
                    set({ cron: event.target.value })
                  }}
                />
                <p className="text-muted-foreground text-xs">{t('jobs.schedule.cronHelp')}</p>
              </div>
            )}
            <div className="flex flex-col gap-1.5">
              <label htmlFor={ids.zone} className="text-sm font-medium">
                {t('jobs.schedule.timeZone')}
              </label>
              <input
                id={ids.zone}
                list={ids.zones}
                className={cn(inputClass, 'font-mono')}
                value={draft.timeZone}
                autoComplete="off"
                aria-invalid={shown('timeZone')}
                onChange={(event) => {
                  set({ timeZone: event.target.value })
                }}
              />
              <datalist id={ids.zones}>
                {knownTimeZones().map((zone) => (
                  <option key={zone} value={zone} />
                ))}
              </datalist>
            </div>
          </div>
          {issues.map((issue) => (
            <p key={issue} role="alert" className="text-danger text-xs">
              {t(`jobs.schedule.issues.${issue}`, { max: scheduleLimits.maxEveryHours })}
            </p>
          ))}
          <label htmlFor={ids.catchUp} className="flex items-start gap-2 text-sm">
            <input
              id={ids.catchUp}
              type="checkbox"
              className="mt-0.5"
              checked={draft.catchUp}
              onChange={(event) => {
                set({ catchUp: event.target.checked })
              }}
            />
            <span>
              {t('jobs.schedule.catchUp')}
              <span className="text-muted-foreground block text-xs">{t('jobs.schedule.catchUpHelp')}</span>
            </span>
          </label>
          <SchedulePreviewList cron={cron} timeZone={draft.timeZone.trim()} />
        </>
      )}
    </fieldset>
  )
}

/** The snapshots a job keeps (restic forget), and when prune runs. All counts at 0 keep everything. */
export function RetentionEditor({
  draft,
  issues,
  onChange,
}: {
  draft: RetentionDraft
  issues: RetentionIssue[]
  onChange: (next: RetentionDraft) => void
}) {
  const { t } = useTranslation()
  const prefix = useId()
  return (
    <fieldset className="flex flex-col gap-3">
      <legend className="mb-1 text-sm font-semibold">{t('jobs.retention.title')}</legend>
      <div className="grid grid-cols-2 gap-3 sm:grid-cols-5">
        {retentionKeys.map((key) => (
          <div key={key} className="flex flex-col gap-1.5">
            <label htmlFor={`${prefix}-${key}`} className="text-sm font-medium">
              {t(`jobs.retention.keys.${key}`)}
            </label>
            <input
              id={`${prefix}-${key}`}
              inputMode="numeric"
              className={cn(inputClass, 'font-mono')}
              value={draft.counts[key]}
              aria-invalid={issues.includes(key)}
              onChange={(event) => {
                onChange({ ...draft, counts: { ...draft.counts, [key]: event.target.value } })
              }}
            />
          </div>
        ))}
      </div>
      <p className="text-muted-foreground text-xs">
        {t('jobs.retention.help', { max: scheduleLimits.maxKeep })}
      </p>
      {issues.length > 0 && (
        <p role="alert" className="text-danger text-xs">
          {t('jobs.retention.issue', { max: scheduleLimits.maxKeep })}
        </p>
      )}
      <div className="flex flex-col gap-1.5 sm:max-w-sm">
        <label htmlFor={`${prefix}-prune`} className="text-sm font-medium">
          {t('jobs.retention.prune')}
        </label>
        <select
          id={`${prefix}-prune`}
          className={inputClass}
          value={draft.pruneMode}
          onChange={(event) => {
            onChange({ ...draft, pruneMode: event.target.value === 'eachRun' ? 'eachRun' : 'weekly' })
          }}
        >
          <option value="weekly">{t('jobs.retention.pruneModes.weekly')}</option>
          <option value="eachRun">{t('jobs.retention.pruneModes.eachRun')}</option>
        </select>
        <p className="text-muted-foreground text-xs">{t('jobs.retention.pruneHelp')}</p>
      </div>
    </fieldset>
  )
}
