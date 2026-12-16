import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defaultBrand } from '@/brand/defaultBrand'
import i18n from '@/i18n'
import { renderApp, respond, stubApi, type RecordedCall } from '@/test/renderApp'

const token = 'good-token_123'

function install(): RecordedCall[] {
  let activated = false
  return stubApi(({ method, url, body }) => {
    if (method === 'GET' && url === '/api/v1/branding') return respond(defaultBrand)
    if (method === 'GET' && url === '/api/v1/auth/antiforgery') return respond(undefined, 204)
    if (method === 'GET' && url === '/api/v1/setup/status') return respond(undefined, 404)
    if (method === 'GET' && url === '/api/v1/auth/me') {
      return activated
        ? respond({
            id: 'u2',
            userName: 'camille',
            displayName: 'Camille',
            roles: ['Viewer'],
            twoFactorEnabled: false,
            secondFactorVerified: false,
            insecureHttp: false,
          })
        : respond({ title: 'Unauthorized' }, 401)
    }
    const request = body as { token: string; password?: string }
    if (method === 'POST' && url === '/api/v1/activation/check') {
      return request.token === token
        ? respond({ userName: 'camille', displayName: 'Camille' })
        : respond({ title: 'Invalid link.', code: 'invalid_link' }, 404)
    }
    if (method === 'POST' && url === '/api/v1/activation') {
      if ((request.password ?? '').length < 12) {
        return respond({ title: 'x', errors: { PasswordTooShort: ['Too short.'] } }, 400)
      }
      activated = true
      return respond({ status: 'twoFactorEnrollmentRequired' })
    }
    if (method === 'POST' && url === '/api/v1/auth/2fa/setup') {
      return respond({ sharedKey: 'ABCD EFGH', authenticatorUri: 'otpauth://totp/x?secret=ABCDEFGH' })
    }
    return undefined
  })
}

describe('activation link', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
  })
  afterEach(() => {
    window.location.hash = ''
    vi.unstubAllGlobals()
  })

  it('names the account, lets the person choose a password, then sends them to the 2FA enrolment', async () => {
    window.location.hash = `#${token}`
    const calls = install()
    const user = userEvent.setup()
    renderApp('/activate')

    expect(await screen.findByText(/Bienvenue Camille/)).toBeInTheDocument()
    expect(screen.getByLabelText('Identifiant')).toHaveValue('camille')

    await user.type(screen.getByLabelText('Mot de passe'), 'short')
    await user.type(screen.getByLabelText('Confirmer le mot de passe'), 'other')
    await user.click(screen.getByRole('button', { name: 'Choisir ce mot de passe' }))
    expect(screen.getByText('Les deux mots de passe ne correspondent pas.')).toBeInTheDocument()
    expect(calls.filter((c) => c.url === '/api/v1/activation')).toHaveLength(0)

    await user.clear(screen.getByLabelText('Confirmer le mot de passe'))
    await user.type(screen.getByLabelText('Confirmer le mot de passe'), 'short')
    await user.click(screen.getByRole('button', { name: 'Choisir ce mot de passe' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('Mot de passe trop court.')

    const strong = 'a long and strong phrase'
    await user.clear(screen.getByLabelText('Mot de passe'))
    await user.type(screen.getByLabelText('Mot de passe'), strong)
    await user.clear(screen.getByLabelText('Confirmer le mot de passe'))
    await user.type(screen.getByLabelText('Confirmer le mot de passe'), strong)
    await user.click(screen.getByRole('button', { name: 'Choisir ce mot de passe' }))

    await waitFor(() => {
      expect(screen.getByTestId('where')).toHaveTextContent('/enroll')
    })
    expect(calls.filter((c) => c.url === '/api/v1/activation').at(-1)?.body).toEqual({
      token,
      password: strong,
    })
    // The spent token leaves the address bar.
    expect(window.location.hash).toBe('')
  })

  it('says when the link is unknown, used or expired', async () => {
    window.location.hash = '#unknown'
    install()
    renderApp('/activate')
    expect(await screen.findByText(/invalide, déjà utilisé ou expiré/)).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Aller à la connexion' })).toBeInTheDocument()
  })

  it('says so when the link is missing', async () => {
    install()
    renderApp('/activate')
    expect(await screen.findByText(/invalide, déjà utilisé ou expiré/)).toBeInTheDocument()
  })
})
