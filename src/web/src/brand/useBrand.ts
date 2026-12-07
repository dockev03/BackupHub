import { use } from 'react'
import { BrandContext } from './context'
import { brandAssetUrl } from './theme'

/** Current brand (name, links, logos). Never hard-code a product name: always go through this hook. */
export function useBrand() {
  const brand = use(BrandContext)
  return {
    ...brand,
    logoUrl: (variant: 'light' | 'dark') => brandAssetUrl(brand, brand.logos[variant]),
    iconUrl: brandAssetUrl(brand, brand.logos.icon),
  }
}
