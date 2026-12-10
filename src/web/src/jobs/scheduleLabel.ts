import type { TFunction } from 'i18next'
import { presetOfCron, type JobSchedule, type Retention, retentionKeys, keepsEverything } from './schedule'

/** A job's schedule in words ("Tous les jours à 02:30"), or "on demand"; an advanced expression is shown as is. */
export function scheduleSummary(t: TFunction, schedule: JobSchedule | null): string {
  if (schedule === null) return t('jobs.schedule.summary.manual')
  const preset = presetOfCron(schedule.cron)
  let text: string
  switch (preset.mode) {
    case 'daily':
      text = t('jobs.schedule.summary.daily', { time: preset.time })
      break
    case 'weekly':
      text = t('jobs.schedule.summary.weekly', {
        day: t(`jobs.schedule.weekdays.${preset.weekday ?? 'mon'}`),
        time: preset.time,
      })
      break
    case 'hours':
      text = t('jobs.schedule.summary.hours', { count: Number(preset.everyHours ?? '1') })
      break
    default:
      text = t('jobs.schedule.summary.cron', { cron: schedule.cron })
  }
  return t('jobs.schedule.summary.inZone', { text, zone: schedule.timeZone })
}

/** The kept snapshots in words ("7 quotidiens, 4 hebdomadaires"), or "everything kept". */
export function retentionSummary(t: TFunction, retention: Retention): string {
  if (keepsEverything(retention)) return t('jobs.retention.summary.all')
  return retentionKeys
    .filter((key) => retention[key] > 0)
    .map((key) => t(`jobs.retention.summary.${key}`, { count: retention[key] }))
    .join(', ')
}
