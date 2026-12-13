import { useTranslation } from 'react-i18next'
import { Link } from 'react-router'
import { useDateTime } from '@/maintenance/useDateTime'
import { useAnomalies, type JobAnomaly } from './anomaliesApi'
import { useAnomalyValue, useRatioText } from './useAnomalyFormat'

/** The anomalies of a job, or of every job (then each row names its job and links to it). */
export function AnomalyList({ anomalies, showJob }: { anomalies: JobAnomaly[]; showJob: boolean }) {
  const { t } = useTranslation()
  const dateTime = useDateTime()
  const valueOf = useAnomalyValue()
  const ratioOf = useRatioText()

  return (
    <div className="bg-card rounded-card shadow-card overflow-x-auto">
      <table className="w-full min-w-[560px] text-left text-sm">
        <caption className="sr-only">{t('anomalies.title')}</caption>
        <thead className="text-muted-foreground text-xs">
          <tr>
            <th scope="col" className="px-4 py-3 font-semibold">
              {t('anomalies.date')}
            </th>
            {showJob && (
              <th scope="col" className="px-4 py-3 font-semibold">
                {t('anomalies.job')}
              </th>
            )}
            <th scope="col" className="px-4 py-3 font-semibold">
              {t('anomalies.metric')}
            </th>
            <th scope="col" className="px-4 py-3 font-semibold">
              {t('anomalies.value')}
            </th>
            <th scope="col" className="px-4 py-3 font-semibold">
              {t('anomalies.usual')}
            </th>
            <th scope="col" className="px-4 py-3 font-semibold">
              {t('anomalies.gap')}
            </th>
          </tr>
        </thead>
        <tbody>
          {anomalies.map((anomaly) => (
            <tr key={anomaly.id} data-testid="anomaly" className="border-t align-top">
              <td className="px-4 py-3 whitespace-nowrap">{dateTime(anomaly.detectedAt)}</td>
              {showJob && (
                <td className="px-4 py-3">
                  <Link
                    to={`/jobs/${anomaly.jobId}?tab=anomalies`}
                    className="text-accent font-medium underline"
                  >
                    {anomaly.jobName}
                  </Link>
                </td>
              )}
              <td className="px-4 py-3">{t(`anomalies.metrics.${anomaly.metric}`)}</td>
              <td className="px-4 py-3 font-mono">{valueOf(anomaly, anomaly.value)}</td>
              <td className="text-muted-foreground px-4 py-3 font-mono">{valueOf(anomaly, anomaly.usual)}</td>
              <td className="px-4 py-3 font-semibold">{ratioOf(anomaly.ratio) ?? t('anomalies.noRatio')}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}

/** Anomalies of one job (tab of the job page), with the loading, error and empty states. */
export function JobAnomalies({ jobId }: { jobId: string }) {
  const { t } = useTranslation()
  const query = useAnomalies({ jobId, limit: 50 })
  if (query.isPending) return <p role="status">{t('anomalies.loading')}</p>
  if (query.isError) {
    return (
      <p role="alert" className="text-danger text-sm">
        {t('anomalies.loadError')}
      </p>
    )
  }
  return (
    <section className="flex flex-col gap-3" aria-label={t('anomalies.title')}>
      <p className="text-muted-foreground max-w-2xl text-sm">{t('anomalies.jobIntro')}</p>
      {query.data.length === 0 ? (
        <p className="text-muted-foreground text-sm">{t('anomalies.empty')}</p>
      ) : (
        <AnomalyList anomalies={query.data} showJob={false} />
      )}
    </section>
  )
}
