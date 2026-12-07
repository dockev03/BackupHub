import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { BrandSource } from '@/brand/brandAdmin'
import { defaultBrand } from '@/brand/defaultBrand'
import i18n from '@/i18n'
import { renderWithProviders } from '@/test/render'
import { BrandAdminPage } from './BrandAdminPage'

type Brand = typeof defaultBrand & { version: string }

interface Server {
  brand: Brand
  sources: Record<string, BrandSource>
  /** Status returned for the next request that changes something, instead of applying it. */
  failNextWith?: { status: number; body?: unknown } | undefined
}

function newServer(): Server {
  return {
    brand: { ...defaultBrand, version: 'a1' },
    sources: {
      productName: 'default',
      'logo.light': 'default',
      'logo.dark': 'default',
      'logo.icon': 'default',
      'logo.favicon': 'default',
    },
  }
}

const respond = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

function state(server: Server) {
  return { brand: server.brand, sources: server.sources, overrides: {}, maxAssetBytes: 2048 }
}

interface Call {
  url: string
  method: string
  headers: Headers
  body: BodyInit | null | undefined
}

/** A tiny in-memory server for the brand endpoints. `calls` records what the screen sent. */
function stubServer(server: Server, calls: Call[] = []) {
  vi.stubGlobal(
    'fetch',
    vi.fn((url: string, init: RequestInit = {}) => {
      const method = init.method ?? 'GET'
      calls.push({ url, method, headers: new Headers(init.headers), body: init.body })
      if (url === '/api/v1/branding') {
        return Promise.resolve(respond(server.brand))
      }
      if (url === '/api/v1/admin/branding' && method === 'GET') {
        return Promise.resolve(respond(state(server)))
      }
      if (server.failNextWith !== undefined) {
        const { status, body } = server.failNextWith
        server.failNextWith = undefined
        return Promise.resolve(respond(body ?? { title: 'refused' }, status))
      }
      if (url === '/api/v1/admin/branding' && method === 'PUT') {
        const values = JSON.parse(init.body as string) as Record<string, string>
        server.brand = {
          ...server.brand,
          productName: values['productName'] ?? server.brand.productName,
          theme: { ...server.brand.theme, accent: values['accent'] ?? server.brand.theme.accent },
          version: 'a2',
        }
        server.sources['productName'] = 'database'
        return Promise.resolve(respond(state(server)))
      }
      if (url.startsWith('/api/v1/admin/branding/assets/') && method === 'PUT') {
        const slot = url.split('/').pop() ?? ''
        server.brand = {
          ...server.brand,
          logos: { ...server.brand.logos, [slot]: `custom-${slot}.png` },
          version: 'a3',
        }
        server.sources[`logo.${slot}`] = 'database'
        return Promise.resolve(respond(state(server)))
      }
      if (url.startsWith('/api/v1/admin/branding/assets/') && method === 'DELETE') {
        const slot = url.split('/').pop() ?? ''
        server.brand = {
          ...server.brand,
          logos: { ...server.brand.logos, [slot]: `default-${slot}.svg` },
          version: 'a4',
        }
        server.sources[`logo.${slot}`] = 'default'
        return Promise.resolve(respond(state(server)))
      }
      if (url === '/api/v1/admin/branding/reset' && method === 'POST') {
        server.brand = { ...defaultBrand, version: 'a5' }
        server.sources = newServer().sources
        return Promise.resolve(respond(state(server)))
      }
      return Promise.resolve(respond({ title: 'unexpected' }, 500))
    }),
  )
}

const productName = () => screen.getByLabelText('Nom du produit')

describe('BrandAdminPage', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    document.cookie = 'XSRF-TOKEN=tok; path=/'
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    document.documentElement.removeAttribute('style')
    document.cookie = 'XSRF-TOKEN=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/'
  })

  it('shows the current brand in the form and in the preview', async () => {
    stubServer(newServer())

    renderWithProviders(<BrandAdminPage />)

    expect(await screen.findByLabelText('Nom du produit')).toHaveValue(defaultBrand.productName)
    expect(screen.getByTestId('preview-name')).toHaveTextContent(defaultBrand.productName)
    expect(screen.getByTestId('image-light')).toHaveTextContent('Par défaut')
  })

  it('previews the draft in its own scope and leaves the application untouched until it is saved', async () => {
    stubServer(newServer())
    renderWithProviders(<BrandAdminPage />)
    await screen.findByLabelText('Nom du produit')

    await userEvent.clear(productName())
    await userEvent.type(productName(), 'Acme Safe')
    fireEvent.change(screen.getByLabelText("Couleur d'accent"), { target: { value: '#2563eb' } })

    expect(screen.getByTestId('preview-name')).toHaveTextContent('Acme Safe')
    expect(screen.getByTestId('preview-welcome')).toHaveTextContent('Bienvenue sur Acme Safe')
    expect(screen.getByTestId('brand-preview').style.getPropertyValue('--accent')).toBe('#2563EB')
    // The page itself still carries the saved brand.
    expect(document.documentElement.style.getPropertyValue('--brand-accent')).toBe(defaultBrand.theme.accent)
    expect(document.title).toBe(defaultBrand.productName)
  })

  it('saves the values with the anti-forgery header, then applies the brand to the whole app', async () => {
    const calls: Call[] = []
    stubServer(newServer(), calls)
    renderWithProviders(<BrandAdminPage />)
    await screen.findByLabelText('Nom du produit')
    expect(screen.getByRole('button', { name: 'Enregistrer' })).toBeDisabled()

    await userEvent.clear(productName())
    await userEvent.type(productName(), 'Acme Safe')
    fireEvent.change(screen.getByLabelText("Couleur d'accent"), { target: { value: '#2563eb' } })
    await userEvent.click(screen.getByRole('button', { name: 'Enregistrer' }))

    expect(await screen.findByText('Marque enregistrée.')).toBeInTheDocument()
    const put = calls.find((c) => c.method === 'PUT')
    expect(put?.url).toBe('/api/v1/admin/branding')
    expect(put?.headers.get('X-XSRF-TOKEN')).toBe('tok')
    expect(JSON.parse(put?.body as string)).toMatchObject({ productName: 'Acme Safe', accent: '#2563EB' })
    await waitFor(() => {
      expect(document.title).toBe('Acme Safe')
    })
    expect(document.documentElement.style.getPropertyValue('--brand-accent')).toBe('#2563EB')
    expect(screen.getByRole('button', { name: 'Enregistrer' })).toBeDisabled()
  })

  it('shows which setting the server refused, and keeps the draft', async () => {
    const server = newServer()
    stubServer(server)
    renderWithProviders(<BrandAdminPage />)
    await screen.findByLabelText('Nom du produit')
    server.failNextWith = {
      status: 400,
      body: { title: 'Validation', errors: { productName: ['Must not be empty.'] } },
    }

    await userEvent.type(productName(), ' 2')
    await userEvent.click(screen.getByRole('button', { name: 'Enregistrer' }))

    expect(await screen.findByText('Valeur refusée.')).toBeInTheDocument()
    expect(productName()).toHaveAttribute('aria-invalid', 'true')
    expect(productName()).toHaveValue(`${defaultBrand.productName} 2`)
    expect(screen.getByText("La marque n'a pas été enregistrée.")).toBeInTheDocument()
  })

  it('keeps an unsaved draft when an image is uploaded', async () => {
    stubServer(newServer())
    renderWithProviders(<BrandAdminPage />)
    await screen.findByLabelText('Nom du produit')
    await userEvent.type(productName(), ' draft')

    await userEvent.upload(
      within(screen.getByTestId('image-light')).getByLabelText('Logo clair'),
      new File(['png'], 'logo.png', { type: 'image/png' }),
    )

    await waitFor(() => {
      expect(screen.getByTestId('image-light')).toHaveTextContent('Personnalisé')
    })
    expect(productName()).toHaveValue(`${defaultBrand.productName} draft`)
  })

  it('discards the draft', async () => {
    stubServer(newServer())
    renderWithProviders(<BrandAdminPage />)
    await screen.findByLabelText('Nom du produit')

    await userEvent.type(productName(), 'x')
    await userEvent.click(screen.getByRole('button', { name: 'Annuler les modifications' }))

    expect(productName()).toHaveValue(defaultBrand.productName)
  })

  it('uploads an image as the raw file and shows the new state', async () => {
    const calls: Call[] = []
    stubServer(newServer(), calls)
    const { container } = renderWithProviders(<BrandAdminPage />)
    await screen.findByLabelText('Nom du produit')
    const file = new File(['png-bytes'], 'logo.png', { type: 'image/png' })

    await userEvent.upload(within(screen.getByTestId('image-light')).getByLabelText('Logo clair'), file)

    const put = await waitFor(() => {
      const call = calls.find((c) => c.url === '/api/v1/admin/branding/assets/light')
      expect(call).toBeDefined()
      return call
    })
    expect(put?.method).toBe('PUT')
    expect(put?.body).toBe(file)
    expect(put?.headers.get('X-XSRF-TOKEN')).toBe('tok')
    await waitFor(() => {
      expect(screen.getByTestId('image-light')).toHaveTextContent('Personnalisé')
    })
    expect(container.querySelector('[data-testid="image-light"] img')?.getAttribute('src')).toContain(
      'custom-light.png?v=a3',
    )
  })

  it('refuses an oversized file without sending it', async () => {
    const calls: Call[] = []
    stubServer(newServer(), calls)
    renderWithProviders(<BrandAdminPage />)
    await screen.findByLabelText('Nom du produit')
    const big = new File([new Uint8Array(4096)], 'big.png', { type: 'image/png' })

    await userEvent.upload(within(screen.getByTestId('image-dark')).getByLabelText('Logo sombre'), big)

    expect(await within(screen.getByTestId('image-dark')).findByRole('alert')).toHaveTextContent(
      'Fichier trop volumineux (2 Kio maximum).',
    )
    expect(calls.some((c) => c.method === 'PUT')).toBe(false)
  })

  it('explains a format refused by the server', async () => {
    const server = newServer()
    stubServer(server)
    renderWithProviders(<BrandAdminPage />)
    await screen.findByLabelText('Nom du produit')
    server.failNextWith = { status: 415 }

    await userEvent.upload(
      within(screen.getByTestId('image-icon')).getByLabelText('Icône carrée'),
      new File(['<html>'], 'fake.png', { type: 'image/png' }),
    )

    expect(await within(screen.getByTestId('image-icon')).findByRole('alert')).toHaveTextContent(
      'Format non pris en charge',
    )
  })

  it('offers to remove only an image that was uploaded', async () => {
    const calls: Call[] = []
    const server = newServer()
    server.sources['logo.favicon'] = 'database'
    stubServer(server, calls)
    renderWithProviders(<BrandAdminPage />)
    await screen.findByLabelText('Nom du produit')

    expect(
      within(screen.getByTestId('image-light')).queryByRole('button', { name: 'Retirer' }),
    ).not.toBeInTheDocument()
    await userEvent.click(
      within(screen.getByTestId('image-favicon')).getByRole('button', { name: 'Retirer' }),
    )

    await waitFor(() => {
      expect(
        calls.some((c) => c.method === 'DELETE' && c.url === '/api/v1/admin/branding/assets/favicon'),
      ).toBe(true)
    })
  })

  it('asks for a confirmation before restoring the default brand', async () => {
    const calls: Call[] = []
    stubServer(newServer(), calls)
    renderWithProviders(<BrandAdminPage />)
    await screen.findByLabelText('Nom du produit')

    await userEvent.click(screen.getByRole('button', { name: 'Rétablir la marque par défaut' }))
    expect(calls.some((c) => c.url.endsWith('/reset'))).toBe(false)
    await userEvent.click(screen.getByRole('button', { name: 'Annuler' }))
    expect(screen.getByRole('button', { name: 'Rétablir la marque par défaut' })).toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: 'Rétablir la marque par défaut' }))
    await userEvent.click(screen.getByRole('button', { name: 'Confirmer la réinitialisation' }))

    expect(await screen.findByText('La marque par défaut est rétablie.')).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'POST' && c.url === '/api/v1/admin/branding/reset')).toBe(true)
  })

  it.each([401, 403])('tells a visitor without administrator rights to sign in (%i)', async (status) => {
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) =>
        Promise.resolve(
          url === '/api/v1/branding' ? respond(defaultBrand) : respond({ title: 'no' }, status),
        ),
      ),
    )

    renderWithProviders(<BrandAdminPage />)

    expect(await screen.findByRole('alert')).toHaveTextContent('Une connexion administrateur est nécessaire')
    expect(screen.queryByLabelText('Nom du produit')).not.toBeInTheDocument()
  })

  it('is available in English', async () => {
    // A saved choice of language wins over the brand's default language.
    window.localStorage.setItem('bh-locale', 'en')
    await i18n.changeLanguage('en')
    stubServer(newServer())

    renderWithProviders(<BrandAdminPage />)

    expect(await screen.findByLabelText('Product name')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Save' })).toBeInTheDocument()
  })
})
