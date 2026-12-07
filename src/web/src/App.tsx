import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MotionConfig } from 'framer-motion'
import { useState, type ReactNode } from 'react'
import { BrandProvider } from '@/brand/BrandProvider'
import { DesignSystemDemoPage } from '@/pages/DesignSystemDemoPage'
import { ThemeProvider } from '@/theme/ThemeProvider'

export function AppProviders({ children, client }: { children: ReactNode; client?: QueryClient }) {
  const [queryClient] = useState(() => client ?? new QueryClient())
  return (
    <QueryClientProvider client={queryClient}>
      <BrandProvider>
        <ThemeProvider>
          {/* Honors prefers-reduced-motion for every framer-motion animation. */}
          <MotionConfig reducedMotion="user">{children}</MotionConfig>
        </ThemeProvider>
      </BrandProvider>
    </QueryClientProvider>
  )
}

export function App() {
  return (
    <AppProviders>
      <DesignSystemDemoPage />
    </AppProviders>
  )
}
