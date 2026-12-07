import { useCallback, useLayoutEffect, useMemo, useState, type ReactNode } from 'react'
import type { ThemeName } from '@/brand/brand'
import { useBrand } from '@/brand/useBrand'
import { safeStorage } from '@/lib/storage'
import { ThemeContext } from './context'

export const themeStorageKey = 'bh-theme'

function initialTheme(brandDefault: ThemeName): ThemeName {
  const saved = safeStorage.get(themeStorageKey)
  if (saved === 'light' || saved === 'dark') {
    return saved
  }
  // First visit: follow the system, otherwise the brand default (light for the default brand).
  return window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : brandDefault
}

export function ThemeProvider({ children }: { children: ReactNode }) {
  const brand = useBrand()
  const [theme, setThemeState] = useState<ThemeName>(() => initialTheme(brand.theme.defaultTheme))

  useLayoutEffect(() => {
    document.documentElement.setAttribute('data-theme', theme)
  }, [theme])

  const setTheme = useCallback((next: ThemeName) => {
    safeStorage.set(themeStorageKey, next)
    setThemeState(next)
  }, [])

  const value = useMemo(() => ({ theme, setTheme }), [theme, setTheme])
  return <ThemeContext value={value}>{children}</ThemeContext>
}
