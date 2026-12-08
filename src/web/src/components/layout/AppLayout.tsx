import { Outlet, useLocation, useNavigate } from 'react-router'
import { useMe, useLogout } from '@/auth/session'
import { useServerEvents } from '@/events/serverEvents'
import { LanguageSwitch } from './language-switch'
import { InsecureHttpBanner } from './InsecureHttpBanner'
import { navRoutes } from './nav-routes'
import { TopBar } from './top-bar'
import { ThemeToggle } from '@/components/ui/theme-toggle'

function initialsOf(name: string): string {
  const parts = name.split(/[\s._@-]+/).filter((part) => part.length > 0)
  const letters = parts.length > 1 ? [parts[0], parts[1]] : [parts[0]]
  return letters.map((part) => part?.charAt(0).toUpperCase() ?? '').join('') || '?'
}

/** Application shell: top bar with pill navigation (no sidebar, docs/UI.md) above the routed page. */
export function AppLayout() {
  const navigate = useNavigate()
  const { pathname } = useLocation()
  const me = useMe()
  const logout = useLogout()
  useServerEvents()
  const active = navRoutes.find(({ path }) => (path === '/' ? pathname === '/' : pathname.startsWith(path)))

  const user = me.data
  return (
    <div className="px-6 pt-5 pb-10 max-[720px]:px-4 max-[720px]:pt-3.5">
      <div className="mx-auto max-w-[1320px]">
        <TopBar
          activeId={active?.id ?? ''}
          userInitials={initialsOf(user?.displayName ?? user?.userName ?? '')}
          onNavigate={(href) => {
            void navigate(href)
          }}
          onSignOut={() => {
            logout.mutate(undefined, {
              onSettled: () => {
                void navigate('/login', { replace: true })
              },
            })
          }}
        />
        <div className="mb-4 flex justify-end gap-2 min-[721px]:hidden">
          <LanguageSwitch />
          <ThemeToggle />
        </div>
        <InsecureHttpBanner />
        <Outlet />
      </div>
    </div>
  )
}
