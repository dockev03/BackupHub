/**
 * Schedule and retention of a job (PHASE-05, docs/DATA-MODEL.md): the API shapes, the presets of the editor and the
 * rules it applies before sending. The cron expression itself is checked by the server (Cronos), through the preview.
 */
import { dayKeys, defaultTimeZone, type Day } from './bandwidth'

export interface JobSchedule {
  /** 5 fields: minute, hour, day of month, month, day of week. */
  cron: string
  /** IANA identifier, read on the agent's clock. */
  timeZone: string
  /** Run once at the agent's start when a planned run was missed. */
  catchUp: boolean
}

export type PruneMode = 'weekly' | 'eachRun'

export interface Retention {
  keepLast: number
  keepDaily: number
  keepWeekly: number
  keepMonthly: number
  keepYearly: number
  pruneMode: PruneMode
}

export const retentionKeys = ['keepLast', 'keepDaily', 'keepWeekly', 'keepMonthly', 'keepYearly'] as const
export type RetentionKey = (typeof retentionKeys)[number]

export const scheduleLimits = { maxKeep: 10_000, maxEveryHours: 23, cronLength: 128 } as const

export const scheduleModes = ['manual', 'daily', 'hours', 'weekly', 'advanced'] as const
export type ScheduleMode = (typeof scheduleModes)[number]

export interface ScheduleDraft {
  mode: ScheduleMode
  /** `HH:mm`, for daily and weekly. */
  time: string
  /** 1 to 23, as typed. */
  everyHours: string
  weekday: Day
  /** The advanced expression, as typed. */
  cron: string
  timeZone: string
  catchUp: boolean
}

export interface RetentionDraft {
  counts: Record<RetentionKey, string>
  pruneMode: PruneMode
}

export type ScheduleIssue = 'time' | 'hours' | 'cron' | 'timeZone'
export type RetentionIssue = RetentionKey

/** The default policy of a new job: a week of days, a month of weeks, a year of months. */
export const defaultRetention: Retention = {
  keepLast: 0,
  keepDaily: 7,
  keepWeekly: 4,
  keepMonthly: 12,
  keepYearly: 0,
  pruneMode: 'weekly',
}

/** Day of week in cron: 0 is Sunday. */
const cronDay: Record<Day, number> = { mon: 1, tue: 2, wed: 3, thu: 4, fri: 5, sat: 6, sun: 0 }

const timePattern = /^([01]\d|2[0-3]):([0-5]\d)$/

const pad = (value: number) => value.toString().padStart(2, '0')

/** The editor's state for a job's schedule; a new job starts daily at 02:00 in the browser's zone. */
export function toScheduleDraft(schedule: JobSchedule | null, isNew: boolean): ScheduleDraft {
  const base: ScheduleDraft = {
    mode: isNew ? 'daily' : 'manual',
    time: '02:00',
    everyHours: '6',
    weekday: 'mon',
    cron: '',
    timeZone: browserTimeZone(),
    catchUp: true,
  }
  if (schedule === null) return base
  const draft = { ...base, cron: schedule.cron, timeZone: schedule.timeZone, catchUp: schedule.catchUp }
  return { ...draft, ...presetOfCron(schedule.cron) }
}

/** The preset that writes this expression, or the advanced mode. */
export function presetOfCron(cron: string): Partial<ScheduleDraft> & { mode: ScheduleMode } {
  const fields = cron.trim().split(/\s+/)
  if (fields.length !== 5) return { mode: 'advanced' }
  const [minute, hour, dayOfMonth, month, dayOfWeek] = fields as [string, string, string, string, string]
  const plain = (value: string, max: number) => /^\d{1,2}$/.test(value) && Number(value) <= max
  if (dayOfMonth !== '*' || month !== '*') return { mode: 'advanced' }
  if (plain(minute, 59) && plain(hour, 23)) {
    const at = `${pad(Number(hour))}:${pad(Number(minute))}`
    if (dayOfWeek === '*') return { mode: 'daily', time: at }
    const day = dayKeys.find((d) => String(cronDay[d]) === dayOfWeek || (d === 'sun' && dayOfWeek === '7'))
    if (day !== undefined) return { mode: 'weekly', time: at, weekday: day }
  }
  if (minute === '0' && dayOfWeek === '*') {
    if (hour === '*') return { mode: 'hours', everyHours: '1' }
    const every = /^\*\/(\d{1,2})$/.exec(hour)
    if (every !== null && Number(every[1]) >= 1 && Number(every[1]) <= scheduleLimits.maxEveryHours) {
      return { mode: 'hours', everyHours: String(Number(every[1])) }
    }
  }
  return { mode: 'advanced' }
}

/** The expression the draft stands for; null for a job run on demand or a draft not valid yet. */
export function cronOf(draft: ScheduleDraft): string | null {
  switch (draft.mode) {
    case 'manual':
      return null
    case 'daily':
    case 'weekly': {
      const match = timePattern.exec(draft.time)
      if (match === null) return null
      const [hour, minute] = [Number(match[1]), Number(match[2])]
      return `${minute} ${hour} * * ${draft.mode === 'daily' ? '*' : cronDay[draft.weekday]}`
    }
    case 'hours': {
      const hours = everyHours(draft.everyHours)
      if (hours === null) return null
      return hours === 1 ? '0 * * * *' : `0 */${hours} * * *`
    }
    case 'advanced': {
      const cron = draft.cron.trim().split(/\s+/).join(' ')
      return cron === '' ? null : cron
    }
  }
}

function everyHours(value: string): number | null {
  if (!/^\d{1,2}$/.test(value.trim())) return null
  const hours = Number(value)
  return hours >= 1 && hours <= scheduleLimits.maxEveryHours ? hours : null
}

/** What the editor can tell before asking the server; the expression itself is the server's to judge. */
export function validateSchedule(draft: ScheduleDraft): ScheduleIssue[] {
  if (draft.mode === 'manual') return []
  const issues: ScheduleIssue[] = []
  if ((draft.mode === 'daily' || draft.mode === 'weekly') && !timePattern.test(draft.time))
    issues.push('time')
  if (draft.mode === 'hours' && everyHours(draft.everyHours) === null) issues.push('hours')
  if (draft.mode === 'advanced') {
    const cron = cronOf(draft)
    if (cron?.split(' ').length !== 5 || cron.length > scheduleLimits.cronLength) issues.push('cron')
  }
  if (draft.timeZone.trim() === '') issues.push('timeZone')
  return issues
}

export function toScheduleRequest(draft: ScheduleDraft): JobSchedule | null {
  const cron = cronOf(draft)
  return cron === null ? null : { cron, timeZone: draft.timeZone.trim(), catchUp: draft.catchUp }
}

export function toRetentionDraft(retention: Retention | null): RetentionDraft {
  const source = retention ?? defaultRetention
  return {
    counts: {
      keepLast: String(source.keepLast),
      keepDaily: String(source.keepDaily),
      keepWeekly: String(source.keepWeekly),
      keepMonthly: String(source.keepMonthly),
      keepYearly: String(source.keepYearly),
    },
    pruneMode: source.pruneMode,
  }
}

function count(value: string): number | null {
  const trimmed = value.trim()
  if (trimmed === '') return 0
  if (!/^\d+$/.test(trimmed)) return null
  const parsed = Number(trimmed)
  return parsed <= scheduleLimits.maxKeep ? parsed : null
}

export function validateRetention(draft: RetentionDraft): RetentionIssue[] {
  return retentionKeys.filter((key) => count(draft.counts[key]) === null)
}

export function toRetentionRequest(draft: RetentionDraft): Retention {
  const value = (key: RetentionKey) => count(draft.counts[key]) ?? 0
  return {
    keepLast: value('keepLast'),
    keepDaily: value('keepDaily'),
    keepWeekly: value('keepWeekly'),
    keepMonthly: value('keepMonthly'),
    keepYearly: value('keepYearly'),
    pruneMode: draft.pruneMode,
  }
}

export function keepsEverything(retention: Retention): boolean {
  return retentionKeys.every((key) => retention[key] === 0)
}

/** The browser's IANA zone, or the default one. */
export function browserTimeZone(): string {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || defaultTimeZone
  } catch {
    return defaultTimeZone
  }
}

/** A date read in the job's zone, with the zone's short name ("lun. 14 déc., 02:30 UTC+1"). */
export function formatInZone(iso: string, timeZone: string, locale: string): string {
  const options: Intl.DateTimeFormatOptions = {
    weekday: 'short',
    day: 'numeric',
    month: 'short',
    year: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
    timeZoneName: 'short',
  }
  try {
    return new Intl.DateTimeFormat(locale, { ...options, timeZone }).format(new Date(iso))
  } catch {
    return new Intl.DateTimeFormat(locale, options).format(new Date(iso))
  }
}

/** The time zones the browser knows, for the suggestions of a zone field (empty where the browser lacks the list). */
export function knownTimeZones(): string[] {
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
