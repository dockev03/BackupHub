import type { ReactNode } from 'react'
import { useBrand } from '@/brand/useBrand'
import { InsecureHttpBanner } from '@/components/layout/InsecureHttpBanner'
import { cn } from '@/lib/utils'
import { LanguageSwitch } from '@/components/layout/language-switch'
import { ThemeToggle } from '@/components/ui/theme-toggle'
import { useTheme } from '@/theme/useTheme'

/** Frame of the sign-in screens: brand logo, name and tagline above a card; usable down to a phone width. */
export function AuthShell({
  title,
  children,
  wide = false,
}: {
  title: string
  children: ReactNode
  wide?: boolean
}) {
  const brand = useBrand()
  const { theme } = useTheme()
  return (
    <div className="flex min-h-dvh flex-col px-4 py-4 sm:px-6">
      <div className="flex justify-end gap-2">
        <LanguageSwitch />
        <ThemeToggle />
      </div>
      <main
        className={cn(
          'mx-auto flex w-full flex-1 flex-col justify-center gap-6 py-8',
          wide ? 'max-w-[640px]' : 'max-w-[420px]',
        )}
      >
        <InsecureHttpBanner />
        <header className="flex flex-col items-center gap-3 text-center">
          <img
            src={brand.logoUrl(theme)}
            alt={brand.productName}
            data-testid="brand-logo"
            className="h-12 w-auto max-w-full object-contain"
          />
          <p className="text-muted-foreground text-sm">{brand.tagline}</p>
        </header>
        <section className="bg-card text-card-foreground rounded-card shadow-card flex flex-col gap-5 p-[22px] sm:p-7">
          <h1 className="text-xl font-bold tracking-tight">{title}</h1>
          {children}
        </section>
        {brand.footer.length > 0 && (
          <p className="text-muted-foreground text-center text-xs">{brand.footer}</p>
        )}
      </main>
    </div>
  )
}
