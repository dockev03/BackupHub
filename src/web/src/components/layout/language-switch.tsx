import { useTranslation } from 'react-i18next'
import { supportedLocales } from '@/brand/brand'
import { changeLocale } from '@/i18n'
import { cn } from '@/lib/utils'

/** FR / EN segment, same grammar as the theme toggle. */
export function LanguageSwitch({ className }: { className?: string }) {
  const { t, i18n } = useTranslation()
  return (
    <div
      role="group"
      aria-label={t('language.label')}
      className={cn('bg-surface flex rounded-pill p-1 shadow-card', className)}
    >
      {supportedLocales.map((locale) => (
        <button
          key={locale}
          type="button"
          lang={locale}
          aria-label={t(`language.names.${locale}`)}
          aria-pressed={i18n.language === locale}
          onClick={() => {
            changeLocale(locale)
          }}
          className={cn(
            'grid h-[34px] min-w-[34px] place-items-center rounded-full px-2 text-xs font-semibold transition-colors',
            i18n.language === locale
              ? 'bg-ink text-ink-foreground'
              : 'text-muted-foreground hover:text-foreground',
          )}
        >
          {t(`language.short.${locale}`)}
        </button>
      ))}
    </div>
  )
}
