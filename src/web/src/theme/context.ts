import { createContext } from 'react'
import type { ThemeName } from '@/brand/brand'

export interface ThemeState {
  theme: ThemeName
  setTheme: (theme: ThemeName) => void
}

export const ThemeContext = createContext<ThemeState | null>(null)
