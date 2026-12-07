import { Bell, Settings } from 'lucide-react'
import { useTranslation } from 'react-i18next'
import { useBrand } from '@/brand/useBrand'
import { IconButton } from '@/components/ui/icon-button'
import { PillNav, type PillNavItem } from '@/components/ui/pill-nav'
import { ThemeToggle } from '@/components/ui/theme-toggle'
import { LanguageSwitch } from './language-switch'

/** Brand pill on the left, centered pill navigation, actions on the right. */
export function TopBar({ activeId, userInitials }: { activeId: string; userInitials: string }) {
  const { t } = useTranslation()
  const brand = useBrand()
  const items: PillNavItem[] = [
    { id: 'dashboard', label: t('nav.dashboard'), href: '#' },
    { id: 'agents', label: t('nav.agents'), href: '#' },
    { id: 'jobs', label: t('nav.jobs'), href: '#' },
    { id: 'runs', label: t('nav.runs'), href: '#' },
    { id: 'destinations', label: t('nav.destinations'), href: '#' },
    { id: 'audit', label: t('nav.audit'), href: '#' },
  ]

  return (
    <header className="mb-[22px] flex items-center justify-between gap-4">
      <div className="bg-surface flex items-center gap-2.5 rounded-pill py-2.5 pr-[18px] pl-3 font-bold shadow-card">
        <img src={brand.iconUrl} alt="" width={28} height={28} className="size-7 rounded-[9px]" />
        <span data-testid="brand-name">{brand.productName}</span>
      </div>
      <PillNav items={items} activeId={activeId} label={t('nav.label')} className="max-[720px]:hidden" />
      <div className="flex items-center gap-2">
        <LanguageSwitch className="max-[720px]:hidden" />
        <ThemeToggle className="max-[720px]:hidden" />
        <IconButton aria-label={t('actions.notifications')} alert>
          <Bell aria-hidden className="size-[18px]" />
        </IconButton>
        <IconButton aria-label={t('actions.settings')}>
          <Settings aria-hidden className="size-[18px]" />
        </IconButton>
        <div
          aria-hidden
          className="from-accent to-ink text-on-status grid size-[42px] place-items-center rounded-full bg-linear-135 text-sm font-bold"
        >
          {userInitials}
        </div>
      </div>
    </header>
  )
}
