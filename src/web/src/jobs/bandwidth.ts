/** Upload limit of a job (F12, docs/DATA-MODEL.md): the API shapes and the rules the editor applies before sending. */

export const dayKeys = ['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'] as const
export type Day = (typeof dayKeys)[number]

export interface BandwidthWindow {
  /** `HH:mm`, inclusive. */
  start: string
  /** `HH:mm`, exclusive; not after the start means the window crosses midnight. */
  end: string
  days: Day[]
  /** Null = unlimited inside the window. */
  kiBPerSecond: number | null
}

export interface BandwidthLimit {
  /** Outside every window; null = unlimited. */
  defaultKiBPerSecond: number | null
  /** IANA identifier. */
  timeZone: string
  windows: BandwidthWindow[]
}

export const bandwidthLimits = { minKiB: 1, maxKiB: 1_073_741_824, maxWindows: 16 } as const
export const defaultTimeZone = 'Europe/Paris'

export const weekdays: readonly Day[] = ['mon', 'tue', 'wed', 'thu', 'fri']
export const weekend: readonly Day[] = ['sat', 'sun']

export type DayPreset = 'weekdays' | 'weekend' | 'everyday'

const presets: Record<DayPreset, readonly Day[]> = {
  weekdays,
  weekend,
  everyday: dayKeys,
}

export const dayPresets = ['weekdays', 'weekend', 'everyday'] as const

/** The label of a set of days ("jours ouvrés", "week-end", "tous les jours"), or null when it has none. */
export function presetOf(days: readonly Day[]): DayPreset | null {
  for (const preset of dayPresets) {
    const wanted = presets[preset]
    if (days.length === wanted.length && wanted.every((d) => days.includes(d))) return preset
  }
  return null
}

export function daysOfPreset(preset: DayPreset): Day[] {
  return [...presets[preset]]
}

export type RateUnit = 'kib' | 'mib'

export interface WindowDraft {
  /** Stable React key, never sent. */
  key: string
  start: string
  end: string
  days: Day[]
  /** Empty = unlimited inside the window. */
  rate: string
  unit: RateUnit
}

export interface BandwidthDraft {
  /** False = no limit at all (the job sends `bandwidth: null`). */
  limited: boolean
  /** Empty = unlimited outside the windows. */
  defaultRate: string
  defaultUnit: RateUnit
  timeZone: string
  windows: WindowDraft[]
}

export type BandwidthIssueCode =
  'defaultRange' | 'windowRange' | 'time' | 'sameTime' | 'noDay' | 'overlap' | 'tooMany' | 'timeZone'

export interface BandwidthIssue {
  code: BandwidthIssueCode
  /** The window concerned, when the issue is about one. */
  index?: number
}

export const emptyDraft: BandwidthDraft = {
  limited: false,
  defaultRate: '',
  defaultUnit: 'mib',
  timeZone: defaultTimeZone,
  windows: [],
}

let counter = 0
export function newWindowDraft(): WindowDraft {
  counter += 1
  return {
    key: `w${String(counter)}`,
    start: '08:00',
    end: '19:00',
    days: daysOfPreset('weekdays'),
    rate: '',
    unit: 'mib',
  }
}

const timePattern = /^([01]\d|2[0-3]):([0-5]\d)$/

export function toMinutes(time: string): number | null {
  const match = timePattern.exec(time)
  return match === null ? null : Number(match[1]) * 60 + Number(match[2])
}

/** A typed number of Kio/s or Mio/s in Kio/s; null when it is empty or not a whole positive number. */
export function toKiB(rate: string, unit: RateUnit): number | null | 'invalid' {
  const trimmed = rate.trim()
  if (trimmed === '') return null
  if (!/^\d+(\.\d+)?$/.test(trimmed)) return 'invalid'
  const value = Number(trimmed) * (unit === 'mib' ? 1024 : 1)
  return Number.isFinite(value) && Number.isInteger(Math.round(value)) ? Math.round(value) : 'invalid'
}

const minutesPerDay = 1440
const minutesPerWeek = 7 * minutesPerDay

/** The minutes of the week a window covers, as `[from, to)` ranges (a window belongs to the days of its start). */
function weekRanges(window: WindowDraft): [number, number][] {
  const start = toMinutes(window.start)
  const end = toMinutes(window.end)
  if (start === null || end === null || start === end) return []
  const length = end > start ? end - start : end + minutesPerDay - start
  const ranges: [number, number][] = []
  for (const day of window.days) {
    const from = dayKeys.indexOf(day) * minutesPerDay + start
    const to = from + length
    if (to <= minutesPerWeek) {
      ranges.push([from, to])
    } else {
      ranges.push([from, minutesPerWeek], [0, to - minutesPerWeek])
    }
  }
  return ranges
}

const rangesOverlap = (a: [number, number][], b: [number, number][]) =>
  a.some(([from, to]) => b.some(([otherFrom, otherTo]) => from < otherTo && otherFrom < to))

function rateInRange(rate: string, unit: RateUnit): boolean {
  const kib = toKiB(rate, unit)
  return kib === null || (kib !== 'invalid' && kib >= bandwidthLimits.minKiB && kib <= bandwidthLimits.maxKiB)
}

/** The same rules as the server (`BandwidthLimit.TryCreate`); every issue is returned, not the first only. */
export function validateBandwidth(draft: BandwidthDraft): BandwidthIssue[] {
  if (!draft.limited) return []
  const issues: BandwidthIssue[] = []
  if (!rateInRange(draft.defaultRate, draft.defaultUnit)) issues.push({ code: 'defaultRange' })
  if (draft.timeZone.trim() === '') issues.push({ code: 'timeZone' })
  if (draft.windows.length > bandwidthLimits.maxWindows) issues.push({ code: 'tooMany' })
  draft.windows.forEach((window, index) => {
    const start = toMinutes(window.start)
    const end = toMinutes(window.end)
    if (start === null || end === null) issues.push({ code: 'time', index })
    else if (start === end) issues.push({ code: 'sameTime', index })
    if (window.days.length === 0) issues.push({ code: 'noDay', index })
    if (!rateInRange(window.rate, window.unit)) issues.push({ code: 'windowRange', index })
  })
  const ranges = draft.windows.map(weekRanges)
  for (let i = 0; i < ranges.length; i += 1) {
    for (let j = i + 1; j < ranges.length; j += 1) {
      const first = ranges[i]
      const second = ranges[j]
      if (first !== undefined && second !== undefined && rangesOverlap(first, second)) {
        issues.push({ code: 'overlap', index: j })
      }
    }
  }
  return issues
}

/** The `bandwidth` field of a create or update request: null when the upload is not limited. */
export function toRequest(draft: BandwidthDraft): BandwidthLimit | null {
  if (!draft.limited) return null
  const asKiB = (rate: string, unit: RateUnit) => {
    const kib = toKiB(rate, unit)
    return kib === 'invalid' ? null : kib
  }
  return {
    defaultKiBPerSecond: asKiB(draft.defaultRate, draft.defaultUnit),
    timeZone: draft.timeZone.trim(),
    windows: draft.windows.map((w) => ({
      start: w.start,
      end: w.end,
      days: dayKeys.filter((d) => w.days.includes(d)),
      kiBPerSecond: asKiB(w.rate, w.unit),
    })),
  }
}

function rateOf(kib: number | null): { rate: string; unit: RateUnit } {
  if (kib === null) return { rate: '', unit: 'mib' }
  return kib % 1024 === 0 ? { rate: String(kib / 1024), unit: 'mib' } : { rate: String(kib), unit: 'kib' }
}

export function toDraft(limit: BandwidthLimit | null): BandwidthDraft {
  if (limit === null) return { ...emptyDraft, windows: [] }
  const base = rateOf(limit.defaultKiBPerSecond)
  return {
    limited: true,
    defaultRate: base.rate,
    defaultUnit: base.unit,
    timeZone: limit.timeZone,
    windows: limit.windows.map((w) => {
      const { rate, unit } = rateOf(w.kiBPerSecond)
      return { ...newWindowDraft(), start: w.start, end: w.end, days: [...w.days], rate, unit }
    }),
  }
}
