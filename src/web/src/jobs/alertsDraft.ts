import { lines } from './jobRules'
import type { JobAlerts } from './jobsApi'

/** Draft of the alerts form: recipients as text (one per line) and late hours as typed. */
export interface AlertsDraft {
  onFailure: boolean
  onSuccess: boolean
  onLate: boolean
  recipients: string
  lateAfterHours: string
}

export function toAlertsDraft(alerts: JobAlerts): AlertsDraft {
  return {
    onFailure: alerts.onFailure,
    onSuccess: alerts.onSuccess,
    onLate: alerts.onLate,
    recipients: alerts.recipients.join('\n'),
    lateAfterHours: alerts.lateAfterHours === null ? '' : String(alerts.lateAfterHours),
  }
}

/** Recipients may be separated by lines, commas or semicolons. */
export function recipientList(text: string): string[] {
  return lines(text.replace(/[,;]/g, '\n'))
}

export function toAlertsRequest(draft: AlertsDraft): JobAlerts {
  const hours = Number.parseInt(draft.lateAfterHours, 10)
  return {
    onFailure: draft.onFailure,
    onSuccess: draft.onSuccess,
    onLate: draft.onLate,
    recipients: recipientList(draft.recipients),
    lateAfterHours: draft.lateAfterHours.trim() === '' || Number.isNaN(hours) ? null : hours,
  }
}

export type AlertsIssue = 'lateAfterHours'

export function validateAlerts(draft: AlertsDraft): AlertsIssue[] {
  const text = draft.lateAfterHours.trim()
  if (text === '') return []
  const hours = Number(text)
  return Number.isInteger(hours) && hours >= 1 && hours <= 8760 ? [] : ['lateAfterHours']
}
