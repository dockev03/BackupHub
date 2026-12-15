import { useTranslation } from 'react-i18next'
import { useSearchParams } from 'react-router'
import { useMe } from '@/auth/session'
import { Tabs } from '@/components/ui/tabs'
import { HistoryTab } from './HistoryTab'
import { PackagesTab } from './PackagesTab'
import { RolloutsTab } from './RolloutsTab'

const tabIds = ['rollouts', 'packages', 'history'] as const
type TabId = (typeof tabIds)[number]

/**
 * Administration > Mises à jour agents (F41): the signed packages, the deployments by waves (one agent or a group, a
 * pilot first, a halt on failure) and the history of every update. Changing anything is for administrators and asks a
 * TOTP code; the server decides who may.
 */
export function UpdatesPage() {
  const { t } = useTranslation()
  const [params, setParams] = useSearchParams()
  const isAdmin = useMe().data?.roles.includes('Admin') ?? false
  const requested = params.get('tab')
  const tab: TabId = tabIds.find((id) => id === requested) ?? 'rollouts'

  return (
    <main className="flex flex-col gap-4">
      <div>
        <h1 className="text-2xl font-bold tracking-tight">{t('updates.title')}</h1>
        <p className="text-muted-foreground mt-1 text-sm">{t('updates.intro')}</p>
      </div>
      <Tabs
        label={t('updates.title')}
        value={tab}
        tabs={tabIds.map((id) => ({ id, label: t(`updates.tabs.${id}`) }))}
        onChange={(id) => {
          setParams(id === 'rollouts' ? {} : { tab: id }, { replace: true })
        }}
      >
        {tab === 'rollouts' && <RolloutsTab canEdit={isAdmin} />}
        {tab === 'packages' && <PackagesTab canEdit={isAdmin} />}
        {tab === 'history' && <HistoryTab />}
      </Tabs>
    </main>
  )
}
