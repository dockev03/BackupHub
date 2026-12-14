import { useTranslation } from 'react-i18next'
import { useMe } from '@/auth/session'
import { ExportCard } from './ExportCard'
import { ImportCard } from './ImportCard'

/** Administration > Configuration (F45): the encrypted export of the configuration and its import (administrators). */
export function ConfigurationPage() {
  const { t } = useTranslation()
  const me = useMe()
  const isAdmin = me.data?.roles.includes('Admin') === true
  return (
    <main className="mx-auto flex w-full max-w-4xl flex-col gap-4">
      <header>
        <h1 className="text-2xl font-bold tracking-tight">{t('configuration.title')}</h1>
        <p className="text-muted-foreground text-sm">{t('configuration.subtitle')}</p>
      </header>
      {isAdmin ? (
        <>
          <p className="bg-card rounded-card shadow-card px-[22px] py-3 text-xs" data-testid="excluded-note">
            {t('configuration.excluded')}
          </p>
          <ExportCard />
          <ImportCard />
        </>
      ) : (
        !me.isPending && <p role="alert">{t('configuration.adminOnly')}</p>
      )}
    </main>
  )
}
