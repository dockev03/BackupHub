export type ThemeName = 'light' | 'dark'
export type Locale = 'fr' | 'en'

export const supportedLocales: readonly Locale[] = ['fr', 'en']

export interface BrandTheme {
  accent: string
  accentSecondary: string
  accentSoft: string
  accentForeground: string
  radius: string
  defaultTheme: ThemeName
  fontSans: string
  fontMono: string
}

export interface Brand {
  productName: string
  tagline: string
  defaultLocale: Locale
  logos: { light: string; dark: string; icon: string; favicon: string }
  theme: BrandTheme
  links: { support: string; legal: string; documentation: string }
  supportEmail: string
  footer: string
  /** Changes with any text or image of the brand (set by the server); used to refresh cached assets. */
  version?: string
}

const hexColor = /^#[0-9a-fA-F]{6}$/
const cssLength = /^(?:[0-9]|[1-5][0-9]|60)px$/
const fontName = /^[\p{L}\p{N} -]{1,64}$/u
const assetFile = /^[\w-]+(?:\.[\w-]+)*\.(?:svg|png|webp|ico)$/i
const httpUrl = /^https?:\/\/[^\s"'<>]+$/i
const brandVersion = /^[0-9a-f]{1,64}$/
const email = /^[^\s@<>"]+@[^\s@<>"]+\.[^\s@<>"]+$/

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function pick(
  source: Record<string, unknown>,
  key: string,
  test: (v: string) => boolean,
  fallback: string,
): string {
  const value = source[key]
  return typeof value === 'string' && test(value) ? value : fallback
}

const text = (max: number) => (v: string) => v.trim().length > 0 && v.length <= max
const optional = (test: (v: string) => boolean) => (v: string) => v === '' || test(v)

/**
 * Validates an untrusted brand document field by field. Invalid or missing values fall back to
 * the default brand, so a typo in brand.json can never inject arbitrary CSS or break the UI.
 */
export function parseBrand(input: unknown, fallback: Brand): Brand {
  if (!isRecord(input)) {
    return fallback
  }
  const logos = isRecord(input['logos']) ? input['logos'] : {}
  const theme = isRecord(input['theme']) ? input['theme'] : {}
  const links = isRecord(input['links']) ? input['links'] : {}
  const isAsset = (v: string) => assetFile.test(v)
  const isUrl = optional((v) => httpUrl.test(v))
  const locale = input['defaultLocale']
  const defaultTheme = theme['defaultTheme']

  return {
    productName: pick(input, 'productName', text(60), fallback.productName),
    tagline: pick(input, 'tagline', optional(text(120)), fallback.tagline),
    defaultLocale: supportedLocales.find((l) => l === locale) ?? fallback.defaultLocale,
    logos: {
      light: pick(logos, 'light', isAsset, fallback.logos.light),
      dark: pick(logos, 'dark', isAsset, fallback.logos.dark),
      icon: pick(logos, 'icon', isAsset, fallback.logos.icon),
      favicon: pick(logos, 'favicon', isAsset, fallback.logos.favicon),
    },
    theme: {
      accent: pick(theme, 'accent', (v) => hexColor.test(v), fallback.theme.accent),
      accentSecondary: pick(
        theme,
        'accentSecondary',
        (v) => hexColor.test(v),
        fallback.theme.accentSecondary,
      ),
      accentSoft: pick(theme, 'accentSoft', (v) => hexColor.test(v), fallback.theme.accentSoft),
      accentForeground: pick(
        theme,
        'accentForeground',
        (v) => hexColor.test(v),
        fallback.theme.accentForeground,
      ),
      radius: pick(theme, 'radius', (v) => cssLength.test(v), fallback.theme.radius),
      defaultTheme:
        defaultTheme === 'dark' || defaultTheme === 'light' ? defaultTheme : fallback.theme.defaultTheme,
      fontSans: pick(theme, 'fontSans', (v) => fontName.test(v), fallback.theme.fontSans),
      fontMono: pick(theme, 'fontMono', (v) => fontName.test(v), fallback.theme.fontMono),
    },
    links: {
      support: pick(links, 'support', isUrl, fallback.links.support),
      legal: pick(links, 'legal', isUrl, fallback.links.legal),
      documentation: pick(links, 'documentation', isUrl, fallback.links.documentation),
    },
    supportEmail: pick(
      input,
      'supportEmail',
      optional((v) => email.test(v)),
      fallback.supportEmail,
    ),
    footer: pick(input, 'footer', optional(text(200)), fallback.footer),
    ...(typeof input['version'] === 'string' && brandVersion.test(input['version'])
      ? { version: input['version'] }
      : {}),
  }
}
