import { useState } from 'react'
import type { TFunction } from 'i18next'
import { useTranslation } from 'react-i18next'
import { dangerButtonClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { ChannelDialog } from './ChannelDialog'
import { NotificationError } from './NotificationError'
import {
  isMonitorType,
  testFailureOf,
  useChannels,
  useDeleteChannel,
  useTestChannel,
  type NotificationChannel,
  type TestFailure,
} from './notificationsApi'

type TestOutcome = 'sent' | TestFailure

/** Where to send: the channels, their test and their edition (F30, F31). */
export function ChannelsTab() {
  const { t } = useTranslation()
  const channels = useChannels()
  const test = useTestChannel()
  const [editing, setEditing] = useState<NotificationChannel | 'new' | null>(null)
  const [deleting, setDeleting] = useState<NotificationChannel | null>(null)
  const [outcomes, setOutcomes] = useState<Record<string, TestOutcome>>({})
  const [testing, setTesting] = useState<string | null>(null)

  function runTest(channel: NotificationChannel) {
    setTesting(channel.id)
    test.mutate(channel.id, {
      onSuccess: () => {
        setOutcomes((all) => ({ ...all, [channel.id]: 'sent' }))
      },
      onError: (error) => {
        setOutcomes((all) => ({ ...all, [channel.id]: testFailureOf(error) }))
      },
      onSettled: () => {
        setTesting(null)
      },
    })
  }

  let body
  if (channels.isPending) {
    body = <p role="status">{t('notifications.loading')}</p>
  } else if (channels.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('notifications.loadError')}
      </p>
    )
  } else {
    body = (
      <ul className="flex flex-col gap-3">
        {channels.data.map((channel) => (
          <li
            key={channel.id}
            data-testid="channel"
            className="bg-card rounded-card shadow-card flex flex-col gap-3 p-[22px]"
          >
            <div className="flex flex-wrap items-start justify-between gap-3">
              <div className="min-w-0">
                <h3 className="flex flex-wrap items-center gap-2 text-base font-semibold">
                  <span className="break-words">{channel.name}</span>
                  <span className="bg-surface-2 text-muted-foreground rounded-pill px-2.5 py-0.5 text-xs font-semibold">
                    {t(`notifications.types.${channel.type}`)}
                  </span>
                  {channel.isDefault && (
                    <span className="bg-accent-soft text-accent rounded-pill px-2.5 py-0.5 text-xs font-semibold">
                      {t('notifications.channel.default')}
                    </span>
                  )}
                  {!channel.enabled && (
                    <span className="bg-surface-2 text-muted-foreground rounded-pill px-2.5 py-0.5 text-xs font-semibold">
                      {t('notifications.channel.disabled')}
                    </span>
                  )}
                </h3>
                <p className="text-muted-foreground mt-1 text-sm break-words">{summaryOf(channel, t)}</p>
                <p className="text-muted-foreground mt-0.5 text-xs">
                  {t('notifications.channel.ruleCount', { count: channel.ruleCount })}
                  {isMonitorType(channel.type) ? ` · ${t('notifications.channel.monitor')}` : ''}
                </p>
              </div>
              <div className="flex flex-wrap gap-2">
                <button
                  type="button"
                  className={secondaryButtonClass}
                  disabled={testing !== null}
                  onClick={() => {
                    runTest(channel)
                  }}
                >
                  {testing === channel.id
                    ? t('notifications.channel.testing')
                    : t('notifications.channel.test')}
                </button>
                <button
                  type="button"
                  className={secondaryButtonClass}
                  onClick={() => {
                    setEditing(channel)
                  }}
                >
                  {t('notifications.edit')}
                </button>
                {!channel.isDefault && (
                  <button
                    type="button"
                    className={secondaryButtonClass}
                    onClick={() => {
                      setDeleting(channel)
                    }}
                  >
                    {t('notifications.delete')}
                  </button>
                )}
              </div>
            </div>
            <TestResult outcome={outcomes[channel.id]} />
          </li>
        ))}
      </ul>
    )
  }

  return (
    <section className="flex flex-col gap-4" aria-label={t('notifications.tabs.channels')}>
      <div className="flex flex-wrap items-center justify-between gap-3">
        <p className="text-muted-foreground max-w-2xl text-sm">{t('notifications.channelsIntro')}</p>
        <button
          type="button"
          className={primaryButtonClass}
          onClick={() => {
            setEditing('new')
          }}
        >
          {t('notifications.channel.add')}
        </button>
      </div>
      {body}
      {editing !== null && (
        <ChannelDialog
          channel={editing === 'new' ? null : editing}
          onClose={() => {
            setEditing(null)
          }}
        />
      )}
      {deleting !== null && (
        <DeleteChannelDialog
          channel={deleting}
          onClose={() => {
            setDeleting(null)
          }}
        />
      )}
    </section>
  )
}

function summaryOf(channel: NotificationChannel, t: TFunction) {
  if (channel.type === 'email') {
    return channel.recipients.length === 0
      ? t('notifications.channel.noRecipients')
      : channel.recipients.join(', ')
  }
  const parts: string[] = []
  if (channel.type === 'telegram' && channel.chatId !== null) parts.push(channel.chatId)
  if (channel.urlHost !== null) parts.push(channel.urlHost)
  if (channel.hasToken) parts.push(t('notifications.channel.hasToken'))
  return parts.join(' · ')
}

function TestResult({ outcome }: { outcome: TestOutcome | undefined }) {
  const { t } = useTranslation()
  if (outcome === undefined) return null
  if (outcome === 'sent') {
    return (
      <p role="status" className="bg-success-soft text-success rounded-xl px-3 py-2 text-sm">
        {t('notifications.test.sent')}
      </p>
    )
  }
  return (
    <p role="alert" className="bg-danger-soft text-danger rounded-xl px-3 py-2 text-sm">
      {outcome.kind === 'http'
        ? t('notifications.test.http', { status: outcome.status })
        : t(`notifications.test.${outcome.kind}`)}
    </p>
  )
}

function DeleteChannelDialog({ channel, onClose }: { channel: NotificationChannel; onClose: () => void }) {
  const { t } = useTranslation()
  const remove = useDeleteChannel()
  return (
    <Dialog
      title={t('notifications.channel.deleteTitle')}
      onClose={onClose}
      busy={remove.isPending}
      className="max-w-[480px]"
    >
      <div className="flex flex-col gap-4">
        <p className="text-sm">{t('notifications.channel.deleteBody', { name: channel.name })}</p>
        <NotificationError error={remove.error} />
        <div className="flex flex-wrap gap-2">
          <button
            type="button"
            className={dangerButtonClass}
            disabled={remove.isPending}
            onClick={() => {
              remove.mutate(channel.id, { onSuccess: onClose })
            }}
          >
            {t('notifications.delete')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={remove.isPending}
            onClick={onClose}
          >
            {t('notifications.cancel')}
          </button>
        </div>
      </div>
    </Dialog>
  )
}
