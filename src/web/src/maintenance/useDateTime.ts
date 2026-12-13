import { useMemo } from 'react'
import { useTranslation } from 'react-i18next'

/** Formats an API instant in the language of the interface. */
export function useDateTime() {
  const { i18n } = useTranslation()
  return useMemo(() => {
    const format = new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium', timeStyle: 'short' })
    return (value: string) => format.format(new Date(value))
  }, [i18n.language])
}

/** A duration in milliseconds as `1 min 05 s`, kept short and neutral across languages. */
export function formatDuration(ms: number): string {
  const seconds = Math.max(0, Math.round(ms / 1000))
  if (seconds < 60) return `${seconds} s`
  const minutes = Math.floor(seconds / 60)
  const rest = String(seconds % 60).padStart(2, '0')
  return minutes < 60
    ? `${minutes} min ${rest} s`
    : `${Math.floor(minutes / 60)} h ${String(minutes % 60).padStart(2, '0')} min`
}
