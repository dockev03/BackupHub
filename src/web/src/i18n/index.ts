import i18n from 'i18next'
import { initReactI18next } from 'react-i18next'
import { supportedLocales, type Locale } from '@/brand/brand'
import { defaultBrand } from '@/brand/defaultBrand'
import { safeStorage } from '@/lib/storage'
import enCommon from '@/locales/en/common.json'
import frCommon from '@/locales/fr/common.json'

export const resources = {
  fr: { common: frCommon },
  en: { common: enCommon },
} as const

export const localeStorageKey = 'bh-locale'

function savedLocale(): Locale | undefined {
  const saved = safeStorage.get(localeStorageKey)
  return supportedLocales.find((l) => l === saved)
}

void i18n.use(initReactI18next).init({
  resources,
  lng: savedLocale() ?? defaultBrand.defaultLocale,
  fallbackLng: 'fr',
  supportedLngs: supportedLocales,
  defaultNS: 'common',
  ns: ['common'],
  interpolation: {
    // React already escapes output.
    escapeValue: false,
    // Brand name is available to every translation as {{productName}}.
    defaultVariables: { productName: defaultBrand.productName },
  },
  returnNull: false,
})

i18n.on('languageChanged', (lng) => {
  document.documentElement.lang = lng
})
document.documentElement.lang = i18n.language

/** Applies the brand to translations: product name variable and default language. */
export function applyBrandToI18n(productName: string, defaultLocale: Locale): void {
  const interpolation = i18n.options.interpolation ?? {}
  interpolation.defaultVariables = { ...interpolation.defaultVariables, productName }
  i18n.options.interpolation = interpolation
  if (savedLocale() === undefined && i18n.language !== defaultLocale) {
    void i18n.changeLanguage(defaultLocale)
  } else {
    // Re-render translated strings that interpolate the product name.
    i18n.emit('languageChanged', i18n.language)
  }
}

export function changeLocale(locale: Locale): void {
  safeStorage.set(localeStorageKey, locale)
  void i18n.changeLanguage(locale)
}

export default i18n
