import { describe, expect, it } from 'vitest'
import { recipientList, toAlertsDraft, toAlertsRequest, validateAlerts } from './alertsDraft'
import { defaultAlerts } from './jobsApi'

describe('alerts draft', () => {
  it('starts from the defaults: failure and late on, success off, nobody to tell', () => {
    expect(toAlertsRequest(toAlertsDraft(defaultAlerts))).toEqual(defaultAlerts)
  })

  it('accepts recipients on lines, commas and semicolons', () => {
    expect(recipientList('a@x.test, b@x.test;\n c@x.test\n\n')).toEqual(['a@x.test', 'b@x.test', 'c@x.test'])
  })

  it('checks the late delay: empty is automatic, otherwise 1 to 8760 whole hours', () => {
    const draft = toAlertsDraft(defaultAlerts)
    expect(validateAlerts({ ...draft, lateAfterHours: '' })).toEqual([])
    expect(validateAlerts({ ...draft, lateAfterHours: '48' })).toEqual([])
    expect(validateAlerts({ ...draft, lateAfterHours: '0' })).toEqual(['lateAfterHours'])
    expect(validateAlerts({ ...draft, lateAfterHours: '9000' })).toEqual(['lateAfterHours'])
    expect(validateAlerts({ ...draft, lateAfterHours: '1.5' })).toEqual(['lateAfterHours'])
    expect(toAlertsRequest({ ...draft, lateAfterHours: '48' }).lateAfterHours).toBe(48)
  })
})
