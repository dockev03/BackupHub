import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defaultBrand } from '@/brand/defaultBrand'
import i18n from '@/i18n'
import { renderWithProviders } from '@/test/render'
import { DesignSystemDemoPage } from './DesignSystemDemoPage'

function mockBrandResponse(body: unknown) {
  vi.stubGlobal(
    'fetch',
    vi.fn(() =>
      Promise.resolve(
        new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } }),
      ),
    ),
  )
}

describe('DesignSystemDemoPage', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    mockBrandResponse(defaultBrand)
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    document.documentElement.removeAttribute('style')
  })

  it('renders the base components of the reference mockup', () => {
    renderWithProviders(<DesignSystemDemoPage />)

    expect(screen.getByRole('navigation', { name: 'Navigation principale' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Tableau de bord' })).toHaveAttribute('aria-current', 'page')
    expect(screen.getByText('Sauvegardes en cours')).toBeInTheDocument()
    expect(screen.getByText('Agents en ligne')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Notifications' })).toContainElement(
      screen.getByTestId('icon-button-alert'),
    )
    const table = screen.getByRole('table')
    expect(within(table).getAllByText('Réussi')[0]?.closest('[data-status]')).toHaveAttribute(
      'data-status',
      'success',
    )
    expect(within(table).getByText('Échec').closest('[data-status]')).toHaveAttribute(
      'data-status',
      'failure',
    )
    expect(
      within(table)
        .getByText(/En cours/)
        .closest('[data-status]'),
    ).toHaveAttribute('data-status', 'running')
  })

  it('switches every visible text between French and English', async () => {
    const user = userEvent.setup()
    renderWithProviders(<DesignSystemDemoPage />)
    const frenchText = document.body.textContent

    await user.click(screen.getByRole('button', { name: 'Anglais' }))

    expect(await screen.findByText('Backups running')).toBeInTheDocument()
    expect(screen.getByRole('navigation', { name: 'Main navigation' })).toBeInTheDocument()
    expect(screen.getByText('Recent runs')).toBeInTheDocument()
    expect(screen.queryByText('Sauvegardes en cours')).not.toBeInTheDocument()
    expect(document.documentElement.lang).toBe('en')
    expect(document.body.textContent).not.toBe(frenchText)
  })

  it('applies name and accent from brand.json without code change', async () => {
    mockBrandResponse({
      ...defaultBrand,
      productName: 'Acme Safe',
      theme: { ...defaultBrand.theme, accent: '#2563EB' },
    })

    renderWithProviders(<DesignSystemDemoPage />)

    await waitFor(() => {
      expect(screen.getByTestId('brand-name')).toHaveTextContent('Acme Safe')
    })
    expect(document.documentElement.style.getPropertyValue('--brand-accent')).toBe('#2563EB')
    expect(document.title).toBe('Acme Safe')
  })

  it('toggles dark theme and persists the choice', async () => {
    const user = userEvent.setup()
    renderWithProviders(<DesignSystemDemoPage />)
    expect(document.documentElement).toHaveAttribute('data-theme', 'light')

    await user.click(screen.getByRole('button', { name: 'Thème sombre' }))

    expect(document.documentElement).toHaveAttribute('data-theme', 'dark')
    expect(window.localStorage.getItem('bh-theme')).toBe('dark')
  })
})
