import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defaultBrand } from '@/brand/defaultBrand'
import i18n from '@/i18n'
import { renderApp, respond, stubApi, type RecordedCall } from '@/test/renderApp'

function install(role: 'Admin' | 'Viewer'): RecordedCall[] {
  return stubApi(({ method, url }) => {
    if (method === 'GET' && url === '/api/v1/branding') return respond(defaultBrand)
    if (method === 'GET' && url === '/api/v1/auth/me') {
      return respond({
        id: 'u',
        userName: 'alice',
        displayName: null,
        roles: [role],
        twoFactorEnabled: true,
        secondFactorVerified: true,
        insecureHttp: false,
      })
    }
    if (url === '/api/v1/settings/alerts' && method === 'GET') {
      return respond({
        quotaWarningPercent: 85,
        lateFactor: 2,
        defaultQuotaWarningPercent: 85,
        defaultLateFactor: 2,
      })
    }
    if (url === '/api/v1/settings/alerts' && method === 'PUT') {
      return respond({
        quotaWarningPercent: 90,
        lateFactor: 2,
        defaultQuotaWarningPercent: 85,
        defaultLateFactor: 2,
      })
    }
    return undefined
  })
}

describe('settings > alert thresholds', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('lets an administrator change the quota warning threshold', async () => {
    const calls = install('Admin')
    const user = userEvent.setup()
    renderApp('/settings')
    const quota = await screen.findByLabelText('Avertissement de quota (%)')
    expect(quota).toHaveValue(85)
    await user.clear(quota)
    await user.type(quota, '90')
    await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
    await screen.findByText('Seuils enregistrés.')
    expect(calls.find((c) => c.method === 'PUT')?.body).toEqual({ quotaWarningPercent: 90, lateFactor: 2 })
    expect(screen.getByRole('link', { name: 'E-mail (alertes)' })).toBeInTheDocument()
  })

  it('shows the thresholds read-only to a viewer', async () => {
    install('Viewer')
    renderApp('/settings')
    const quota = await screen.findByLabelText('Avertissement de quota (%)')
    await waitFor(() => {
      expect(quota).toBeDisabled()
    })
    expect(screen.queryByRole('button', { name: 'Enregistrer' })).not.toBeInTheDocument()
  })
})
