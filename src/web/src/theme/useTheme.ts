import { use } from 'react'
import { ThemeContext } from './context'

export function useTheme() {
  const state = use(ThemeContext)
  if (state === null) {
    throw new Error('useTheme must be used inside ThemeProvider')
  }
  return state
}
