import { useQuery } from '@tanstack/react-query'
import { useEffect, type ReactNode } from 'react'
import { apiRequest } from '@/api/client'
import { applyBrandToI18n } from '@/i18n'
import { parseBrand, type Brand } from './brand'
import { BrandContext } from './context'
import { defaultBrand } from './defaultBrand'
import { brandQueryKey } from './queryKey'
import { applyBrandDocument, applyBrandTheme } from './theme'

/** Fetches the public brand of the instance (no session needed: the sign-in page uses it). */
async function fetchBrand(signal: AbortSignal): Promise<Brand> {
  return parseBrand(await apiRequest<unknown>(brandEndpoint, { signal }), defaultBrand)
}

const brandEndpoint = '/api/v1/branding'

export function BrandProvider({ children }: { children: ReactNode }) {
  const { data } = useQuery({
    queryKey: brandQueryKey,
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
