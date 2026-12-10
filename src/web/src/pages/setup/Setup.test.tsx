import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defaultBrand } from '@/brand/defaultBrand'
import { clearPendingRecoveryCodes } from '@/auth/recoveryCodes'
import i18n from '@/i18n'
import { renderApp, respond, stubApi, type RecordedCall } from '@/test/renderApp'
import { setupProgress } from './setupStep'

const codes = ['AAAAA-11111', 'BBBBB-22222']

interface Fake {
  /** Setup open: no account yet. */
  open: boolean
  session: 'none' | 'enrol' | 'full'
  adminResponse: { status: number; body: unknown } | null
  publicUrl: string | null
  brand: typeof defaultBrand & { version: string }
}

function install(fake: Fake): RecordedCall[] {
  return stubApi(({ method, url, body }) => {
    switch (`${method} ${url}`) {
      case 'GET /api/v1/branding':
        return respond(fake.brand)
      case 'GET /api/v1/auth/antiforgery':
        return respond(undefined, 204)
      case 'GET /api/v1/setup/status':
        return fake.open ? respond({ setupRequired: true }) : respond({ title: 'not found' }, 404)
      case 'GET /api/v1/auth/me':
        return fake.session === 'none'
          ? respond({ title: 'unauthorized' }, 401)
          : respond({
              id: 'u1',
              userName: 'admin',
              displayName: null,
              roles: ['Admin'],
              twoFactorEnabled: fake.session === 'full',
              secondFactorVerified: fake.session === 'full',
              insecureHttp: false,
            })
      case 'POST /api/v1/setup/admin':
        if (fake.adminResponse !== null) {
          return respond(fake.adminResponse.body, fake.adminResponse.status)
        }
        fake.open = false
        fake.session = 'enrol'
        return respond({ status: 'twoFactorEnrollmentRequired' })
      case 'POST /api/v1/auth/2fa/setup':
        return respond({
          sharedKey: 'ABCDEFGHIJKLMNOP',
          authenticatorUri: 'otpauth://totp/Acme:admin?secret=ABCDEFGHIJKLMNOP',
        })
      case 'POST /api/v1/auth/2fa/verify':
        fake.session = 'full'
        return respond({ recoveryCodes: codes })
      case 'GET /api/v1/admin/server':
        return respond({ publicUrl: fake.publicUrl })
      case 'GET /api/v1/admin/branding':
        return respond({ brand: fake.brand, sources: {}, overrides: {}, maxAssetBytes: 2048 })
      case 'PUT /api/v1/admin/branding': {
        const values = body as Record<string, string>
        fake.brand = {
          ...fake.brand,
          productName: values['productName'] ?? fake.brand.productName,
          version: 'v2',
        }
        return respond({ brand: fake.brand, sources: {}, overrides: {}, maxAssetBytes: 2048 })
      }
      default:
        return undefined
    }
  })
}

const where = () => screen.getByTestId('where').textContent

function newFake(overrides: Partial<Fake> = {}): Fake {
  return {
    open: true,
    session: 'none',
    adminResponse: null,
    publicUrl: null,
    brand: { ...defaultBrand, version: 'v1' },
    ...overrides,
  }
}

async function fillAdmin(user: ReturnType<typeof userEvent.setup>, password = 'Str0ng!Passw0rd') {
  await user.type(await screen.findByLabelText('Jeton de démarrage'), 'the-token')
  await user.type(screen.getByLabelText('Identifiant'), 'admin')
  await user.type(screen.getByLabelText('Mot de passe'), password)
  await user.type(screen.getByLabelText('Confirmer le mot de passe'), password)
}

describe('first-run wizard', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    clearPendingRecoveryCodes()
    setupProgress.clear()
  })

  it('sends the sign-in page to the wizard while the server has no account', async () => {
    install(newFake())
    renderApp('/login')
    await waitFor(() => {
      expect(where()).toBe('/setup')
    })
  })

  it('answers with the sign-in page once setup is over and nobody is signed in', async () => {
    install(newFake({ open: false }))
    renderApp('/setup')
    await waitFor(() => {
      expect(where()).toBe('/login')
    })
  })

  it('starts with the language, which switches the interface', async () => {
    install(newFake())
    const user = userEvent.setup()
    renderApp('/setup')
    await user.click(await screen.findByRole('button', { name: 'Anglais' }))
    expect(await screen.findByRole('button', { name: 'Next' })).toBeInTheDocument()
    expect(i18n.language).toBe('en')
  })

  it('refuses a wrong setup token with a clear message', async () => {
    install(newFake({ adminResponse: { status: 401, body: { title: 'Invalid setup token.' } } }))
    const user = userEvent.setup()
    renderApp('/setup')
    await user.click(await screen.findByRole('button', { name: 'Suivant' }))
    await fillAdmin(user)
    await user.click(screen.getByRole('button', { name: 'Créer le compte' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Jeton de démarrage invalide.')
  })

  it('translates the password errors of the server, never judging the password itself', async () => {
    install(
      newFake({
        adminResponse: {
          status: 400,
          body: { title: 'x', errors: { PasswordTooShort: ['too short'], PasswordRequiresDigit: ['digit'] } },
        },
      }),
    )
    const user = userEvent.setup()
    renderApp('/setup')
    await user.click(await screen.findByRole('button', { name: 'Suivant' }))
    // A weak password is sent as is: only the server decides.
    await fillAdmin(user, 'abc')
    await user.click(screen.getByRole('button', { name: 'Créer le compte' }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Mot de passe trop court.')
    expect(alert).toHaveTextContent('doit contenir un chiffre')
  })

  it('does not submit when the confirmation differs', async () => {
    const calls = install(newFake())
    const user = userEvent.setup()
    renderApp('/setup')
    await user.click(await screen.findByRole('button', { name: 'Suivant' }))
    await user.type(await screen.findByLabelText('Jeton de démarrage'), 't')
    await user.type(screen.getByLabelText('Identifiant'), 'admin')
    await user.type(screen.getByLabelText('Mot de passe'), 'one')
    await user.type(screen.getByLabelText('Confirmer le mot de passe'), 'two')

    expect(screen.getByText('Les mots de passe ne correspondent pas.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Créer le compte' })).toBeDisabled()
    expect(calls.some((c) => c.url === '/api/v1/setup/admin')).toBe(false)
  })

  it('runs every step once: admin, second factor, codes, public URL, brand through the admin API, then the optional destination', async () => {
    const fake = newFake({ publicUrl: 'https://backup.example.test/' })
    const calls = install(fake)
    const user = userEvent.setup()
    renderApp('/setup')

    await user.click(await screen.findByRole('button', { name: 'Suivant' }))
    await fillAdmin(user)
    await user.click(screen.getByRole('button', { name: 'Créer le compte' }))
    expect(calls.find((c) => c.url === '/api/v1/setup/admin')?.body).toMatchObject({
      token: 'the-token',
      userName: 'admin',
      password: 'Str0ng!Passw0rd',
    })

    await user.type(await screen.findByLabelText('Code à 6 chiffres'), '123456')
    await user.click(screen.getByRole('button', { name: 'Activer' }))

    await screen.findByRole('list', { name: 'Codes de récupération' })
    await user.click(screen.getByRole('checkbox'))
    await user.click(screen.getByRole('button', { name: 'Continuer' }))

    // Public URL: read only, compared with the address of this browser.
    expect(await screen.findByTestId('configured-url')).toHaveTextContent('https://backup.example.test/')
    expect(screen.getByRole('alert')).toHaveTextContent('diffère')
    await user.click(screen.getByRole('button', { name: 'Suivant' }))

    const name = await screen.findByLabelText('Nom du produit')
    await user.clear(name)
    await user.type(name, 'Acme Safe')
    await user.click(screen.getByRole('button', { name: 'Enregistrer et continuer' }))

    // Step 6 (optional): the first destination. Skipping ends the wizard.
    expect(await screen.findByLabelText('Nom')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Passer cette étape' }))

    await waitFor(() => {
      expect(where()).toBe('/')
    })
    const put = calls.find((c) => c.method === 'PUT' && c.url === '/api/v1/admin/branding')
    expect(put?.body).toMatchObject({ productName: 'Acme Safe' })
    // The brand goes through the authenticated administration API, never a setup-specific endpoint.
    expect(
      calls.some(
        (c) =>
          c.url.startsWith('/api/v1/setup/') &&
          c.url !== '/api/v1/setup/admin' &&
          c.url !== '/api/v1/setup/status',
      ),
    ).toBe(false)
    expect(setupProgress.read()).toBeUndefined()
  })

  it('resumes at the step reached after a reload', async () => {
    install(newFake({ open: false, session: 'full', publicUrl: null }))
    setupProgress.write('url')
    renderApp('/setup')

    expect(await screen.findByTestId('configured-url')).toHaveTextContent('Aucune')
    expect(screen.getByRole('alert')).toHaveTextContent('Aucune adresse publique')
  })

  it('goes back to enrolment when a reload happens before the second factor', async () => {
    install(newFake({ open: false, session: 'enrol' }))
    renderApp('/setup')
    expect(await screen.findByRole('img', { name: /QR code/ })).toBeInTheDocument()
  })
})
