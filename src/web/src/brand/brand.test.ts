import { describe, expect, it } from 'vitest'
import { parseBrand } from './brand'
import { defaultBrand } from './defaultBrand'
import { applyBrandDocument, applyBrandTheme, brandAssetUrl } from './theme'

describe('parseBrand', () => {
  it('accepts the default brand unchanged', () => {
    expect(parseBrand(defaultBrand, defaultBrand)).toEqual(defaultBrand)
  })

  it('applies a custom name and accent', () => {
    const brand = parseBrand(
      { ...defaultBrand, productName: 'Acme Safe', theme: { ...defaultBrand.theme, accent: '#2563EB' } },
      defaultBrand,
    )
    expect(brand.productName).toBe('Acme Safe')
    expect(brand.theme.accent).toBe('#2563EB')
  })

  it.each([
    ['accent', 'red; background: url(https://evil)'],
    ['accent', '#12345'],
    ['radius', '999em'],
    ['fontSans', "x'); @import url(evil"],
  ])('rejects unsafe theme value %s=%s and falls back to the default', (key, value) => {
    const brand = parseBrand(
      { ...defaultBrand, theme: { ...defaultBrand.theme, [key]: value } },
      defaultBrand,
    )
    expect(brand.theme).toEqual(defaultBrand.theme)
  })

  it('rejects logo paths that escape the brand folder or are not images', () => {
    const brand = parseBrand(
      {
        ...defaultBrand,
        logos: { light: '../secrets.svg', dark: 'logo.html', icon: 'https://x/y.png', favicon: 'f.ico' },
      },
      defaultBrand,
    )
    expect(brand.logos).toEqual({ ...defaultBrand.logos, favicon: 'f.ico' })
  })

  it('rejects non-http links and unsupported locales', () => {
    const brand = parseBrand(
      {
        ...defaultBrand,
        defaultLocale: 'de',
        links: { support: 'javascript:alert(1)', legal: '', documentation: 'https://docs.example.org' },
      },
      defaultBrand,
    )
    expect(brand.defaultLocale).toBe(defaultBrand.defaultLocale)
    expect(brand.links.support).toBe(defaultBrand.links.support)
    expect(brand.links.documentation).toBe('https://docs.example.org')
  })

  it('keeps a hexadecimal version and drops anything else', () => {
    expect(parseBrand({ ...defaultBrand, version: '0a1b2c' }, defaultBrand).version).toBe('0a1b2c')
    expect(parseBrand({ ...defaultBrand, version: '../x?y' }, defaultBrand).version).toBeUndefined()
    expect(parseBrand({ ...defaultBrand, version: 12 }, defaultBrand).version).toBeUndefined()
  })

  it('returns the fallback for non-object input', () => {
    expect(parseBrand('nope', defaultBrand)).toBe(defaultBrand)
    expect(parseBrand(null, defaultBrand)).toBe(defaultBrand)
  })
})

describe('brandAssetUrl', () => {
  it('adds the brand version so a replaced image is fetched again', () => {
    expect(brandAssetUrl({ ...defaultBrand, version: 'abc' }, 'logo.svg')).toBe('/branding/logo.svg?v=abc')
    expect(brandAssetUrl(defaultBrand, 'logo.svg')).toBe('/branding/logo.svg')
  })
})

describe('applyBrandTheme / applyBrandDocument', () => {
  it('injects brand tokens as CSS variables and sets title and favicon', () => {
    const brand = {
      ...defaultBrand,
      productName: 'Acme Safe',
      theme: { ...defaultBrand.theme, accent: '#2563EB', radius: '12px' },
    }
    applyBrandTheme(brand)
    applyBrandDocument(brand)

    const style = document.documentElement.style
    expect(style.getPropertyValue('--brand-accent')).toBe('#2563EB')
    expect(style.getPropertyValue('--brand-radius')).toBe('12px')
    expect(document.title).toBe('Acme Safe')
    expect(document.querySelector<HTMLLinkElement>('link[rel="icon"]')?.getAttribute('href')).toBe(
      `/branding/${brand.logos.favicon}`,
    )
  })
})
