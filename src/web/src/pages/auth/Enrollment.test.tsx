import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { QrCode } from '@/components/QrCode'
import { clearPendingRecoveryCodes } from '@/auth/recoveryCodes'
import i18n from '@/i18n'
import { render } from '@testing-library/react'
import { renderApp, respond, stubApi, type RecordedCall } from '@/test/renderApp'
import { defaultBrand } from '@/brand/defaultBrand'

const otpauth = 'otpauth://totp/Acme:alice?secret=ABCDEFGHIJKLMNOP&issuer=Acme&digits=6&period=30'
const codes = ['AAAAA-11111', 'BBBBB-22222', 'CCCCC-33333', 'DDDDD-44444', 'EEEEE-55555']

interface Fake {
  verified: boolean
  insecure: boolean
  setupCalls: number
  acceptedCode: string
}

function install(fake: Fake): RecordedCall[] {
  return stubApi(({ method, url, body }) => {
    switch (`${method} ${url}`) {
      case 'GET /api/v1/branding':
        return respond(defaultBrand)
      case 'GET /api/v1/auth/antiforgery':
        return respond(undefined, 204)
      case 'GET /api/v1/auth/me':
        return respond({
          id: 'u1',
          userName: 'alice',
          displayName: null,
          roles: ['Admin'],
          twoFactorEnabled: fake.verified,
          secondFactorVerified: fake.verified,
          insecureHttp: fake.insecure,
        })
      case 'POST /api/v1/auth/2fa/setup':
        fake.setupCalls++
        return respond({ sharedKey: 'ABCDEFGHIJKLMNOP', authenticatorUri: otpauth })
      case 'POST /api/v1/auth/2fa/verify':
        if ((body as { code: string }).code !== fake.acceptedCode) {
          return respond({ title: 'Invalid code.' }, 400)
        }
        fake.verified = true
        return respond({ recoveryCodes: codes })
      default:
        return undefined
    }
  })
}

/** Everything held in localStorage and sessionStorage, as one string. */
function storedText(): string {
  return [window.localStorage, window.sessionStorage]
    .flatMap((storage) => Object.keys(storage).map((key) => storage.getItem(key) ?? ''))
    .join('\n')
}

const where = () => screen.getByTestId('where').textContent

describe('mandatory second-factor enrolment', () => {
  let fake: Fake
  beforeEach(async () => {
    fake = { verified: false, insecure: false, setupCalls: 0, acceptedCode: '123456' }
    await i18n.changeLanguage('fr')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    clearPendingRecoveryCodes()
  })

  it('shows the QR code and the key, asking the server for one key only', async () => {
    install(fake)
    renderApp('/enroll')

    const qr = await screen.findByRole('img', { name: /QR code/ })
    expect(qr.querySelector('path')?.getAttribute('d')).toBeTruthy()
    expect(screen.getByTestId('shared-key')).toHaveTextContent('ABCD EFGH IJKL MNOP')
    expect(fake.setupCalls).toBe(1)
  })

  it('refuses a wrong code and stays on the screen', async () => {
    install(fake)
    const user = userEvent.setup()
    renderApp('/enroll')
    await user.type(await screen.findByLabelText('Code à 6 chiffres'), '000000')
    await user.click(screen.getByRole('button', { name: 'Activer' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Code incorrect')
    expect(where()).toBe('/enroll')
  })

  it('shows the recovery codes once, then lets the person in', async () => {
    const calls = install(fake)
    const user = userEvent.setup()
    renderApp('/enroll')
    await user.type(await screen.findByLabelText('Code à 6 chiffres'), '123456')
    await user.click(screen.getByRole('button', { name: 'Activer' }))

    const list = await screen.findByRole('list', { name: 'Codes de récupération' })
    expect(
      within(list)
        .getAllByRole('listitem')
        .map((item) => item.textContent),
    ).toEqual(codes)
    expect(screen.getByRole('alert')).toHaveTextContent('ne seront plus jamais affichés')
    // The session is complete, yet the guard keeps the codes on screen.
    expect(where()).toBe('/enroll')
    // Nothing is persisted: neither storage holds a code.
    for (const code of codes) {
      expect(storedText()).not.toContain(code)
    }
    expect(calls.filter((c) => c.url === '/api/v1/auth/2fa/verify')).toHaveLength(1)

    const next = screen.getByRole('button', { name: 'Continuer' })
    expect(next).toBeDisabled()
    await user.click(screen.getByRole('checkbox'))
    await user.click(next)

    await waitFor(() => {
      expect(where()).toBe('/')
    })
    expect(await screen.findByRole('heading', { name: 'Tableau de bord' })).toBeInTheDocument()
    // The codes are gone for good.
    for (const code of codes) {
      expect(screen.queryByText(code)).not.toBeInTheDocument()
    }
  })

  it('sends a fully signed-in person away from the enrolment screen', async () => {
    fake.verified = true
    install(fake)
    renderApp('/enroll')
    await waitFor(() => {
      expect(where()).toBe('/')
    })
    expect(fake.setupCalls).toBe(0)
  })
})

describe('QrCode', () => {
  it('draws the same pattern for the same text and another for a different one', () => {
    const a = render(<QrCode value="otpauth://totp/a" label="a" />)
    const first = a.container.querySelector('path')?.getAttribute('d')
    a.unmount()
    const b = render(<QrCode value="otpauth://totp/a" label="a" />)
    const second = b.container.querySelector('path')?.getAttribute('d')
    b.unmount()
    const c = render(<QrCode value="otpauth://totp/b-longer-value" label="c" />)
    const third = c.container.querySelector('path')?.getAttribute('d')

    expect(first).toBe(second)
    expect(first).not.toBe(third)
  })
})

describe('plain HTTP banner', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    clearPendingRecoveryCodes()
  })

  it.each([
    ['/enroll', false],
    ['/', true],
  ])('is shown on %s when the server runs without HTTPS', async (path, enrolling) => {
    const fake = { verified: !enrolling, insecure: true, setupCalls: 0, acceptedCode: '1' }
    install(fake)
    renderApp(path)
    const banner = await screen.findByText('Connexion non chiffrée (HTTP).')
    expect(banner.closest('[role="alert"]')).toBeInTheDocument()
  })

  it('is absent when the server runs in HTTPS', async () => {
    install({ verified: true, insecure: false, setupCalls: 0, acceptedCode: '1' })
    renderApp('/')
    await screen.findByRole('heading', { name: 'Tableau de bord' })
    expect(screen.queryByText('Connexion non chiffrée (HTTP).')).not.toBeInTheDocument()
  })
})
