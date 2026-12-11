import { useId } from 'react'
import { useTranslation } from 'react-i18next'
import { Bar, BarChart, Tooltip, XAxis, YAxis } from 'recharts'
import { useFormatBytes } from '@/lib/format'
import type { VolumeDay } from './dashboardApi'

/**
 * Data added per UTC day: hatched bars, the current day in the accent (DESIGN-SYSTEM). Fixed width chart inside a
 * scrollable box keeps it exact in any container; the figures are also given as text for screen readers.
 */
export function VolumeChart({ days }: { days: readonly VolumeDay[] }) {
  const { t, i18n } = useTranslation()
  const bytes = useFormatBytes()
  const hatch = useId()
  const total = days.reduce((sum, d) => sum + d.dataAddedBytes, 0)
  const weekday = new Intl.DateTimeFormat(i18n.language, { weekday: 'narrow', timeZone: 'UTC' })
  const data = days.map((d, i) => ({
    ...d,
    label: weekday.format(new Date(`${d.day}T00:00:00Z`)),
    fill: i === days.length - 1 ? 'var(--accent)' : `url(#${hatch})`,
  }))
  return (
    <div>
      <p className="mb-2 text-[26px] font-semibold tracking-[-0.03em] tabular-nums">{bytes(total)}</p>
      <svg width="0" height="0" aria-hidden className="absolute">
        <defs>
          <pattern
            id={hatch}
            width="7"
            height="7"
            patternUnits="userSpaceOnUse"
            patternTransform="rotate(45)"
          >
            <rect width="7" height="7" fill="var(--surface-2)" />
            <line x1="0" y1="0" x2="0" y2="7" stroke="var(--subtle)" strokeWidth="2.5" />
          </pattern>
        </defs>
      </svg>
      <div
        className="text-muted-foreground"
        role="img"
        aria-label={t('dashboard.volume.aria', { total: bytes(total), days: days.length })}
      >
        <BarChart
          responsive
          width="100%"
          height={150}
          data={data}
          margin={{ top: 4, right: 0, left: 0, bottom: 0 }}
        >
          <XAxis
            dataKey="label"
            axisLine={false}
            tickLine={false}
            tick={{ fill: 'currentColor', fontSize: 11 }}
          />
          <YAxis hide />
          <Tooltip
            cursor={false}
            content={({ payload }) => {
              const item = payload[0]?.payload as (VolumeDay & { label: string }) | undefined
              if (item === undefined) return null
              return (
                <div className="bg-ink text-surface rounded-xl px-3 py-2 text-xs shadow-card">
                  <b>{item.day}</b>
                  <div>{bytes(item.dataAddedBytes)}</div>
                  <div>{t('dashboard.volume.runs', { count: item.runs })}</div>
                </div>
              )
            }}
          />
          <Bar
            dataKey="dataAddedBytes"
            radius={[6, 6, 6, 6]}
            isAnimationActive={false}
            minPointSize={3}
          ></Bar>
        </BarChart>
      </div>
    </div>
  )
}
