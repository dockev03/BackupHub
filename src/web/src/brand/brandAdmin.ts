import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'
import { parseBrand, type Brand } from './brand'
import { defaultBrand } from './defaultBrand'
import { brandQueryKey } from './queryKey'

/** Settings editable as text, in the flat key space of the administration API. */
export const brandFieldKeys = [
  'productName',
  'tagline',
  'defaultLocale',
  'footer',
  'accent',
  'accentSecondary',
  'accentSoft',
  'accentForeground',
  'defaultTheme',
  'radius',
  'fontSans',
  'fontMono',
  'supportLink',
  'legalLink',
  'documentationLink',
  'supportEmail',
] as const

export type BrandFieldKey = (typeof brandFieldKeys)[number]
export type BrandFormValues = Record<BrandFieldKey, string>
export type BrandSlot = 'light' | 'dark' | 'icon' | 'favicon'
export const brandSlots: readonly BrandSlot[] = ['light', 'dark', 'icon', 'favicon']

/** Where a setting comes from. */
export type BrandSource = 'database' | 'directory' | 'default'

export interface BrandAdminState {
  brand: Brand
  /** By setting key, and `logo.<slot>` for the images. */
  sources: Record<string, BrandSource>
  /** What is stored in the database. */
  overrides: Record<string, string>
  maxAssetBytes: number
}

const adminPath = '/api/v1/admin/branding'
const adminQueryKey = ['brand-admin'] as const

export function brandToFormValues(brand: Brand): BrandFormValues {
  return {
    productName: brand.productName,
    tagline: brand.tagline,
    defaultLocale: brand.defaultLocale,
    footer: brand.footer,
    accent: brand.theme.accent,
    accentSecondary: brand.theme.accentSecondary,
    accentSoft: brand.theme.accentSoft,
    accentForeground: brand.theme.accentForeground,
    defaultTheme: brand.theme.defaultTheme,
    radius: brand.theme.radius,
    fontSans: brand.theme.fontSans,
    fontMono: brand.theme.fontMono,
    supportLink: brand.links.support,
    legalLink: brand.links.legal,
    documentationLink: brand.links.documentation,
    supportEmail: brand.supportEmail,
  }
}

/** The brand with the draft values applied (unchecked input stays out of the real brand: preview only). */
export function applyFormValues(brand: Brand, values: BrandFormValues): Brand {
  return {
    ...brand,
    productName: values.productName,
    tagline: values.tagline,
    footer: values.footer,
    defaultLocale: values.defaultLocale === 'en' ? 'en' : 'fr',
    theme: {
      accent: values.accent,
      accentSecondary: values.accentSecondary,
      accentSoft: values.accentSoft,
      accentForeground: values.accentForeground,
      radius: values.radius,
      defaultTheme: values.defaultTheme === 'dark' ? 'dark' : 'light',
      fontSans: values.fontSans,
      fontMono: values.fontMono,
    },
    links: { support: values.supportLink, legal: values.legalLink, documentation: values.documentationLink },
    supportEmail: values.supportEmail,
  }
}

function parseState(raw: unknown): BrandAdminState {
  const input = raw as Partial<BrandAdminState>
  return {
    brand: parseBrand(input.brand, defaultBrand),
    sources: input.sources ?? {},
    overrides: input.overrides ?? {},
    maxAssetBytes: input.maxAssetBytes ?? 0,
  }
}

export function useBrandAdminState() {
  return useQuery({
    queryKey: adminQueryKey,
    queryFn: async ({ signal }) => parseState(await apiRequest<unknown>(adminPath, { signal })),
    // A 401/403 is an answer, not a transient failure.
    retry: false,
  })
}

/** After any change: the screen shows the new state, and the whole app reloads the public brand (title, favicon, tokens). */
function useBrandMutation<TVariables>(call: (variables: TVariables) => Promise<unknown>) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: async (variables: TVariables) => parseState(await call(variables)),
    onSuccess: async (state) => {
      client.setQueryData(adminQueryKey, state)
      await client.invalidateQueries({ queryKey: brandQueryKey })
    },
  })
}

export function useSaveBrand() {
  return useBrandMutation((values: BrandFormValues) =>
    apiRequest<unknown>(adminPath, { method: 'PUT', json: values }),
  )
}

export function useUploadBrandAsset() {
  return useBrandMutation(({ slot, file }: { slot: BrandSlot; file: File }) =>
    apiRequest<unknown>(`${adminPath}/assets/${slot}`, { method: 'PUT', body: file }),
  )
}

export function useRemoveBrandAsset() {
  return useBrandMutation((slot: BrandSlot) =>
    apiRequest<unknown>(`${adminPath}/assets/${slot}`, { method: 'DELETE' }),
  )
}

export function useResetBrand() {
  return useBrandMutation(() => apiRequest<unknown>(`${adminPath}/reset`, { method: 'POST' }))
}
