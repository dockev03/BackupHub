import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useMe } from '@/auth/session'
import { Tabs } from '@/components/ui/tabs'
import { ChannelsTab } from './ChannelsTab'
import { DeliveriesTab } from './DeliveriesTab'
import { ReportTab } from './ReportTab'
import { RulesTab } from './RulesTab'
import { TemplatesTab } from './TemplatesTab'

type TabId = 'channels' | 'rules' | 'templates' | 'report' | 'deliveries'

/** Notifications (F30, F31, F36): channels, rules and the send log. Administrators only (the server enforces it). */
export function NotificationsPage() {
  const { t } = useTranslation()
  const me = useMe()
  const [tab, setTab] = useState<TabId>('channels')
  const isAdmin = me.data?.roles.includes('Admin') === true

  let content
  if (me.isPending) {
    content = <p role="status">{t('notifications.loading')}</p>
  } else if (!isAdmin) {
    content = (
      <p role="alert" className="text-muted-foreground text-sm">
        {t('notifications.adminOnly')}
      </p>
    )
  } else {
    content = (
      <Tabs
        label={t('notifications.tabs.label')}
        value={tab}
        onChange={(id) => {
          setTab(id as TabId)
        }}
        tabs={[
          { id: 'channels', label: t('notifications.tabs.channels') },
          { id: 'rules', label: t('notifications.tabs.rules') },
          { id: 'templates', label: t('notifications.tabs.templates') },
          { id: 'report', label: t('notifications.tabs.report') },
          { id: 'deliveries', label: t('notifications.tabs.deliveries') },
        ]}
      >
        {tab === 'channels' && <ChannelsTab />}
        {tab === 'rules' && <RulesTab />}
        {tab === 'templates' && <TemplatesTab />}
        {tab === 'report' && (
          <ReportTab
            onShowRules={() => {
              setTab('rules')
            }}
          />
        )}
        {tab === 'deliveries' && <DeliveriesTab />}
      </Tabs>
    )
  }

  return (
    <main className="flex flex-col gap-4">
      <div>
        <h1 className="text-2xl font-bold tracking-tight">{t('notifications.title')}</h1>
        <p className="text-muted-foreground mt-1 max-w-2xl text-sm">{t('notifications.intro')}</p>
      </div>
      {content}
    </main>
  )
}
