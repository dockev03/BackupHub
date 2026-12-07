import defaultBrandJson from '../../../../branding/default/brand.json'
import type { Brand } from './brand'

/**
 * Default brand bundled at build time from branding/default/brand.json (single source of truth).
 * Used before the runtime brand is loaded and as a per-field fallback when it is invalid.
 */
export const defaultBrand = defaultBrandJson as Brand
