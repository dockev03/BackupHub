import { useQuery } from '@tanstack/react-query'
import { useEffect, type ReactNode } from 'react'
import { applyBrandToI18n } from '@/i18n'
import { parseBrand, type Brand } from './brand'
import { BrandContext } from './context'
import { defaultBrand } from './defaultBrand'
import { applyBrandDocument, applyBrandTheme, brandAssetBase } from './theme'

/** Fetches the runtime brand. Phase 01 replaces this static file by GET /api/v1/branding. */
async function fetchBrand(signal: AbortSignal): Promise<Brand> {
  const response = await fetch(`${brandAssetBase}brand.json`, {
    signal,
    headers: { Accept: 'application/json' },
  })
  if (!response.ok) {
    throw new Error(`Brand request failed with status ${response.status}`)
  }
  return parseBrand(await response.json(), defaultBrand)
}

export function BrandProvider({ children }: { children: ReactNode }) {
  const { data } = useQuery({
    queryKey: ['branding'],
    queryFn: ({ signal }) => fetchBrand(signal),
    staleTime: Infinity,
    retry: 1,
  })
  const brand = data ?? defaultBrand

  useEffect(() => {
    applyBrandTheme(brand)
    applyBrandDocument(brand)
    applyBrandToI18n(brand.productName, brand.defaultLocale)
  }, [brand])

  return <BrandContext value={brand}>{children}</BrandContext>
}
