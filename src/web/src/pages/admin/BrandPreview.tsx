import type { CSSProperties } from 'react'
import { useTranslation } from 'react-i18next'
import type { Brand } from '@/brand/brand'
import { brandAssetUrl } from '@/brand/theme'
import { useTheme } from '@/theme/useTheme'

function previewVariables(brand: Brand, dark: boolean): CSSProperties {
  const { theme } = brand
  // The app derives its tokens on :root, so overriding --brand-* here would change nothing: the resolved tokens are set
  // on the preview itself, which keeps the draft from leaking into the rest of the page.
  const variables: Record<string, string> = {
    '--accent': theme.accent,
    '--accent-2': theme.accentSecondary,
    '--accent-soft': dark ? 'color-mix(in srgb, var(--accent) 16%, var(--surface))' : theme.accentSoft,
    '--accent-fg': theme.accentForeground,
    '--radius-card': theme.radius,
    '--font-sans': `'${theme.fontSans}', system-ui, sans-serif`,
    '--font-mono': `'${theme.fontMono}', ui-monospace, monospace`,
  }
  return variables
}

/** Live preview of the draft brand: scoped CSS variables, images through <img> only (an SVG never runs a script). */
export function BrandPreview({ brand }: { brand: Brand }) {
  const { t } = useTranslation()
  const { theme } = useTheme()

  return (
    <section
      aria-label={t('brandAdmin.preview.title')}
      data-testid="brand-preview"
      style={previewVariables(brand, theme === 'dark')}
      className="bg-background text-foreground flex flex-col gap-4 rounded-card border p-4 font-sans"
    >
      <h2 className="text-muted-foreground text-xs font-semibold tracking-wide uppercase">
        {t('brandAdmin.preview.title')}
      </h2>

      <div className="bg-surface flex items-center gap-2.5 self-start rounded-pill py-2.5 pr-[18px] pl-3 font-bold shadow-card">
        <img
          src={brandAssetUrl(brand, brand.logos.icon)}
          alt=""
          width={28}
          height={28}
          className="size-7 rounded-[9px]"
        />
        <span data-testid="preview-name">{brand.productName}</span>
      </div>

      <div className="bg-surface flex gap-1 self-start rounded-pill p-1 shadow-card" aria-hidden>
        <span className="bg-ink text-ink-foreground rounded-pill px-3.5 py-1.5 text-xs font-semibold">
          {t('nav.dashboard')}
        </span>
        <span className="text-muted-foreground rounded-pill px-3.5 py-1.5 text-xs font-semibold">
          {t('nav.agents')}
        </span>
      </div>

      <div className="bg-surface flex flex-col gap-3 rounded-card p-5 shadow-card">
        <p className="text-base font-semibold" data-testid="preview-welcome">
          {t('brandAdmin.preview.welcome', { productName: brand.productName })}
        </p>
        {brand.tagline !== '' && <p className="text-muted-foreground text-sm">{brand.tagline}</p>}
        <div className="flex flex-wrap items-center gap-2">
          <span
            data-testid="preview-button"
            className="bg-accent text-accent-foreground rounded-pill px-4 py-2 text-sm font-semibold"
          >
            {t('brandAdmin.preview.button')}
          </span>
          <span className="bg-accent-soft text-accent rounded-pill px-3 py-1.5 text-xs font-semibold">
            {t('brandAdmin.preview.badge')}
          </span>
        </div>
      </div>

      <div className="grid grid-cols-2 gap-3">
        <figure className="bg-surface grid place-items-center gap-2 rounded-card p-4 shadow-card">
          <img
            src={brandAssetUrl(brand, brand.logos.light)}
            alt={t('brandAdmin.images.light')}
            className="h-10 max-w-full"
          />
          <figcaption className="text-muted-foreground text-xs">{t('brandAdmin.preview.onLight')}</figcaption>
        </figure>
        <figure className="bg-surface-fixed-dark grid place-items-center gap-2 rounded-card p-4 shadow-card">
          <img
            src={brandAssetUrl(brand, brand.logos.dark)}
            alt={t('brandAdmin.images.dark')}
            className="h-10 max-w-full"
          />
          <figcaption className="text-on-status text-xs opacity-70">
            {t('brandAdmin.preview.onDark')}
          </figcaption>
        </figure>
      </div>

      {brand.footer !== '' && <p className="text-muted-foreground text-center text-xs">{brand.footer}</p>}
    </section>
  )
}
