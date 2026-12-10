import { describe, expect, it } from 'vitest'
import {
  emptyDraft,
  newWindowDraft,
  presetOf,
  toDraft,
  toKiB,
  toRequest,
  validateBandwidth,
  type BandwidthDraft,
  type WindowDraft,
} from './bandwidth'

const window = (overrides: Partial<WindowDraft> = {}): WindowDraft => ({ ...newWindowDraft(), ...overrides })
const limited = (windows: WindowDraft[] = [], overrides: Partial<BandwidthDraft> = {}): BandwidthDraft => ({
  ...emptyDraft,
  limited: true,
  windows,
  ...overrides,
})
const codes = (draft: BandwidthDraft) => validateBandwidth(draft).map((i) => i.code)

describe('day labels', () => {
  it('names the sets of days the interface offers', () => {
    expect(presetOf(['mon', 'tue', 'wed', 'thu', 'fri'])).toBe('weekdays')
    expect(presetOf(['sun', 'sat'])).toBe('weekend')
    expect(presetOf(['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'])).toBe('everyday')
  })

  it('has no label for another set', () => {
    expect(presetOf(['mon', 'wed'])).toBeNull()
    expect(presetOf([])).toBeNull()
    expect(presetOf(['mon', 'tue', 'wed', 'thu', 'fri', 'sat'])).toBeNull()
  })
})

describe('rates', () => {
  it('converts Mio/s and Kio/s to Kio/s', () => {
    expect(toKiB('2', 'mib')).toBe(2048)
    expect(toKiB('1.5', 'mib')).toBe(1536)
    expect(toKiB('512', 'kib')).toBe(512)
    expect(toKiB('  ', 'kib')).toBeNull()
    expect(toKiB('abc', 'kib')).toBe('invalid')
    expect(toKiB('-3', 'kib')).toBe('invalid')
  })
})

describe('validation', () => {
  it('accepts no limit at all, whatever the draft holds', () => {
    expect(codes({ ...emptyDraft, defaultRate: 'nonsense', windows: [window({ start: 'x' })] })).toEqual([])
  })

  it('accepts an unlimited default and a plain window', () => {
    expect(codes(limited([window({ rate: '2' })]))).toEqual([])
  })

  it('refuses rates out of 1 Kio/s to 1 Tio/s', () => {
    expect(codes(limited([], { defaultRate: '0', defaultUnit: 'kib' }))).toEqual(['defaultRange'])
    expect(codes(limited([], { defaultRate: '2000000', defaultUnit: 'mib' }))).toEqual(['defaultRange'])
    expect(codes(limited([window({ rate: 'abc' })]))).toEqual(['windowRange'])
  })

  it('checks the times, the days and the zone', () => {
    expect(codes(limited([window({ start: '' })]))).toContain('time')
    expect(codes(limited([window({ start: '08:00', end: '08:00' })]))).toContain('sameTime')
    expect(codes(limited([window({ days: [] })]))).toContain('noDay')
    expect(codes(limited([], { timeZone: ' ' }))).toContain('timeZone')
  })

  it('refuses more than 16 windows', () => {
    const many = Array.from({ length: 17 }, (_, i) =>
      window({
        start: `${String(i).padStart(2, '0')}:00`,
        end: `${String(i).padStart(2, '0')}:30`,
        days: ['mon'],
      }),
    )
    expect(codes(limited(many))).toContain('tooMany')
  })

  it('refuses windows that overlap on a shared day', () => {
    const overlap = limited([
      window({ start: '08:00', end: '12:00', days: ['mon', 'tue'] }),
      window({ start: '11:00', end: '14:00', days: ['tue'] }),
    ])
    expect(validateBandwidth(overlap)).toEqual([{ code: 'overlap', index: 1 }])
  })

  it('accepts windows that touch, or share hours on other days', () => {
    expect(
      codes(
        limited([
          window({ start: '08:00', end: '12:00', days: ['mon'] }),
          window({ start: '12:00', end: '14:00', days: ['mon'] }),
          window({ start: '08:00', end: '12:00', days: ['tue'] }),
        ]),
      ),
    ).toEqual([])
  })

  it('treats a window crossing midnight as belonging to the days of its start', () => {
    // Saturday 22:00 to Sunday 06:00 covers Sunday morning: a Sunday 05:00 to 07:00 window overlaps it...
    const crossing = window({ start: '22:00', end: '06:00', days: ['sat'] })
    expect(codes(limited([crossing, window({ start: '05:00', end: '07:00', days: ['sun'] })]))).toEqual([
      'overlap',
    ])
    // ...but a Saturday morning window does not.
    expect(codes(limited([crossing, window({ start: '05:00', end: '07:00', days: ['sat'] })]))).toEqual([])
    // Sunday 22:00 to Monday 06:00 wraps over the end of the week onto Monday.
    const wrapping = window({ start: '22:00', end: '06:00', days: ['sun'] })
    expect(codes(limited([wrapping, window({ start: '01:00', end: '02:00', days: ['mon'] })]))).toEqual([
      'overlap',
    ])
  })
})

describe('conversion to and from the API', () => {
  it('sends null when the upload is not limited', () => {
    expect(toRequest(emptyDraft)).toBeNull()
  })

  it('sends the days in week order and null for unlimited rates', () => {
    const request = toRequest(
      limited([window({ days: ['sun', 'mon'], rate: '', start: '22:00', end: '06:00' })], {
        defaultRate: '512',
        defaultUnit: 'kib',
        timeZone: ' Europe/Paris ',
      }),
    )
    expect(request).toEqual({
      defaultKiBPerSecond: 512,
      timeZone: 'Europe/Paris',
      windows: [{ start: '22:00', end: '06:00', days: ['mon', 'sun'], kiBPerSecond: null }],
    })
  })

  it('reads a limit back in the unit that shows it exactly', () => {
    const draft = toDraft({
      defaultKiBPerSecond: 1024,
      timeZone: 'Europe/Paris',
      windows: [{ start: '08:00', end: '19:00', days: ['mon'], kiBPerSecond: 1500 }],
    })
    expect(draft).toMatchObject({ limited: true, defaultRate: '1', defaultUnit: 'mib' })
    expect(draft.windows[0]).toMatchObject({ rate: '1500', unit: 'kib', days: ['mon'] })
    expect(toDraft(null).limited).toBe(false)
  })
})
