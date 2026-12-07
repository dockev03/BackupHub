import { describe, expect, it } from 'vitest'
import { safeReturnTo } from './returnTo'

describe('safeReturnTo', () => {
  it('keeps an in-app path with its query', () => {
    expect(safeReturnTo('/audit?page=2')).toBe('/audit?page=2')
    expect(safeReturnTo('/admin/brand')).toBe('/admin/brand')
  })

  it.each([
    ['https://evil.example/'],
    ['//evil.example/'],
    ['/\\evil.example'],
    ['javascript:alert(1)'],
    ['audit'],
    ['/a\nb'],
    [''],
  ])('refuses %j (open redirect)', (raw) => {
    expect(safeReturnTo(raw)).toBe('/')
  })

  it('refuses nothing, undefined and the sign-in screens themselves', () => {
    expect(safeReturnTo(null)).toBe('/')
    expect(safeReturnTo(undefined)).toBe('/')
    expect(safeReturnTo('/login')).toBe('/')
    expect(safeReturnTo('/login/2fa?x=1')).toBe('/')
    expect(safeReturnTo('/enroll')).toBe('/')
  })
})
