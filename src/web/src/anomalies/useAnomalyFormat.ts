import { useTranslation } from 'react-i18next'
import { useFormatBytes, useFormatters } from '@/lib/format'
import { formatDuration } from '@/maintenance/useDateTime'
import type { JobAnomaly } from './anomaliesApi'

/** What an anomaly measures, written as a value: bytes for the added volume, a duration for the run time. */
export function useAnomalyValue() {
  const bytes = useFormatBytes()
  return (anomaly: Pick<JobAnomaly, 'metric'>, value: number) =>
    anomaly.metric === 'dataAdded' ? bytes(value) : formatDuration(value)
}

/** « 15 times the usual », or nothing when the usual value is zero. */
export function useRatioText() {
  const { t } = useTranslation()
  const { number } = useFormatters()
  return (ratio: number | null) =>
    ratio === null ? null : t('anomalies.ratio', { ratio: number(ratio, ratio >= 10 ? 0 : 1) })
}
