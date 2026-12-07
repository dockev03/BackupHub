import { use } from 'react'
import { BrandContext } from './context'
import { brandAssetBase } from './theme'

/** Current brand (name, links, logos). Never hard-code a product name: always go through this hook. */
export function useBrand() {
  const brand = use(BrandContext)
  return {
    ...brand,
    logoUrl: (variant: 'light' | 'dark') => brandAssetBase + brand.logos[variant],
    iconUrl: brandAssetBase + brand.logos.icon,
  }
}
