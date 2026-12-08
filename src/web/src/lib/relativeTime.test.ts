import { describe, expect, it } from 'vitest'
import { formatRelative } from './relativeTime'

const now = new Date('2026-12-08T12:00:00Z')
const ago = (seconds: number) => new Date(now.getTime() - seconds * 1000)

describe('formatRelative', () => {
  it.each([
    [5, 'fr', 'il y a 5 secondes'],
    [120, 'fr', 'il y a 2 minutes'],
    [3 * 3600, 'fr', 'il y a 3 heures'],
    [2 * 86_400, 'en', '2 days ago'],
    [40 * 86_400, 'en', 'last month'],
  ])('%i s ago in %s', (seconds, locale, expected) => {
    expect(formatRelative(ago(seconds), now, locale)).toBe(expected)
  })
})
