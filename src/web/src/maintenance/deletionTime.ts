import { formatRelative } from '@/lib/relativeTime'

/** "in 23 hours" for a future instant of the API (the past reads "ago": a request that is overdue waits for the next pass). */
export const relativeFromNow = (instant: string, locale: string) =>
  formatRelative(new Date(instant), new Date(), locale)
