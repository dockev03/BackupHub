import type { Brand } from './brand'

/** Base URL of brand assets, served by the API server (or by the dev server, see vite.config.ts). */
export const brandAssetBase = '/branding/'

/** URL of a brand image. The version changes with the brand, so a replaced logo or favicon is fetched again. */
export function brandAssetUrl(brand: Brand, file: string): string {
  const url = brandAssetBase + file
  return brand.version === undefined ? url : `${url}?v=${brand.version}`
}

/** Injects the brand tokens on :root. Values are validated by parseBrand before reaching this point. */
export function applyBrandTheme(brand: Brand, root: HTMLElement = document.documentElement): void {
  const { theme } = brand
  root.style.setProperty('--brand-accent', theme.accent)
  root.style.setProperty('--brand-accent-2', theme.accentSecondary)
  root.style.setProperty('--brand-accent-soft', theme.accentSoft)
  root.style.setProperty('--brand-accent-fg', theme.accentForeground)
  root.style.setProperty('--brand-radius', theme.radius)
  root.style.setProperty('--brand-font-sans', `'${theme.fontSans}'`)
  root.style.setProperty('--brand-font-mono', `'${theme.fontMono}'`)
}

/** Updates the document title and favicon from the brand. */
export function applyBrandDocument(brand: Brand, doc: Document = document): void {
  doc.title = brand.productName
  let icon = doc.querySelector<HTMLLinkElement>('link[rel="icon"]')
  if (icon === null) {
    icon = doc.createElement('link')
    icon.rel = 'icon'
    doc.head.appendChild(icon)
  }
  icon.href = brandAssetUrl(brand, brand.logos.favicon)
}
