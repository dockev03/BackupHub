import { useMemo } from 'react'
import { useTranslation } from 'react-i18next'

/** Locale-aware number formatters bound to the current UI language. */
export function useFormatters() {
  const { i18n } = useTranslation()
  const locale = i18n.language
  return useMemo(() => {
    const cache = new Map<number, Intl.NumberFormat>()
    const decimals = (digits: number) => {
      let format = cache.get(digits)
      if (format === undefined) {
        format = new Intl.NumberFormat(locale, {
          minimumFractionDigits: digits,
          maximumFractionDigits: digits,
        })
        cache.set(digits, format)
      }
      return format
    }
    return {
      number: (value: number, digits = 0) => decimals(digits).format(value),
      integer: (value: number) => decimals(0).format(Math.round(value)),
    }
  }, [locale])
}
