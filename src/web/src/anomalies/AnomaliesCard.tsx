import { TriangleAlert } from 'lucide-react'
import { useTranslation } from 'react-i18next'
import { Link } from 'react-router'
import { Card, CardHeader } from '@/components/ui/card'
import { useDateTime } from '@/maintenance/useDateTime'
import { useAnomalies } from './anomaliesApi'
import { useAnomalyValue, useRatioText } from './useAnomalyFormat'

const shown = 5

/** Dashboard (F35): the latest unusual backups, each one linking to the anomalies of its job. */
export function AnomaliesCard({ index, className }: { index: number; className?: string }) {
  const { t } = useTranslation()
  const anomalies = useAnomalies({ limit: shown })
  const dateTime = useDateTime()
  const valueOf = useAnomalyValue()
  const ratioOf = useRatioText()

  let body
  if (anomalies.isPending) {
    body = (
      <p role="status" className="text-muted-foreground text-sm">
        {t('anomalies.loading')}
      </p>
    )
  } else if (anomalies.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('anomalies.loadError')}
      </p>
    )
  } else if (anomalies.data.length === 0) {
    body = <p className="text-muted-foreground text-sm">{t('anomalies.none')}</p>
  } else {
    body = (
      <ul className="flex flex-col gap-2">
        {anomalies.data.map((anomaly) => (
          <li
            key={anomaly.id}
            data-testid="dashboard-anomaly"
            className="bg-warning/15 flex flex-wrap items-center gap-x-4 gap-y-1 rounded-xl px-3 py-2 text-sm"
          >
            <TriangleAlert aria-hidden="true" className="text-warning size-4 shrink-0" />
            <Link to={`/jobs/${anomaly.jobId}?tab=anomalies`} className="font-semibold underline">
              {anomaly.jobName}
            </Link>
            <span>{t(`anomalies.metrics.${anomaly.metric}`)}</span>
            <span className="font-mono">
              {t('anomalies.compare', {
                value: valueOf(anomaly, anomaly.value),
                usual: valueOf(anomaly, anomaly.usual),
              })}
            </span>
            {ratioOf(anomaly.ratio) !== null && (
              <span className="font-semibold">{ratioOf(anomaly.ratio)}</span>
            )}
            <span className="text-muted-foreground ml-auto text-xs">{dateTime(anomaly.detectedAt)}</span>
          </li>
        ))}
      </ul>
    )
  }

  return (
    <Card index={index} className={className}>
      <CardHeader title={t('anomalies.title')} />
      {body}
    </Card>
  )
}
