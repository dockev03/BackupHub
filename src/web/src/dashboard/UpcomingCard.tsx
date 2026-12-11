import { useMemo } from 'react'
import { useTranslation } from 'react-i18next'
import { useFormatBytes } from '@/lib/format'
import type { Dashboard } from './dashboardApi'

type Upcoming = Dashboard['upcoming']

/** Local calendar day (`yyyy-MM-dd`) of an instant, so the strip follows the viewer's day. */
function localDay(date: Date): string {
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`
}

/** Planned runs: a strip of the coming days (runs per day as heat dots) and the next runs in order. */
export function UpcomingCard({ upcoming }: { upcoming: Upcoming }) {
  const { t, i18n } = useTranslation()
  const bytes = useFormatBytes()
  const days = useMemo(() => {
    const perDay = new Map<string, { date: Date; runs: number; bytes: number }>()
    for (const slot of upcoming.slots) {
      const date = new Date(slot.hourStart)
      const key = localDay(date)
      const entry = perDay.get(key) ?? { date, runs: 0, bytes: 0 }
      entry.runs += slot.runs
      entry.bytes += slot.expectedBytes
      perDay.set(key, entry)
    }
    return [...perDay.entries()].map(([key, value]) => ({ key, ...value }))
  }, [upcoming.slots])
  const weekday = new Intl.DateTimeFormat(i18n.language, { weekday: 'short' })
  const time = new Intl.DateTimeFormat(i18n.language, {
    weekday: 'short',
    hour: '2-digit',
    minute: '2-digit',
  })
  const peak = Math.max(1, ...days.map((d) => d.runs))

  return (
    <div className="grid gap-4">
      <ol
        aria-label={t('dashboard.upcoming.strip', { count: upcoming.days })}
        className="grid grid-flow-col auto-cols-fr gap-2"
      >
        {days.map((day) => {
          const dots = day.runs === 0 ? 0 : Math.max(1, Math.round((day.runs / peak) * 4))
          return (
            <li key={day.key} className="bg-surface-2 rounded-2xl px-2 py-2.5 text-center">
              <span className="text-muted-foreground block text-[11px]">{weekday.format(day.date)}</span>
              <b className="block text-base tabular-nums">{day.runs}</b>
              <span aria-hidden className="mt-1 flex justify-center gap-0.5">
                {[0, 1, 2, 3].map((i) => (
                  <i
                    key={i}
                    className={
                      i < dots ? 'bg-accent size-1.5 rounded-full' : 'bg-border size-1.5 rounded-full'
                    }
                  />
                ))}
              </span>
            </li>
          )
        })}
      </ol>
      {upcoming.next.length === 0 ? (
        <p className="text-muted-foreground text-sm">{t('dashboard.upcoming.none')}</p>
      ) : (
        <ul className="grid gap-1.5 text-[13px]">
          {upcoming.next.map((run) => (
            <li
              key={`${run.jobId}-${run.at}`}
              className="grid grid-cols-[110px_1fr_auto] items-center gap-2.5"
            >
              <span className="text-muted-foreground font-mono text-[11.5px]">
                {time.format(new Date(run.at))}
              </span>
              <span className="truncate">
                <b>{run.jobName}</b> <span className="text-muted-foreground">{run.agentName}</span>
              </span>
              <span className="text-muted-foreground font-mono text-[11.5px]">
                {run.expectedBytes > 0 ? bytes(run.expectedBytes) : ''}
              </span>
            </li>
          ))}
        </ul>
      )}
    </div>
  )
}
