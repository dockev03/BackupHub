import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defaultBrand } from '@/brand/defaultBrand'
import i18n from '@/i18n'
import { installFakeWebAuthn } from '@/test/fakeWebAuthn'
import { renderApp, respond, stubApi, type RecordedCall } from '@/test/renderApp'

interface Server {
  available: boolean
  items: { id: string; name: string; createdAt: string; backedUp: boolean }[]
}

function install(server: Server): RecordedCall[] {
  return stubApi(({ method, url, body }) => {
    if (method === 'GET' && url === '/api/v1/branding') return respond(defaultBrand)
    if (method === 'GET' && url === '/api/v1/auth/antiforgery') return respond(undefined, 204)
    if (method === 'GET' && url === '/api/v1/auth/me') {
      return respond({
        id: 'u',
        userName: 'alice',
        displayName: null,
        roles: ['Viewer'],
        twoFactorEnabled: true,
        secondFactorVerified: true,
        insecureHttp: false,
      })
    }
    if (method === 'GET' && url === '/api/v1/auth/passkeys') {
      return respond({ available: server.available, max: 10, items: server.items })
    }
    if (method === 'POST' && url === '/api/v1/auth/passkeys/options') {
      const { code } = body as { code: string }
      return code === '123456'
        ? respond({
            rp: { id: 'localhost', name: 'localhost' },
            user: { id: 'dQ', name: 'alice', displayName: 'alice' },
            challenge: 'AQID',
            pubKeyCredParams: [{ type: 'public-key', alg: -7 }],
          })
        : respond({ title: 'Invalid code.', code: 'invalid_code' }, 400)
    }
    if (method === 'POST' && url === '/api/v1/auth/passkeys') {
      const { name } = body as { name: string }
      const item = { id: 'AQID', name, createdAt: '2026-12-15T10:00:00Z', backedUp: false }
      server.items.push(item)
      return respond(item, 201)
    }
    if (method === 'POST' && url === '/api/v1/auth/passkeys/AQID/remove') {
      server.items = []
      return respond(undefined, 204)
    }
    return undefined
  })
}

describe('settings > passkeys', () => {
  let webAuthn: ReturnType<typeof installFakeWebAuthn>
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    webAuthn = installFakeWebAuthn()
  })
  afterEach(() => {
    webAuthn.restore()
    vi.unstubAllGlobals()
  })

  it('adds a passkey with the current TOTP code, any role', async () => {
    const calls = install({ available: true, items: [] })
    const user = userEvent.setup()
    renderApp('/settings')
    const card = await screen.findByRole('region', { name: 'Passkeys' })
    expect(await within(card).findByText('Aucune passkey enregistrée.')).toBeInTheDocument()

    await user.type(within(card).getByLabelText('Nom de la passkey'), 'Portable')
    await user.type(within(card).getByLabelText(/Code/), '123 456')
    await user.click(within(card).getByRole('button', { name: 'Ajouter une passkey' }))

    expect(await within(card).findByText('Portable')).toBeInTheDocument()
    expect(webAuthn.create).toHaveBeenCalledOnce()
    expect(calls.find((c) => c.url === '/api/v1/auth/passkeys/options')?.body).toEqual({ code: '123456' })
    const added = calls.find((c) => c.method === 'POST' && c.url === '/api/v1/auth/passkeys')?.body as {
      name: string
      credential: { response: { attestationObject: string } }
    }
    expect(added.name).toBe('Portable')
    expect(added.credential.response.attestationObject).toBe('BQY')
  })

  it('reports a wrong code and never calls the authenticator', async () => {
    install({ available: true, items: [] })
    const user = userEvent.setup()
    renderApp('/settings')
    const card = await screen.findByRole('region', { name: 'Passkeys' })
    await user.type(await within(card).findByLabelText('Nom de la passkey'), 'Portable')
    await user.type(within(card).getByLabelText(/Code/), '000000')
    await user.click(within(card).getByRole('button', { name: 'Ajouter une passkey' }))

    expect(await within(card).findByText(/Code incorrect/)).toBeInTheDocument()
    expect(webAuthn.create).not.toHaveBeenCalled()
  })

  it('removes a passkey with the TOTP code', async () => {
    const calls = install({
      available: true,
      items: [{ id: 'AQID', name: 'Téléphone', createdAt: '2026-12-01T10:00:00Z', backedUp: true }],
    })
    const user = userEvent.setup()
    renderApp('/settings')
    const card = await screen.findByRole('region', { name: 'Passkeys' })
    await user.click(await within(card).findByRole('button', { name: 'Supprimer Téléphone' }))
    const row = within(card).getByTestId('passkey-row')
    await user.type(within(row).getByLabelText(/Code/), '123456')
    await user.click(within(row).getByRole('button', { name: 'Supprimer' }))

    expect(await within(card).findByText('Aucune passkey enregistrée.')).toBeInTheDocument()
    expect(calls.find((c) => c.url === '/api/v1/auth/passkeys/AQID/remove')?.body).toEqual({ code: '123456' })
  })

  it('explains why passkeys cannot be added from an IP address', async () => {
    install({ available: false, items: [] })
    renderApp('/settings')
    const card = await screen.findByRole('region', { name: 'Passkeys' })
    expect(await within(card).findByText(/nom de domaine \(pas une adresse IP\)/)).toBeInTheDocument()
    expect(within(card).queryByRole('button', { name: 'Ajouter une passkey' })).not.toBeInTheDocument()
  })
})
