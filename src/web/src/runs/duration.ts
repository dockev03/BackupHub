/** `1 h 02 min`, `3 min 05 s`, `12 s` from milliseconds (units are language neutral). */
export function formatDuration(ms: number): string {
  const total = Math.max(0, Math.round(ms / 1000))
  const hours = Math.floor(total / 3600)
  const minutes = Math.floor((total % 3600) / 60)
  const seconds = total % 60
  if (hours > 0) return `${String(hours)} h ${String(minutes).padStart(2, '0')} min`
  if (minutes > 0) return `${String(minutes)} min ${String(seconds).padStart(2, '0')} s`
  return `${String(seconds)} s`
}
