import { screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderWithProviders } from '@/test/render'
import { useBrand } from './useBrand'
import { defaultBrand } from './defaultBrand'

function Probe() {
  const brand = useBrand()
  return (
    <>
      <span data-testid="name">{brand.productName}</span>
      <img data-testid="logo" src={brand.logoUrl('light')} alt="" />
    </>
  )
}

const acme = {
  ...defaultBrand,
  productName: 'Acme Safe',
  theme: { ...defaultBrand.theme, accent: '#2563EB' },
  logos: { ...defaultBrand.logos, light: 'custom-light.svg', favicon: 'custom-favicon.png' },
  version: 'abc123',
}

afterEach(() => {
  vi.unstubAllGlobals()
  document.documentElement.removeAttribute('style')
})

describe('BrandProvider', () => {
  it('loads the brand from the API: name, tokens, title and favicon, with the version on image URLs', async () => {
    const fetchMock = vi.fn<typeof fetch>(() =>
      Promise.resolve(
        new Response(JSON.stringify(acme), { status: 200, headers: { 'Content-Type': 'application/json' } }),
      ),
    )
    vi.stubGlobal('fetch', fetchMock)

    renderWithProviders(<Probe />)

    await waitFor(() => {
      expect(screen.getByTestId('name')).toHaveTextContent('Acme Safe')
    })
    expect(fetchMock.mock.calls[0]?.[0]).toBe('/api/v1/branding')
    expect(document.title).toBe('Acme Safe')
    expect(document.documentElement.style.getPropertyValue('--brand-accent')).toBe('#2563EB')
    expect(document.querySelector('link[rel="icon"]')?.getAttribute('href')).toBe(
      '/branding/custom-favicon.png?v=abc123',
    )
    expect(screen.getByTestId('logo')).toHaveAttribute('src', '/branding/custom-light.svg?v=abc123')
  })

  it('keeps the bundled default brand when the API is unavailable', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(new Response('nope', { status: 500 }))),
    )

    renderWithProviders(<Probe />)

    await waitFor(() => {
      expect(document.title).toBe(defaultBrand.productName)
    })
    expect(screen.getByTestId('name')).toHaveTextContent(defaultBrand.productName)
    expect(screen.getByTestId('logo')).toHaveAttribute('src', `/branding/${defaultBrand.logos.light}`)
  })

  it('never lets an unsafe value from the API reach the page tokens', async () => {
    const hostile = {
      ...acme,
      theme: { ...acme.theme, accent: 'red; background: url(//evil)' },
      version: 'not hex!',
    }
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(new Response(JSON.stringify(hostile), { status: 200 }))),
    )

    renderWithProviders(<Probe />)

    await waitFor(() => {
      expect(screen.getByTestId('name')).toHaveTextContent('Acme Safe')
    })
    expect(document.documentElement.style.getPropertyValue('--brand-accent')).toBe(defaultBrand.theme.accent)
    expect(screen.getByTestId('logo').getAttribute('src')).not.toContain('?v=')
  })
})
