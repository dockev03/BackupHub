import { describe, expect, it } from 'vitest'
import {
  cronOf,
  presetOfCron,
  toRetentionDraft,
  toRetentionRequest,
  toScheduleDraft,
  toScheduleRequest,
  validateRetention,
  validateSchedule,
  type ScheduleDraft,
} from './schedule'

const draft = (overrides: Partial<ScheduleDraft>): ScheduleDraft => ({
  ...toScheduleDraft(null, true),
  timeZone: 'Europe/Paris',
  ...overrides,
})

describe('schedule presets', () => {
  it.each([
    ['30 2 * * *', { mode: 'daily', time: '02:30' }],
    ['5 0 * * *', { mode: 'daily', time: '00:05' }],
    ['0 9 * * 1', { mode: 'weekly', time: '09:00', weekday: 'mon' }],
    ['0 9 * * 0', { mode: 'weekly', time: '09:00', weekday: 'sun' }],
    ['0 9 * * 7', { mode: 'weekly', time: '09:00', weekday: 'sun' }],
    ['0 * * * *', { mode: 'hours', everyHours: '1' }],
    ['0 */6 * * *', { mode: 'hours', everyHours: '6' }],
    ['  0   */12 * * * ', { mode: 'hours', everyHours: '12' }],
    ['0 4 1 * *', { mode: 'advanced' }],
    ['0 9 * * 1-5', { mode: 'advanced' }],
    ['15 */6 * * *', { mode: 'advanced' }],
    ['0 */24 * * *', { mode: 'advanced' }],
    ['0 2 * *', { mode: 'advanced' }],
  ])('reads %s as its preset', (cron, expected) => {
    expect(presetOfCron(cron)).toEqual(expected)
  })

  it.each([
    [{ mode: 'daily', time: '02:30' }, '30 2 * * *'],
    [{ mode: 'weekly', time: '23:45', weekday: 'fri' }, '45 23 * * 5'],
    [{ mode: 'weekly', time: '06:00', weekday: 'sun' }, '0 6 * * 0'],
    [{ mode: 'hours', everyHours: '1' }, '0 * * * *'],
    [{ mode: 'hours', everyHours: '8' }, '0 */8 * * *'],
    [{ mode: 'advanced', cron: '  0 4   1 * * ' }, '0 4 1 * *'],
    [{ mode: 'manual' }, null],
    [{ mode: 'daily', time: '25:00' }, null],
    [{ mode: 'hours', everyHours: '0' }, null],
  ] as const)('writes %o as %s', (overrides, cron) => {
    expect(cronOf(draft(overrides))).toBe(cron)
  })

  it('round-trips every preset through its expression', () => {
    for (const overrides of [
      { mode: 'daily', time: '07:15' },
      { mode: 'weekly', time: '18:00', weekday: 'wed' },
      { mode: 'hours', everyHours: '3' },
    ] as const) {
      const cron = cronOf(draft(overrides)) ?? ''
      expect(presetOfCron(cron)).toMatchObject(overrides)
    }
  })

  it('starts a new job daily at 02:00, an existing one where it was', () => {
    expect(toScheduleDraft(null, true)).toMatchObject({ mode: 'daily', time: '02:00', catchUp: true })
    expect(toScheduleDraft(null, false).mode).toBe('manual')
    expect(toScheduleDraft({ cron: '0 */4 * * *', timeZone: 'UTC', catchUp: false }, false)).toMatchObject({
      mode: 'hours',
      everyHours: '4',
      timeZone: 'UTC',
      catchUp: false,
      cron: '0 */4 * * *',
    })
  })
})

describe('schedule rules', () => {
  it('lets the server judge a 5-field expression, and catches the rest', () => {
    expect(validateSchedule(draft({ mode: 'manual', timeZone: '' }))).toEqual([])
    expect(validateSchedule(draft({ mode: 'daily', time: '7h' }))).toEqual(['time'])
    expect(validateSchedule(draft({ mode: 'hours', everyHours: '24' }))).toEqual(['hours'])
    expect(validateSchedule(draft({ mode: 'advanced', cron: '' }))).toEqual(['cron'])
    expect(validateSchedule(draft({ mode: 'advanced', cron: '0 2 * *' }))).toEqual(['cron'])
    expect(validateSchedule(draft({ mode: 'advanced', cron: '0 2 * * * *' }))).toEqual(['cron'])
    expect(validateSchedule(draft({ mode: 'advanced', cron: '*/1 * * * *' }))).toEqual([])
    expect(validateSchedule(draft({ mode: 'daily', timeZone: ' ' }))).toEqual(['timeZone'])
  })

  it('sends no schedule for a job on demand', () => {
    expect(toScheduleRequest(draft({ mode: 'manual' }))).toBeNull()
    expect(
      toScheduleRequest(draft({ mode: 'daily', time: '03:00', timeZone: ' UTC ', catchUp: false })),
    ).toEqual({
      cron: '0 3 * * *',
      timeZone: 'UTC',
      catchUp: false,
    })
  })
})

describe('retention', () => {
  it('defaults a new job to 7 days, 4 weeks and 12 months, pruned weekly', () => {
    expect(toRetentionRequest(toRetentionDraft(null))).toEqual({
      keepLast: 0,
      keepDaily: 7,
      keepWeekly: 4,
      keepMonthly: 12,
      keepYearly: 0,
      pruneMode: 'weekly',
    })
  })

  it('reads an empty count as 0 and refuses what is not a count', () => {
    const value = toRetentionDraft(null)
    const counts = {
      ...value.counts,
      keepLast: '',
      keepDaily: '-1',
      keepWeekly: '1.5',
      keepMonthly: '10001',
      keepYearly: 'x',
    }
    expect(validateRetention({ ...value, counts })).toEqual([
      'keepDaily',
      'keepWeekly',
      'keepMonthly',
      'keepYearly',
    ])
    expect(
      validateRetention({ ...value, counts: { ...value.counts, keepLast: '', keepYearly: '10000' } }),
    ).toEqual([])
    expect(toRetentionRequest({ ...value, counts: { ...value.counts, keepLast: '' } }).keepLast).toBe(0)
  })
})
