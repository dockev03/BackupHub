import { QueryClient } from '@tanstack/react-query'
import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter, useLocation } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { AppProviders, AppRoutes } from '@/App'
import { defaultBrand } from '@/brand/defaultBrand'
import { clearAllDrafts } from '@/auth/useDraft'
import i18n from '@/i18n'
import { installFakeWebAuthn } from '@/test/fakeWebAuthn'

interface FakeServer {
  /** `none`, `password` (second factor pending: "session-2fa" cookie), `enrol` (password only) or `full`. */
  stage: 'none' | 'password' | 'enrol' | 'full'
  roles: string[]
  brand: Record<string, unknown>
  calls: { method: string; url: string; body: unknown }[]
  /** Status for the next call to a path (to simulate expiry or lockout). */
  failures: Map<string, number>
  twoFactorAccepts: string
  /** The account has a passkey usable here (10c-1). */
  passkey: boolean
}

function newServer(): FakeServer {
  return {
    stage: 'none',
    roles: ['Admin'],
    brand: { ...defaultBrand, version: 'v1' },
    calls: [],
    failures: new Map(),
    twoFactorAccepts: '123456',
    passkey: false,
  }
}

const respond = (body: unknown, status = 200) =>
  new Response(body === undefined ? null : JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })

function stub(server: FakeServer) {
  vi.stubGlobal(
    'fetch',
    vi.fn((url: string, init: RequestInit = {}) => {
      const method = init.method ?? 'GET'
      const body = typeof init.body === 'string' ? (JSON.parse(init.body) as unknown) : undefined
      server.calls.push({ method, url, body })
      const failure = server.failures.get(url)
      if (failure !== undefined) {
        server.failures.delete(url)
        return Promise.resolve(respond({ title: 'refused' }, failure))
      }
      switch (`${method} ${url}`) {
        case 'GET /api/v1/branding':
          return Promise.resolve(respond(server.brand))
        case 'GET /api/v1/auth/antiforgery':
          return Promise.resolve(respond(undefined, 204))
        case 'GET /api/v1/auth/me':
          return Promise.resolve(
            server.stage === 'enrol' || server.stage === 'full'
              ? respond({
                  id: 'u1',
                  userName: 'alice',
                  displayName: null,
                  roles: server.roles,
                  twoFactorEnabled: server.stage === 'full',
                  secondFactorVerified: server.stage === 'full',
                })
              : respond({ title: 'unauthorized' }, 401),
          )
        case 'POST /api/v1/auth/login': {
          const { password } = body as { password: string }
          if (password === 'enrol') {
            server.stage = 'enrol'
            return Promise.resolve(respond({ status: 'twoFactorEnrollmentRequired' }))
          }
          if (password !== 'secret') {
            return Promise.resolve(respond({ title: 'Invalid credentials.' }, 401))
          }
          server.stage = 'password'
          return Promise.resolve(respond({ status: 'twoFactorRequired', passkey: server.passkey }))
        }
        case 'POST /api/v1/auth/login/passkey/options':
          return Promise.resolve(
            server.stage === 'password'
              ? respond({
                  challenge: 'AQID',
                  rpId: 'localhost',
                  allowCredentials: [{ type: 'public-key', id: 'AQID' }],
                })
              : respond({ title: 'Sign in with your password first.' }, 401),
          )
        case 'POST /api/v1/auth/login/passkey':
          if (server.stage !== 'password') {
            return Promise.resolve(respond({ title: 'Invalid credentials.' }, 401))
          }
          server.stage = 'full'
          return Promise.resolve(respond({ status: 'signedIn' }))
        case 'POST /api/v1/auth/login/2fa':
        case 'POST /api/v1/auth/login/recovery': {
          const { code } = body as { code: string }
          if (server.stage !== 'password' || code !== server.twoFactorAccepts) {
            return Promise.resolve(respond({ title: 'Invalid credentials.' }, 401))
          }
          server.stage = 'full'
          return Promise.resolve(respond({ status: 'signedIn' }))
        }
        case 'POST /api/v1/auth/logout':
          server.stage = 'none'
          return Promise.resolve(respond(undefined, 204))
        case 'GET /api/v1/admin/branding':
          return Promise.resolve(
            respond({ brand: server.brand, sources: {}, overrides: {}, maxAssetBytes: 2048 }),
          )
        default:
          return Promise.resolve(respond({ title: 'not found' }, 404))
      }
    }),
  )
}

function Where() {
  const location = useLocation()
  return <div data-testid="where">{location.pathname + location.search}</div>
}

function renderAt(path: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <AppProviders client={client}>
      <MemoryRouter initialEntries={[path]}>
        <AppRoutes />
        <Where />
      </MemoryRouter>
    </AppProviders>,
  )
}

const where = () => screen.getByTestId('where').textContent

describe('routing and guard', () => {
  let server: FakeServer
  beforeEach(async () => {
    server = newServer()
    stub(server)
    await i18n.changeLanguage('fr')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    clearAllDrafts()
  })

  it.each([
    '/',
    '/agents',
    '/jobs',
    '/runs',
    '/destinations',
    '/audit',
    '/settings',
    '/admin/brand',
    '/unknown',
  ])('redirects %s to the sign-in page without a session', async (path) => {
    renderAt(path)
    await waitFor(() => {
      expect(where()).toContain('/login')
    })
    expect(screen.getByRole('heading', { name: 'Connexion' })).toBeInTheDocument()
  })

  it('remembers the page asked for', async () => {
    renderAt('/audit')
    await waitFor(() => {
      expect(where()).toBe('/login?returnTo=%2Faudit')
    })
  })

  it('sends a password-only session to enrolment, never to the application', async () => {
    server.stage = 'enrol'
    renderAt('/jobs')
    await waitFor(() => {
      expect(where()).toBe('/enroll')
    })
  })

  it('signs in with password then TOTP and lands on the dashboard', async () => {
    const user = userEvent.setup()
    renderAt('/login')
    await user.type(await screen.findByLabelText('Identifiant'), 'alice')
    await user.type(screen.getByLabelText('Mot de passe'), 'secret')
    await user.click(screen.getByRole('button', { name: 'Se connecter' }))

    await user.type(await screen.findByLabelText('Code à 6 chiffres'), '123456')
    await user.click(screen.getByRole('button', { name: 'Valider' }))

    expect(await screen.findByRole('heading', { name: 'Tableau de bord' })).toBeInTheDocument()
    expect(where()).toBe('/')
    // The server is the judge: the front only sent what was typed.
    expect(server.calls.find((c) => c.url === '/api/v1/auth/login/2fa')?.body).toEqual({ code: '123456' })
  })

  it('returns to the page asked for after sign-in', async () => {
    const user = userEvent.setup()
    renderAt('/audit')
    await user.type(await screen.findByLabelText('Identifiant'), 'alice')
    await user.type(screen.getByLabelText('Mot de passe'), 'secret')
    await user.click(screen.getByRole('button', { name: 'Se connecter' }))
    await user.type(await screen.findByLabelText('Code à 6 chiffres'), '123456')
    await user.click(screen.getByRole('button', { name: 'Valider' }))

    await waitFor(() => {
      expect(where()).toBe('/audit')
    })
  })

  it('ignores a returnTo that leaves the application', async () => {
    server.stage = 'password'
    const user = userEvent.setup()
    renderAt('/login/2fa?returnTo=https%3A%2F%2Fevil.example%2F')
    await user.type(await screen.findByLabelText('Code à 6 chiffres'), '123456')
    await user.click(screen.getByRole('button', { name: 'Valider' }))

    await waitFor(() => {
      expect(where()).toBe('/')
    })
  })

  it('shows a generic message for a wrong password and keeps the user on the page', async () => {
    const user = userEvent.setup()
    renderAt('/login')
    await user.type(await screen.findByLabelText('Identifiant'), 'alice')
    await user.type(screen.getByLabelText('Mot de passe'), 'wrong')
    await user.click(screen.getByRole('button', { name: 'Se connecter' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Identifiant ou mot de passe incorrect.')
    expect(where()).toBe('/login')
  })

  it.each([
    [423, 'Compte temporairement verrouillé'],
    [429, 'Trop de tentatives'],
    [500, 'Une erreur est survenue'],
  ])('translates a %i answer', async (status, text) => {
    server.failures.set('/api/v1/auth/login', status)
    const user = userEvent.setup()
    renderAt('/login')
    await user.type(await screen.findByLabelText('Identifiant'), 'alice')
    await user.type(screen.getByLabelText('Mot de passe'), 'secret')
    await user.click(screen.getByRole('button', { name: 'Se connecter' }))

    expect(await screen.findByRole('alert')).toHaveTextContent(text)
  })

  it('accepts a recovery code on its own screen', async () => {
    server.stage = 'password'
    server.twoFactorAccepts = 'AAAA-BBBB'
    const user = userEvent.setup()
    renderAt('/login/recovery')
    await user.type(await screen.findByLabelText('Code de récupération'), 'AAAA-BBBB')
    await user.click(screen.getByRole('button', { name: 'Valider' }))

    expect(await screen.findByRole('heading', { name: 'Tableau de bord' })).toBeInTheDocument()
    expect(server.calls.some((c) => c.url === '/api/v1/auth/login/recovery')).toBe(true)
  })

  it('signs in with a passkey in place of the TOTP code when the account has one', async () => {
    server.passkey = true
    const webAuthn = installFakeWebAuthn()
    try {
      const user = userEvent.setup()
      renderAt('/login')
      await user.type(await screen.findByLabelText('Identifiant'), 'alice')
      await user.type(screen.getByLabelText('Mot de passe'), 'secret')
      await user.click(screen.getByRole('button', { name: 'Se connecter' }))
      await user.click(await screen.findByRole('button', { name: 'Utiliser une passkey' }))

      expect(await screen.findByRole('heading', { name: 'Tableau de bord' })).toBeInTheDocument()
      expect(webAuthn.get).toHaveBeenCalledOnce()
      const answer = server.calls.find((c) => c.url === '/api/v1/auth/login/passkey')?.body as {
        credential: { id: string; response: { signature: string } }
      }
      expect(answer.credential.id).toBe('AQID')
      expect(answer.credential.response.signature).toBe('CAk')
    } finally {
      webAuthn.restore()
    }
  })

  it('offers no passkey when the account has none', async () => {
    const webAuthn = installFakeWebAuthn()
    try {
      const user = userEvent.setup()
      renderAt('/login')
      await user.type(await screen.findByLabelText('Identifiant'), 'alice')
      await user.type(screen.getByLabelText('Mot de passe'), 'secret')
      await user.click(screen.getByRole('button', { name: 'Se connecter' }))

      expect(await screen.findByLabelText('Code à 6 chiffres')).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: 'Utiliser une passkey' })).not.toBeInTheDocument()
    } finally {
      webAuthn.restore()
    }
  })

  it('says so when the passkey dialog is cancelled, and keeps the TOTP field', async () => {
    server.passkey = true
    const webAuthn = installFakeWebAuthn()
    webAuthn.get.mockRejectedValueOnce(new DOMException('cancelled', 'NotAllowedError'))
    try {
      const user = userEvent.setup()
      renderAt('/login')
      await user.type(await screen.findByLabelText('Identifiant'), 'alice')
      await user.type(screen.getByLabelText('Mot de passe'), 'secret')
      await user.click(screen.getByRole('button', { name: 'Se connecter' }))
      await user.click(await screen.findByRole('button', { name: 'Utiliser une passkey' }))

      expect(await screen.findByRole('alert')).toHaveTextContent('Opération annulée')
      expect(where()).toBe('/login/2fa')
      expect(server.calls.some((c) => c.url === '/api/v1/auth/login/passkey')).toBe(false)
    } finally {
      webAuthn.restore()
    }
  })

  it('reports a wrong code without leaving the screen', async () => {
    server.stage = 'password'
    const user = userEvent.setup()
    renderAt('/login/2fa')
    await user.type(await screen.findByLabelText('Code à 6 chiffres'), '000000')
    await user.click(screen.getByRole('button', { name: 'Valider' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Code incorrect')
    expect(where()).toBe('/login/2fa')
  })

  it('moves between the TOTP and recovery screens and back to the password', async () => {
    const user = userEvent.setup()
    renderAt('/login/2fa')
    await user.click(await screen.findByRole('link', { name: 'Utiliser un code de récupération' }))
    expect(where()).toBe('/login/recovery')
    await user.click(screen.getByRole('link', { name: 'Revenir à la connexion' }))
    expect(where()).toBe('/login')
  })

  it('sends a signed-in person away from the sign-in screens', async () => {
    server.stage = 'full'
    renderAt('/login')
    await waitFor(() => {
      expect(where()).toBe('/')
    })
  })

  it('signs out and goes back to the sign-in page', async () => {
    server.stage = 'full'
    const user = userEvent.setup()
    renderAt('/')
    await user.click(await screen.findByRole('button', { name: 'Se déconnecter' }))
    await waitFor(() => {
      expect(where()).toBe('/login')
    })
    expect(server.calls.some((c) => c.method === 'POST' && c.url === '/api/v1/auth/logout')).toBe(true)
  })

  it('navigates with the pill navigation inside the shell', async () => {
    server.stage = 'full'
    const user = userEvent.setup()
    renderAt('/')
    const nav = await screen.findByRole('navigation', { name: 'Navigation principale' })
    await user.click(screen.getByRole('link', { name: 'Agents' }))
    expect(where()).toBe('/agents')
    expect(screen.getByRole('heading', { name: 'Agents' })).toBeInTheDocument()
    expect(nav.querySelector('[aria-current="page"]')).toHaveTextContent('Agents')
  })

  it('offers the brand screen under Settings, attached to the layout', async () => {
    server.stage = 'full'
    const user = userEvent.setup()
    renderAt('/settings')
    await user.click(await screen.findByRole('link', { name: 'Marque' }))
    expect(where()).toBe('/admin/brand')
    expect(await screen.findByRole('navigation', { name: 'Navigation principale' })).toBeInTheDocument()
    expect(await screen.findByRole('heading', { name: 'Marque' })).toBeInTheDocument()
  })

  it('does not offer administration to a viewer', async () => {
    server.stage = 'full'
    server.roles = ['Viewer']
    renderAt('/settings')
    await screen.findByRole('heading', { name: 'Paramètres' })
    expect(screen.queryByRole('link', { name: 'Marque' })).not.toBeInTheDocument()
  })
})

describe('session expiry', () => {
  let server: FakeServer
  beforeEach(async () => {
    server = newServer()
    server.stage = 'full'
    stub(server)
    await i18n.changeLanguage('fr')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    clearAllDrafts()
  })

  it('redirects to sign-in with the page to come back to, and says why', async () => {
    server.failures.set('/api/v1/admin/branding', 401)
    renderAt('/admin/brand')

    await waitFor(() => {
      expect(where()).toBe('/login?expired=1&returnTo=%2Fadmin%2Fbrand')
    })
    expect(screen.getByRole('status')).toHaveTextContent('Votre session a expiré')
  })

  it('keeps the draft of a form across the expiry, restored after signing in again', async () => {
    const user = userEvent.setup()
    renderAt('/admin/brand')
    const name = await screen.findByLabelText('Nom du produit')
    await user.clear(name)
    await user.type(name, 'Nom en cours')

    // The session died meanwhile: saving is answered with 401.
    server.failures.set('/api/v1/admin/branding', 401)
    await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
    await waitFor(() => {
      expect(where()).toBe('/login?expired=1&returnTo=%2Fadmin%2Fbrand')
    })

    server.stage = 'none'
    await user.type(await screen.findByLabelText('Identifiant'), 'alice')
    await user.type(screen.getByLabelText('Mot de passe'), 'secret')
    await user.click(screen.getByRole('button', { name: 'Se connecter' }))
    await user.type(await screen.findByLabelText('Code à 6 chiffres'), '123456')
    await user.click(screen.getByRole('button', { name: 'Valider' }))

    await waitFor(() => {
      expect(where()).toBe('/admin/brand')
    })
    expect(await screen.findByLabelText('Nom du produit')).toHaveValue('Nom en cours')
  })
})

describe('brand on the sign-in page', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('applies the custom name, logo and accent served by the API', async () => {
    const server = newServer()
    server.brand = {
      ...defaultBrand,
      productName: 'Acme Safe',
      tagline: 'Sauvegardes Acme',
      logos: { ...defaultBrand.logos, light: 'acme-light.svg', dark: 'acme-dark.svg' },
      theme: { ...defaultBrand.theme, accent: '#123456' },
      version: 'v9',
    }
    stub(server)
    renderAt('/login')

    const logo = await screen.findByTestId('brand-logo')
    await waitFor(() => {
      expect(logo).toHaveAttribute('alt', 'Acme Safe')
    })
    expect(logo.getAttribute('src')).toContain('acme-light.svg')
    expect(screen.getByText('Sauvegardes Acme')).toBeInTheDocument()
    expect(document.documentElement.style.getPropertyValue('--brand-accent')).toBe('#123456')
    expect(document.title).toContain('Acme Safe')
  })
})
