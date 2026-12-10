import type { TFunction } from 'i18next'
import { presetOf, toMinutes, type BandwidthLimit } from './bandwidth'

/** A rate in Kio/s as `512 Kio/s` or `2 Mio/s`. */
export function rateLabel(t: TFunction, kib: number | null): string {
  if (kib === null) return t('jobs.bandwidth.unlimited')
  return kib % 1024 === 0
    ? t('jobs.bandwidth.rate.mib', { value: kib / 1024 })
    : t('jobs.bandwidth.rate.kib', { value: kib })
}

/**
 * The limit in words: "1 Mio/s" alone, or "1 Mio/s, 2 Mio/s de 08:00 à 19:00 (jours ouvrés)". The days read as
 * "jours ouvrés", "week-end" or "tous les jours" when they match, else as the list of days.
 */
export function bandwidthSummary(t: TFunction, limit: BandwidthLimit | null): string {
  if (limit === null) return t('jobs.bandwidth.unlimited')
  const parts: string[] = [
    t('jobs.bandwidth.summaryDefault', { rate: rateLabel(t, limit.defaultKiBPerSecond) }),
  ]
  for (const window of limit.windows) {
    const preset = presetOf(window.days)
    const days =
      preset === null
        ? window.days.map((d) => t(`jobs.days.${d}`)).join(', ')
        : t(`jobs.dayPresets.${preset}`)
    parts.push(
      t('jobs.bandwidth.summaryWindow', {
        rate: rateLabel(t, window.kiBPerSecond),
        start: window.start,
        end: window.end,
        days,
        crossesMidnight: (toMinutes(window.end) ?? 0) <= (toMinutes(window.start) ?? 0),
      }),
    )
  }
  return parts.join(' ; ')
}
