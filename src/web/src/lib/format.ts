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

/** A byte count as `12 Ko`, `3,4 Mo`... (units from the `units.size` keys, so they follow the language). */
export function useFormatBytes() {
  const { t } = useTranslation()
  const { number } = useFormatters()
  return (bytes: number): string => {
    const units = [
      ['b', 1],
      ['kb', 1024],
      ['mb', 1024 ** 2],
      ['gb', 1024 ** 3],
      ['tb', 1024 ** 4],
    ] as const
    let chosen: (typeof units)[number] = units[0]
    for (const unit of units) {
      if (bytes >= unit[1]) chosen = unit
    }
    const value = bytes / chosen[1]
    return t(`units.size.${chosen[0]}`, {
      value: number(
        value,
        chosen[0] === 'b' || value >= 100 || Math.abs(value - Math.round(value)) < 0.05 ? 0 : 1,
      ),
    })
  }
}
