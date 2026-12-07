import { Moon, Sun } from 'lucide-react'
import { useTranslation } from 'react-i18next'
import type { ThemeName } from '@/brand/brand'
import { cn } from '@/lib/utils'
import { useTheme } from '@/theme/useTheme'

/** Two round buttons (sun/moon) in a pill segment. */
export function ThemeToggle({ className }: { className?: string }) {
  const { t } = useTranslation()
  const { theme, setTheme } = useTheme()
  const options: { value: ThemeName; label: string; icon: typeof Sun }[] = [
    { value: 'light', label: t('theme.light'), icon: Sun },
    { value: 'dark', label: t('theme.dark'), icon: Moon },
  ]

  return (
    <div
      role="group"
      aria-label={t('theme.label')}
      className={cn('bg-surface flex rounded-pill p-1 shadow-card', className)}
    >
      {options.map(({ value, label, icon: Icon }) => (
        <button
          key={value}
          type="button"
          aria-label={label}
          aria-pressed={theme === value}
          onClick={() => {
            setTheme(value)
          }}
          className={cn(
            'grid size-[34px] place-items-center rounded-full transition-colors',
            theme === value ? 'bg-ink text-ink-foreground' : 'text-muted-foreground hover:text-foreground',
          )}
        >
          <Icon aria-hidden className="size-4" />
        </button>
      ))}
    </div>
  )
}
