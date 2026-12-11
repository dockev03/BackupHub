import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { EmailSettings, MailMessage } from '@/alerts/alertsApi'
import { defaultBrand } from '@/brand/defaultBrand'
import i18n from '@/i18n'
import { renderApp, respond, stubApi, type RecordedCall } from '@/test/renderApp'

const settings: EmailSettings = {
  configured: true,
  host: 'smtp.example.test',
  port: 587,
  security: 'startTls',
  username: 'mailer',
  hasPassword: true,
  fromAddress: 'backup@example.test',
  fromName: null,
}

const outbox: MailMessage[] = [
  {
    id: 'm1',
    kind: 'runFailed',
    status: 'failed',
    recipients: ['ops@example.test'],
    jobName: 'Documents',
    attempts: 5,
    lastError: 'Authentication refused',
    createdAt: '2026-12-11T08:00:00Z',
    sentAt: null,
    nextAttemptAt: '2026-12-11T08:00:00Z',
  },
]

function install(testStatus = 200): RecordedCall[] {
  return stubApi(({ method, url }) => {
    if (method === 'GET' && url === '/api/v1/branding') return respond(defaultBrand)
    if (method === 'GET' && url === '/api/v1/auth/me') {
      return respond({
        id: 'u',
        userName: 'alice',
        displayName: null,
        roles: ['Admin'],
        twoFactorEnabled: true,
        secondFactorVerified: true,
        insecureHttp: false,
      })
    }
    if (method === 'GET' && url === '/api/v1/admin/email') return respond(settings)
    if (method === 'GET' && url.startsWith('/api/v1/admin/email/outbox')) return respond(outbox)
    if (method === 'PUT' && url === '/api/v1/admin/email') return respond(settings)
    if (method === 'POST' && url === '/api/v1/admin/email/test') {
      return testStatus === 200
        ? respond({ sent: true })
        : respond({ title: 'x', code: 'smtp_error', message: 'Connection refused' }, testStatus)
    }
    return undefined
  })
}

describe('administration > e-mail', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('shows the server and the queue, without ever showing the password', async () => {
    install()
    renderApp('/admin/email')
    expect(await screen.findByLabelText('Serveur')).toHaveValue('smtp.example.test')
    expect(screen.getByLabelText('Mot de passe')).toHaveValue('')
    expect(screen.getByLabelText('Mot de passe')).toHaveAttribute(
      'placeholder',
      expect.stringContaining('enregistré'),
    )
    expect(await screen.findByText('Authentication refused')).toBeInTheDocument()
    expect(screen.getByText('Abandonné')).toBeInTheDocument()
  })

  it('saves without a password when none is typed, and sends one when it is', async () => {
    const calls = install()
    const user = userEvent.setup()
    renderApp('/admin/email')
    await screen.findByLabelText('Serveur')
    await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
    await screen.findByText('Réglages enregistrés.')
    const first = calls.find((c) => c.method === 'PUT')?.body as Record<string, unknown>
    expect(first['password']).toBeUndefined()
    expect(first['host']).toBe('smtp.example.test')

    await user.type(screen.getByLabelText('Mot de passe'), 'new-secret')
    await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
    await waitFor(() => {
      expect(calls.filter((c) => c.method === 'PUT')).toHaveLength(2)
    })
    const second = calls.filter((c) => c.method === 'PUT')[1]?.body as Record<string, unknown>
    expect(second['password']).toBe('new-secret')
  })

  it('sends a test message and reports the answer of the server', async () => {
    const calls = install(502)
    const user = userEvent.setup()
    renderApp('/admin/email')
    await user.type(await screen.findByLabelText('Destinataire'), 'me@example.test')
    await user.click(screen.getByRole('button', { name: 'Envoyer un test' }))
    expect(await screen.findByText(/Le message n’a pas pu être envoyé\./)).toBeInTheDocument()
    expect(screen.getByText(/Connection refused/)).toBeInTheDocument()
    expect(calls.find((c) => c.method === 'POST')?.body).toEqual({ recipient: 'me@example.test' })
  })
})
