import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defaultBrand } from '@/brand/defaultBrand'
import i18n from '@/i18n'
import { renderApp, respond, stubApi, type RecordedCall } from '@/test/renderApp'
import type { User } from './usersApi'

const validCode = '123456'

function account(id: string, userName: string, overrides: Partial<User> = {}): User {
  return {
    id,
    userName,
    displayName: null,
    role: 'Viewer',
    status: 'active',
    twoFactorEnabled: true,
    createdAt: '2026-12-01T08:00:00Z',
    lastLoginAt: '2026-12-15T08:00:00Z',
    disabledAt: null,
    activationExpiresAt: null,
    isSelf: false,
    ...overrides,
  }
}

function install(users: User[]): RecordedCall[] {
  const link = (user: User) => ({ user, token: 'tok-en_123', expiresAt: '2026-12-18T08:00:00Z' })
  return stubApi(({ method, url, body }) => {
    if (method === 'GET' && url === '/api/v1/branding') return respond(defaultBrand)
    if (method === 'GET' && url === '/api/v1/auth/antiforgery') return respond(undefined, 204)
    if (method === 'GET' && url === '/api/v1/auth/me') {
      return respond({
        id: 'me',
        userName: 'admin',
        displayName: 'Admin',
        roles: ['Admin'],
        twoFactorEnabled: true,
        secondFactorVerified: true,
        insecureHttp: false,
      })
    }
    if (method === 'GET' && url === '/api/v1/users') return respond(users)
    const request = body as {
      code?: string
      role?: 'Admin' | 'Viewer'
      userName?: string
      displayName?: string
    }
    if (request.code !== undefined && request.code !== validCode) {
      return respond({ title: 'Invalid code.', code: 'invalid_code' }, 400)
    }
    if (method === 'POST' && url === '/api/v1/users') {
      if (users.some((u) => u.userName === request.userName)) {
        return respond({ title: 'x', errors: { DuplicateUserName: ['taken'] } }, 400)
      }
      const created = account(`u${String(users.length + 1)}`, request.userName ?? '', {
        role: request.role ?? 'Viewer',
        status: 'pending',
        twoFactorEnabled: false,
        lastLoginAt: null,
        activationExpiresAt: '2026-12-18T08:00:00Z',
      })
      users.push(created)
      return respond(link(created), 201)
    }
    const match = /^\/api\/v1\/users\/([^/]+)\/(role|disable|enable|reset-2fa|activation)$/.exec(url)
    const target = users.find((u) => u.id === match?.[1])
    if (match === null || target === undefined) return undefined
    switch (match[2]) {
      case 'role':
        target.role = request.role ?? target.role
        return respond(target)
      case 'disable':
        target.status = 'disabled'
        return respond(target)
      case 'enable':
        target.status = 'active'
        return respond(target)
      default:
        target.status = 'pending'
        target.twoFactorEnabled = false
        return respond(link(target))
    }
  })
}

const callsTo = (calls: RecordedCall[], method: string, url: string) =>
  calls.filter((c) => c.method === method && c.url === url)

describe('Administration > Users', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('lists the accounts with role and state; the own account has no action', async () => {
    install([
      account('me', 'admin', { role: 'Admin', isSelf: true, displayName: 'Admin' }),
      account('u2', 'camille', {
        status: 'pending',
        activationExpiresAt: '2026-12-18T08:00:00Z',
        lastLoginAt: null,
      }),
      account('u3', 'dominique', { status: 'disabled' }),
    ])
    renderApp('/admin/users')
    const list = await screen.findByRole('list', { name: 'Comptes' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(3)
    const row = (index: number) => within(within(list).getAllByRole('listitem')[index] ?? list)
    expect(row(0).getByText('(vous)')).toBeInTheDocument()
    expect(row(0).queryByRole('button')).not.toBeInTheDocument()
    expect(row(1).getByText('En attente d’activation')).toBeInTheDocument()
    expect(row(1).getByRole('button', { name: /Nouveau lien/ })).toBeInTheDocument()
    expect(row(2).getByText('Désactivé')).toBeInTheDocument()
    expect(row(2).getByRole('button', { name: 'Réactiver' })).toBeInTheDocument()
  })

  it('invites an account with the current code and shows the activation link once', async () => {
    const calls = install([account('me', 'admin', { role: 'Admin', isSelf: true })])
    const user = userEvent.setup()
    renderApp('/admin/users')
    await user.click(await screen.findByRole('button', { name: 'Inviter un utilisateur' }))
    const dialog = within(await screen.findByRole('dialog', { name: 'Inviter un utilisateur' }))

    // Nothing is sent without the sign-in name and the code.
    await user.click(dialog.getByRole('button', { name: 'Créer le lien d’activation' }))
    expect(dialog.getByText('Saisissez un identifiant.')).toBeInTheDocument()
    expect(callsTo(calls, 'POST', '/api/v1/users')).toHaveLength(0)

    await user.type(dialog.getByLabelText('Identifiant de connexion'), 'camille')
    await user.type(dialog.getByLabelText('Nom affiché (facultatif)'), 'Camille')
    await user.selectOptions(dialog.getByLabelText('Rôle'), 'Admin')
    await user.type(dialog.getByLabelText('Code de l’application d’authentification'), '000000')
    await user.click(dialog.getByRole('button', { name: 'Créer le lien d’activation' }))
    expect(await dialog.findByText(/Code incorrect/)).toBeInTheDocument()

    await user.type(dialog.getByLabelText('Code de l’application d’authentification'), '123 456')
    await user.click(dialog.getByRole('button', { name: 'Créer le lien d’activation' }))

    const linkDialog = within(await screen.findByRole('dialog', { name: /Lien d’activation de camille/ }))
    expect(linkDialog.getByTestId('activation-link')).toHaveTextContent(
      `${window.location.origin}/activate#tok-en_123`,
    )
    expect(callsTo(calls, 'POST', '/api/v1/users').at(-1)?.body).toEqual({
      userName: 'camille',
      displayName: 'Camille',
      role: 'Admin',
      code: validCode,
    })
    await user.click(linkDialog.getByRole('button', { name: 'Terminé' }))
    expect(screen.queryByTestId('activation-link')).not.toBeInTheDocument()
    expect(await screen.findByText('En attente d’activation')).toBeInTheDocument()
  })

  it('shows the server wording of a refused sign-in name', async () => {
    install([account('me', 'admin', { role: 'Admin', isSelf: true })])
    const user = userEvent.setup()
    renderApp('/admin/users')
    await user.click(await screen.findByRole('button', { name: 'Inviter un utilisateur' }))
    const dialog = within(await screen.findByRole('dialog'))
    await user.type(dialog.getByLabelText('Identifiant de connexion'), 'admin')
    await user.type(dialog.getByLabelText('Code de l’application d’authentification'), validCode)
    await user.click(dialog.getByRole('button', { name: 'Créer le lien d’activation' }))
    expect(await dialog.findByText('Cet identifiant existe déjà.')).toBeInTheDocument()
  })

  it('changes a role, disables and resets the second factor, each with the code', async () => {
    const calls = install([account('me', 'admin', { role: 'Admin', isSelf: true }), account('u2', 'camille')])
    const user = userEvent.setup()
    renderApp('/admin/users')
    const actions = within(await screen.findByRole('group', { name: 'Actions sur camille' }))

    await user.click(actions.getByRole('button', { name: 'Changer le rôle' }))
    let dialog = within(await screen.findByRole('dialog', { name: 'Rôle de camille' }))
    expect(dialog.getByRole('button', { name: 'Changer le rôle' })).toBeDisabled()
    await user.selectOptions(dialog.getByLabelText('Rôle'), 'Admin')
    await user.type(dialog.getByLabelText('Code de l’application d’authentification'), validCode)
    await user.click(dialog.getByRole('button', { name: 'Changer le rôle' }))
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(callsTo(calls, 'PUT', '/api/v1/users/u2/role')[0]?.body).toEqual({
      role: 'Admin',
      code: validCode,
    })

    await user.click(actions.getByRole('button', { name: 'Désactiver' }))
    dialog = within(await screen.findByRole('dialog', { name: 'Désactiver camille' }))
    await user.type(dialog.getByLabelText('Code de l’application d’authentification'), validCode)
    await user.click(dialog.getByRole('button', { name: 'Désactiver le compte' }))
    expect(await screen.findByText('Désactivé')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /Réinitialiser la 2FA/ }))
    dialog = within(await screen.findByRole('dialog', { name: /Réinitialiser la double authentification/ }))
    await user.type(dialog.getByLabelText('Code de l’application d’authentification'), validCode)
    await user.click(dialog.getByRole('button', { name: 'Réinitialiser' }))
    expect(await screen.findByTestId('activation-link')).toHaveTextContent('/activate#tok-en_123')
    expect(callsTo(calls, 'POST', '/api/v1/users/u2/reset-2fa')[0]?.body).toEqual({ code: validCode })
  })
})
