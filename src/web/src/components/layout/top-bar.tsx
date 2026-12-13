import { Bell, LogOut, Settings } from 'lucide-react'
import { useTranslation } from 'react-i18next'
import { useBrand } from '@/brand/useBrand'
import { IconButton } from '@/components/ui/icon-button'
import { PillNav, type PillNavItem } from '@/components/ui/pill-nav'
import { ThemeToggle } from '@/components/ui/theme-toggle'
import { LanguageSwitch } from './language-switch'
import { navRoutes } from './nav-routes'

export interface TopBarProps {
  activeId: string
  userInitials: string
  /** Client-side navigation (router); without it links are plain anchors. */
  onNavigate?: (href: string) => void
  onSignOut?: () => void
}

/** Brand pill on the left, centered pill navigation, actions on the right. On a phone the navigation is its own row. */
export function TopBar({ activeId, userInitials, onNavigate, onSignOut }: TopBarProps) {
  const { t } = useTranslation()
  const brand = useBrand()
  const items: PillNavItem[] = navRoutes.map(({ id, path }) => ({ id, label: t(`nav.${id}`), href: path }))

  return (
    <header className="mb-[22px] flex flex-wrap items-center justify-between gap-x-4 gap-y-3">
      <div className="bg-surface flex items-center gap-2.5 rounded-pill py-2.5 pr-[18px] pl-3 font-bold shadow-card">
        <img src={brand.iconUrl} alt="" width={28} height={28} className="size-7 rounded-[9px]" />
        <span data-testid="brand-name">{brand.productName}</span>
      </div>
      <PillNav
        items={items}
        activeId={activeId}
        label={t('nav.label')}
        onNavigate={onNavigate}
        className="max-w-full max-[720px]:order-last max-[720px]:w-full"
      />
      <div className="flex items-center gap-2">
        <LanguageSwitch className="max-[720px]:hidden" />
        <ThemeToggle className="max-[720px]:hidden" />
        <IconButton
          aria-label={t('actions.notifications')}
          alert
          onClick={() => {
            onNavigate?.('/notifications')
          }}
        >
          <Bell aria-hidden className="size-[18px]" />
        </IconButton>
        <IconButton
          aria-label={t('actions.settings')}
          onClick={() => {
            onNavigate?.('/settings')
          }}
        >
          <Settings aria-hidden className="size-[18px]" />
        </IconButton>
        {onSignOut && (
          <IconButton aria-label={t('actions.signOut')} onClick={onSignOut}>
            <LogOut aria-hidden className="size-[18px]" />
          </IconButton>
        )}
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
