import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defaultBrand } from '@/brand/defaultBrand'
import i18n from '@/i18n'
import { summary } from '@/test/agentsServer'
import { at } from '@/test/at'
import { renderApp, respond, stubApi, type RecordedCall } from '@/test/renderApp'
import {
  signatureHeader,
  type AgentUpdate,
  type Rollout,
  type RolloutTarget,
  type UpdatePackage,
} from './updatesApi'

const pkg: UpdatePackage = {
  id: 'p1',
  product: 'backuphub-agent',
  version: '0.10.0',
  rid: 'linux-x64',
  sizeBytes: 52_428_800,
  sha256: 'a'.repeat(64),
  uploadedBy: 'u',
  uploadedAt: '2026-12-15T08:00:00Z',
}

function target(name: string, wave: number, overrides: Partial<RolloutTarget> = {}): RolloutTarget {
  return {
    agentId: `a-${name}`,
    agentName: name,
    wave,
    state: 'waiting',
    skipReason: null,
    updateId: null,
    updateStatus: null,
    updateReason: null,
    ...overrides,
  }
}

const halted: Rollout = {
  id: 'r1',
  packageId: 'p1',
  version: '0.10.0',
  groupId: null,
  waveSize: 2,
  pilotFirst: true,
  haltOnFailure: true,
  status: 'halted',
  reason: 'update_failed',
  requestedBy: 'u',
  requestedAt: '2026-12-15T09:00:00Z',
  finishedAt: '2026-12-15T09:03:00Z',
  waveCount: 2,
  counters: { total: 4, waiting: 0, inProgress: 0, succeeded: 0, failed: 1, skipped: 3 },
  targets: [
    target('agent-a', 0, {
      state: 'started',
      updateId: 'u1',
      updateStatus: 'rejected',
      updateReason: 'invalid_signature',
    }),
    target('agent-b', 1, { state: 'skipped', skipReason: 'rollout_halted' }),
    target('agent-c', 1, { state: 'skipped', skipReason: 'rollout_halted' }),
    target('agent-w', 0, { state: 'skipped', skipReason: 'package_wrong_platform' }),
  ],
}

const running: Rollout = {
  ...halted,
  id: 'r2',
  status: 'running',
  reason: null,
  finishedAt: null,
  counters: { total: 3, waiting: 2, inProgress: 1, succeeded: 0, failed: 0, skipped: 0 },
  targets: [
    target('agent-a', 0, { state: 'started', updateId: 'u2', updateStatus: 'installing' }),
    target('agent-b', 1),
    target('agent-c', 1),
  ],
}

const history: AgentUpdate = {
  id: 'u1',
  agentId: 'a1',
  packageId: 'p1',
  fromVersion: '0.9.0',
  toVersion: '0.10.0',
  status: 'rolledBack',
  reason: 'no_reconnection',
  requestedBy: 'u',
  requestedAt: '2026-12-15T09:00:00Z',
  lastSeenAt: '2026-12-15T09:12:00Z',
  finishedAt: '2026-12-15T09:12:00Z',
}

interface Setup {
  role?: 'Admin' | 'Viewer'
  rollouts?: Rollout[]
  create?: () => Response
  cancel?: () => Response
  upload?: () => Response
}

function install({
  role = 'Admin',
  rollouts = [halted, running],
  create,
  cancel,
  upload,
}: Setup = {}): RecordedCall[] {
  return stubApi(({ method, url }) => {
    if (url === '/api/v1/branding') return respond(defaultBrand)
    if (url === '/api/v1/auth/me') {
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
    if (url === '/api/v1/agent-updates/packages' && method === 'GET') return respond([pkg])
    if (url === '/api/v1/agent-updates/packages' && method === 'POST') return upload?.()
    if (url === '/api/v1/agent-updates/rollouts?limit=50') {
      return respond(rollouts.map((r) => ({ ...r, targets: null })))
    }
    if (url === '/api/v1/agent-updates/rollouts' && method === 'POST') return create?.()
    if (url.endsWith('/cancel') && method === 'POST') return cancel?.()
    const detail = /^\/api\/v1\/agent-updates\/rollouts\/(.+)$/.exec(url)
    if (detail !== null) return respond(rollouts.find((r) => r.id === detail[1]))
    if (url.startsWith('/api/v1/agent-updates?')) return respond([history])
    if (url === '/api/v1/agents') {
      return respond([
        summary('a1', 'web-01', { agentVersion: '0.9.0' }),
        summary('a2', 'db-01', { agentVersion: '0.10.0', presence: 'Offline' }),
      ])
    }
    if (url === '/api/v1/agent-groups')
      return respond([{ id: 'g1', name: 'Serveurs', color: 'blue', agentCount: 2 }])
    return undefined
  })
}

const codeInput = () => screen.getByLabelText('Code de l’application d’authentification')

describe('Agent updates page (F41)', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('lists the deployments with their outcome, and the waves with the pilot and the agents skipped from the start', async () => {
    const user = userEvent.setup()
    install()
    renderApp('/admin/updates')
    const cards = await screen.findAllByTestId('rollout-card')
    expect(cards).toHaveLength(2)
    const first = at(cards, 0)
    expect(within(first).getByText('Mise à jour vers 0.10.0')).toBeInTheDocument()
    expect(within(first).getByText('Arrêté')).toBeInTheDocument()
    expect(within(first).getByText('Arrêté : une mise à jour a échoué')).toBeInTheDocument()
    expect(first).toHaveTextContent('0 à jour · 1 en échec · 0 en cours · 0 en attente · 3 ignorés')
    // A finished rollout cannot be cancelled.
    expect(within(first).queryByRole('button', { name: 'Annuler le déploiement' })).toBeNull()
    expect(within(at(cards, 1)).getByRole('button', { name: 'Annuler le déploiement' })).toBeInTheDocument()

    await user.click(within(first).getByRole('button', { name: 'Détails' }))
    const detail = await within(first).findByTestId('rollout-detail')
    const pilot = within(detail).getByRole('region', { name: 'Vague 1' })
    expect(pilot).toHaveTextContent('agent-a')
    expect(pilot).toHaveTextContent('Signature invalide')
    expect(pilot).toHaveTextContent('Refusé')
    expect(within(detail).getByText(/pilote/)).toBeInTheDocument()
    const second = within(detail).getByRole('region', { name: 'Vague 2' })
    expect(second).toHaveTextContent('agent-b')
    expect(second).toHaveTextContent('Déploiement arrêté')
    const ignored = within(detail).getByRole('region', { name: 'Agents ignorés d’emblée' })
    expect(ignored).toHaveTextContent('agent-w')
    expect(ignored).toHaveTextContent('Paquet d’une autre plateforme')
  })

  it('shows no action to a viewer', async () => {
    install({ role: 'Viewer' })
    renderApp('/admin/updates')
    await screen.findAllByTestId('rollout-card')
    expect(screen.queryByRole('button', { name: 'Nouveau déploiement' })).toBeNull()
    expect(screen.queryByRole('button', { name: 'Annuler le déploiement' })).toBeNull()
  })

  it('asks a package, agents and the code before sending, and sends the code once with the options', async () => {
    const user = userEvent.setup()
    const calls = install({ create: () => respond({ ...running, id: 'r3' }, 201) })
    renderApp('/admin/updates')
    await user.click(await screen.findByRole('button', { name: 'Nouveau déploiement' }))
    await user.click(screen.getByRole('button', { name: 'Lancer le déploiement' }))
    expect(screen.getByText('Choisissez un paquet.')).toBeInTheDocument()
    expect(screen.getByText('Cochez au moins un agent.')).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/rollouts'))).toBe(false)

    await user.selectOptions(screen.getByLabelText('Paquet'), 'p1')
    // The agent already at the package's version says so.
    expect(await screen.findByRole('checkbox', { name: /db-01/ })).toBeInTheDocument()
    expect(screen.getByText('déjà à cette version')).toBeInTheDocument()
    await user.click(screen.getByRole('checkbox', { name: /web-01/ }))
    await user.clear(screen.getByLabelText('Agents par vague (1 à 50)'))
    await user.type(screen.getByLabelText('Agents par vague (1 à 50)'), '2')
    await user.click(screen.getByRole('checkbox', { name: /Arrêter au premier échec/ }))
    await user.type(codeInput(), '123 456')
    await user.click(screen.getByRole('button', { name: 'Lancer le déploiement' }))

    await waitFor(() => {
      expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/rollouts'))).toBe(true)
    })
    const post = at(
      calls.filter((c) => c.method === 'POST' && c.url.endsWith('/rollouts')),
      0,
    ).body
    expect(post).toEqual({
      packageId: 'p1',
      agentIds: ['a1'],
      waveSize: 2,
      pilotFirst: true,
      haltOnFailure: false,
      code: '123456',
    })
  })

  it('sends a group instead of agents, and refuses a wave size out of bounds', async () => {
    const user = userEvent.setup()
    const calls = install({ create: () => respond({ ...running, id: 'r3' }, 201) })
    renderApp('/admin/updates')
    await user.click(await screen.findByRole('button', { name: 'Nouveau déploiement' }))
    await user.selectOptions(screen.getByLabelText('Paquet'), 'p1')
    await user.click(screen.getByRole('radio', { name: 'Un groupe' }))
    await user.selectOptions(screen.getByLabelText('Groupe'), 'g1')
    await user.clear(screen.getByLabelText('Agents par vague (1 à 50)'))
    await user.type(screen.getByLabelText('Agents par vague (1 à 50)'), '80')
    await user.type(codeInput(), '123456')
    await user.click(screen.getByRole('button', { name: 'Lancer le déploiement' }))
    expect(screen.getByText('Entre 1 et 50.')).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/rollouts'))).toBe(false)

    await user.clear(screen.getByLabelText('Agents par vague (1 à 50)'))
    await user.type(screen.getByLabelText('Agents par vague (1 à 50)'), '5')
    await user.click(screen.getByRole('button', { name: 'Lancer le déploiement' }))
    await waitFor(() => {
      expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/rollouts'))).toBe(true)
    })
    expect(
      at(
        calls.filter((c) => c.method === 'POST' && c.url.endsWith('/rollouts')),
        0,
      ).body,
    ).toMatchObject({ groupId: 'g1', waveSize: 5 })
  })

  it('says why a code is refused and clears it', async () => {
    const user = userEvent.setup()
    install({ create: () => respond({ code: 'invalid_code', title: 'Invalid code.' }, 400) })
    renderApp('/admin/updates')
    await user.click(await screen.findByRole('button', { name: 'Nouveau déploiement' }))
    await user.selectOptions(screen.getByLabelText('Paquet'), 'p1')
    await user.click(await screen.findByRole('checkbox', { name: /web-01/ }))
    await user.type(codeInput(), '000000')
    await user.click(screen.getByRole('button', { name: 'Lancer le déploiement' }))
    expect(await screen.findByText('Code incorrect.')).toBeInTheDocument()
    expect(codeInput()).toHaveValue('')
  })

  it('cancels a running deployment after a confirmation', async () => {
    const user = userEvent.setup()
    const calls = install({ cancel: () => respond({ ...running, status: 'cancelled' }) })
    renderApp('/admin/updates')
    const cards = await screen.findAllByTestId('rollout-card')
    await user.click(within(at(cards, 1)).getByRole('button', { name: 'Annuler le déploiement' }))
    expect(await screen.findByText(/Les vagues pas encore envoyées sont abandonnées/)).toBeInTheDocument()
    expect(calls.some((c) => c.url.endsWith('/cancel'))).toBe(false)
    await user.click(
      within(screen.getByRole('dialog')).getByRole('button', { name: 'Annuler le déploiement' }),
    )
    await waitFor(() => {
      expect(
        calls.some((c) => c.method === 'POST' && c.url === '/api/v1/agent-updates/rollouts/r2/cancel'),
      ).toBe(true)
    })
  })

  it('lists the packages and uploads one with its signature', async () => {
    const user = userEvent.setup()
    const calls = install({ upload: () => respond({ ...pkg, id: 'p2', version: '0.11.0' }, 201) })
    renderApp('/admin/updates?tab=packages')
    expect(await screen.findByText('50 Mo')).toBeInTheDocument()
    expect(screen.getByText('linux-x64')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Envoyer' }))
    expect(screen.getByText('Choisissez le paquet et sa signature.')).toBeInTheDocument()

    await user.upload(
      screen.getByLabelText('Paquet'),
      new File(['ELF'], 'backuphub-agent', { type: 'application/octet-stream' }),
    )
    await user.upload(
      screen.getByLabelText('Signature (.minisig)'),
      new File(['untrusted comment: x\n'], 'agent.minisig'),
    )
    await user.click(screen.getByRole('button', { name: 'Envoyer' }))
    expect(await screen.findByText('Paquet 0.11.0 (linux-x64) envoyé.')).toBeInTheDocument()
    const post = at(
      calls.filter((c) => c.method === 'POST' && c.url.endsWith('/packages')),
      0,
    )
    expect(post.body).toBeInstanceOf(File)
  })

  it('says a package in use cannot be deleted', async () => {
    const user = userEvent.setup()
    install()
    stubApiDeleteConflict()
    renderApp('/admin/updates?tab=packages')
    await user.click(await screen.findByRole('button', { name: 'Supprimer' }))
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Supprimer' }))
    expect(
      await screen.findByText('Ce paquet est utilisé par une mise à jour ou un déploiement en cours.'),
    ).toBeInTheDocument()
  })

  it('shows the history with the reasons in words', async () => {
    install()
    renderApp('/admin/updates?tab=history')
    const row = await screen.findByRole('row', { name: /web-01/ })
    expect(row).toHaveTextContent('0.9.0 → 0.10.0')
    expect(row).toHaveTextContent('Retour arrière')
    expect(row).toHaveTextContent('Pas de reconnexion, ancienne version remise')
  })
})

/** The next DELETE of a package answers 409 `package_in_use`, the rest of the API as `install` made it. */
function stubApiDeleteConflict() {
  const previous = globalThis.fetch
  vi.stubGlobal(
    'fetch',
    vi.fn((url: string, init: RequestInit = {}) =>
      (init.method ?? 'GET') === 'DELETE'
        ? Promise.resolve(respond({ code: 'package_in_use', title: 'in use' }, 409))
        : previous(url, init),
    ),
  )
}

describe('signatureHeader', () => {
  it('is the base64 of the signature text', () => {
    expect(signatureHeader('untrusted comment: x\nRUQA\n')).toBe(btoa('untrusted comment: x\nRUQA\n'))
  })

  it('encodes non-ASCII text as UTF-8 bytes', () => {
    expect(atob(signatureHeader('é'))).toBe('Ã©')
  })
})
