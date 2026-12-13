import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { secondaryButtonClass } from '@/agents/controls'
import { StatusBadge } from '@/components/ui/status-badge'
import { NeutralBadge } from '@/maintenance/OperationBadge'
import { useDateTime } from '@/maintenance/useDateTime'
import {
  channelTypeOf,
  deliveriesPageSize,
  deliveryEventOf,
  useDeliveries,
  type DeliveryStatus,
} from './notificationsApi'

function StatusPill({ status }: { status: DeliveryStatus }) {
  const { t } = useTranslation()
  const text = t(`notifications.deliveries.status.${status}`)
  if (status === 'sent') return <StatusBadge status="success">{text}</StatusBadge>
  if (status === 'failed') return <StatusBadge status="failure">{text}</StatusBadge>
  return <NeutralBadge status={status}>{text}</NeutralBadge>
}

/** The send log: what was sent, to which channel, and why a message did not go (code only, never a secret). */
export function DeliveriesTab() {
  const { t } = useTranslation()
  const [limit, setLimit] = useState(deliveriesPageSize)
  const deliveries = useDeliveries(limit)
  const dateTime = useDateTime()

  function eventText(event: string) {
    const known = deliveryEventOf(event)
    return known === undefined ? event : t(`notifications.events.${known}`)
  }

  function typeText(type: string) {
    const known = channelTypeOf(type)
    return known === undefined ? type : t(`notifications.types.${known}`)
  }

  let body
  if (deliveries.isPending) {
    body = <p role="status">{t('notifications.loading')}</p>
  } else if (deliveries.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('notifications.loadError')}
      </p>
    )
  } else if (deliveries.data.length === 0) {
    body = <p className="text-muted-foreground text-sm">{t('notifications.deliveries.empty')}</p>
  } else {
    body = (
      <>
        <div className="bg-card rounded-card shadow-card overflow-x-auto">
          <table className="w-full min-w-[720px] text-left text-sm">
            <caption className="sr-only">{t('notifications.tabs.deliveries')}</caption>
            <thead className="text-muted-foreground text-xs">
              <tr>
                <th scope="col" className="px-4 py-3 font-semibold">
                  {t('notifications.deliveries.date')}
                </th>
                <th scope="col" className="px-4 py-3 font-semibold">
                  {t('notifications.deliveries.event')}
                </th>
                <th scope="col" className="px-4 py-3 font-semibold">
                  {t('notifications.deliveries.channel')}
                </th>
                <th scope="col" className="px-4 py-3 font-semibold">
                  {t('notifications.deliveries.subjects')}
                </th>
                <th scope="col" className="px-4 py-3 font-semibold">
                  {t('notifications.deliveries.statusLabel')}
                </th>
                <th scope="col" className="px-4 py-3 font-semibold">
                  {t('notifications.deliveries.attempts')}
                </th>
              </tr>
            </thead>
            <tbody>
              {deliveries.data.map((delivery) => (
                <tr key={delivery.id} data-testid="delivery" className="border-t align-top">
                  <td className="px-4 py-3 whitespace-nowrap">
                    {dateTime(delivery.sentAt ?? delivery.createdAt)}
                  </td>
                  <td className="px-4 py-3">{eventText(delivery.event)}</td>
                  <td className="px-4 py-3">
                    {delivery.channelName}
                    <span className="text-muted-foreground block text-xs">
                      {typeText(delivery.channelType)}
                    </span>
                    {delivery.recipients.length > 0 && (
                      <span className="text-muted-foreground block text-xs break-all">
                        {delivery.recipients.join(', ')}
                      </span>
                    )}
                  </td>
                  <td className="px-4 py-3 break-words">{delivery.subjects.join(', ')}</td>
                  <td className="px-4 py-3">
                    <StatusPill status={delivery.status} />
                    {delivery.lastError !== null && delivery.status !== 'sent' && (
                      <span className="text-muted-foreground mt-1 block font-mono text-xs break-all">
                        {delivery.lastError}
                      </span>
                    )}
                  </td>
                  <td className="px-4 py-3">{delivery.attempts}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        {deliveries.data.length >= limit && (
          <div>
            <button
              type="button"
              className={secondaryButtonClass}
              onClick={() => {
                setLimit((n) => n + deliveriesPageSize)
              }}
            >
              {t('notifications.deliveries.more')}
            </button>
          </div>
        )}
      </>
    )
  }

  return (
    <section className="flex flex-col gap-4" aria-label={t('notifications.tabs.deliveries')}>
      <div className="flex flex-wrap items-center justify-between gap-3">
        <p className="text-muted-foreground max-w-2xl text-sm">{t('notifications.deliveriesIntro')}</p>
        <button
          type="button"
          className={secondaryButtonClass}
          disabled={deliveries.isFetching}
          onClick={() => {
            void deliveries.refetch()
          }}
        >
          {t('notifications.deliveries.refresh')}
        </button>
      </div>
      {body}
    </section>
  )
}
