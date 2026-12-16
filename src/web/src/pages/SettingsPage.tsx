import { useTranslation } from 'react-i18next'
import { Link } from 'react-router'
import { useMe } from '@/auth/session'
import { AlertThresholdsCard } from './AlertThresholdsCard'
import { PasskeysCard } from './PasskeysCard'
import { ProtectionCard } from './ProtectionCard'

/** Settings: for now the entry to the administration screens. The server decides who may open them (Admin policy). */
export function SettingsPage() {
  const { t } = useTranslation()
  const me = useMe()
  const isAdmin = me.data?.roles.includes('Admin') === true
  return (
    <main className="flex flex-col gap-4">
      <h1 className="text-2xl font-bold tracking-tight">{t('nav.settings')}</h1>
      <AlertThresholdsCard canEdit={isAdmin} />
      <ProtectionCard canEdit={isAdmin} />
      <PasskeysCard />
      {isAdmin ? (
        <nav aria-label={t('settings.administration')} className="flex flex-col gap-2">
          <h2 className="text-muted-foreground text-sm font-semibold">{t('settings.administration')}</h2>
          <Link
            to="/admin/users"
            className="bg-card rounded-card shadow-card max-w-sm px-[22px] py-4 text-sm font-medium"
          >
            {t('settings.users')}
          </Link>
          <Link
            to="/admin/brand"
            className="bg-card rounded-card shadow-card max-w-sm px-[22px] py-4 text-sm font-medium"
          >
            {t('settings.brand')}
          </Link>
          <Link
            to="/admin/email"
            className="bg-card rounded-card shadow-card max-w-sm px-[22px] py-4 text-sm font-medium"
          >
            {t('settings.email')}
          </Link>
          <Link
            to="/notifications"
            className="bg-card rounded-card shadow-card max-w-sm px-[22px] py-4 text-sm font-medium"
          >
            {t('settings.notifications')}
          </Link>
          <Link
            to="/admin/templates"
            className="bg-card rounded-card shadow-card max-w-sm px-[22px] py-4 text-sm font-medium"
          >
            {t('settings.templates')}
          </Link>
          <Link
            to="/admin/configuration"
            className="bg-card rounded-card shadow-card max-w-sm px-[22px] py-4 text-sm font-medium"
          >
            {t('settings.configuration')}
          </Link>
          <Link
            to="/admin/updates"
            className="bg-card rounded-card shadow-card max-w-sm px-[22px] py-4 text-sm font-medium"
          >
            {t('settings.updates')}
          </Link>
        </nav>
      ) : null}
    </main>
  )
}
