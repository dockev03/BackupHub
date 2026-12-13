import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import {
  destination,
  detail,
  installAgentsApi,
  newServer,
  summary,
  type FakeAgentsServer,
} from '@/test/agentsServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { integrityCheck, repositoryIntegrity } from '@/test/maintenanceServer'
import { renderApp, type RecordedCall } from '@/test/renderApp'

function seeded(overrides: Partial<FakeAgentsServer> = {}): FakeAgentsServer {
  return newServer({
    agents: [detail(summary('a1', 'web-01'))],
    destinations: [destination('d1', 'Drive')],
    ...overrides,
  })
}

describe('Integrity page (F20)', () => {
  let server: FakeAgentsServer
  let calls: RecordedCall[]

  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    vi.stubGlobal('EventSource', FakeEventSource)
    server = seeded()
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  function open() {
    calls = installAgentsApi(server)
    const user = userEvent.setup()
    renderApp('/integrity')
    return user
  }

  it('is in the navigation and says when there is no repository', async () => {
    open()
    expect(await screen.findByRole('heading', { name: 'Intégrité' })).toBeInTheDocument()
    expect(await screen.findByText(/Aucun dépôt/)).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Intégrité' })).toHaveAttribute('href', '/integrity')
  })

  it('shows a healthy repository with its last and next check', async () => {
    server.repositories = [repositoryIntegrity({ health: 'healthy', checks: [integrityCheck('c1')] })]
    open()
    const card = await screen.findByTestId('repository-integrity')
    expect(within(card).getByText('web-01 → Drive')).toBeInTheDocument()
    expect(within(card).getByText('Sain')).toBeInTheDocument()
    expect(within(card).getByTestId('last-check')).toHaveTextContent('5 % des données relues')
    expect(within(card).getByText('Tous les 7 jours, 5 % des données relues')).toBeInTheDocument()
    expect(within(card).queryByTestId('damage-report')).not.toBeInTheDocument()
  })

  it('names the broken packs and the errors of a damaged repository', async () => {
    server.repositories = [
      repositoryIntegrity({
        health: 'damaged',
        checks: [
          integrityCheck('c1', {
            damaged: true,
            errorCount: 2,
            brokenPacks: ['pack-aaaa'],
            errors: ['pack pack-aaaa: not found'],
          }),
        ],
      }),
    ]
    open()
    const report = await screen.findByTestId('damage-report')
    expect(screen.getByText('Endommagé', { selector: '[data-status]' })).toBeInTheDocument()
    expect(within(report).getByText('Dépôt endommagé : 2 erreurs détectées.')).toBeInTheDocument()
    expect(within(report).getByText('pack-aaaa')).toBeInTheDocument()
    expect(within(report).getByText('pack pack-aaaa: not found')).toBeInTheDocument()
  })

  it('tells a check that could not run apart from a damaged repository', async () => {
    server.repositories = [
      repositoryIntegrity({
        health: 'failed',
        checks: [integrityCheck('c1', { status: 'Failed', damaged: null, message: 'accès refusé' })],
      }),
    ]
    open()
    expect(await screen.findByText('Contrôle impossible')).toBeInTheDocument()
    expect(screen.getByText('accès refusé')).toBeInTheDocument()
    expect(screen.queryByTestId('damage-report')).not.toBeInTheDocument()
  })

  it('starts a check, then offers to cancel it while it runs', async () => {
    server.repositories = [repositoryIntegrity({ health: 'unknown' })]
    const user = open()
    await user.click(await screen.findByRole('button', { name: 'Contrôler maintenant' }))
    expect(await screen.findByTestId('active-check')).toHaveTextContent('En attente')
    expect(
      calls.some((c) => c.method === 'POST' && c.url === '/api/v1/repositories/r1/integrity/checks'),
    ).toBe(true)
    await user.click(screen.getByRole('button', { name: 'Annuler le contrôle' }))
    await waitFor(() => {
      expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/cancel'))).toBe(true)
    })
    expect(await screen.findByRole('button', { name: 'Contrôler maintenant' })).toBeInTheDocument()
  })

  it('words the refusal of the API', async () => {
    server.repositories = [repositoryIntegrity()]
    server.maintenanceFailure = { status: 409, code: 'agent_offline' }
    const user = open()
    await user.click(await screen.findByRole('button', { name: 'Contrôler maintenant' }))
    expect(await screen.findByText(/L’agent est hors ligne/)).toBeInTheDocument()
  })

  it('does not offer a check of a repository no run created yet', async () => {
    server.repositories = [repositoryIntegrity({ initialized: false, health: 'unknown' })]
    open()
    expect(await screen.findByText(/n’existe pas encore/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Contrôler maintenant' })).toBeDisabled()
  })

  it('saves the settings of a repository, refusing a wrong value before the API', async () => {
    server.repositories = [repositoryIntegrity()]
    const user = open()
    await user.click(await screen.findByRole('button', { name: 'Réglages' }))
    const dialog = within(await screen.findByRole('dialog'))
    const interval = dialog.getByLabelText('Intervalle (jours)')
    await user.clear(interval)
    await user.type(interval, '120')
    await user.click(dialog.getByRole('button', { name: 'Enregistrer' }))
    expect(await dialog.findByText('Saisissez un nombre entier de jours entre 1 et 90.')).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'PUT')).toBe(false)

    await user.clear(interval)
    await user.type(interval, '14')
    await user.click(dialog.getByRole('checkbox', { name: /Contrôle complet une fois par mois/ }))
    await user.click(dialog.getByRole('button', { name: 'Enregistrer' }))
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(calls.find((c) => c.method === 'PUT')?.body).toEqual({
      enabled: true,
      intervalDays: 14,
      subsetPercent: 5,
      fullMonthly: true,
    })
  })

  it('lists the history of the checks', async () => {
    server.repositories = [
      repositoryIntegrity({
        checks: [integrityCheck('c2', { trigger: 'Manual' }), integrityCheck('c1', { damaged: true })],
      }),
    ]
    const user = open()
    await user.click(await screen.findByRole('button', { name: 'Afficher l’historique (2 contrôles)' }))
    const rows = screen.getAllByTestId('check-row')
    expect(rows).toHaveLength(2)
    expect(rows[0]).toHaveTextContent('Manuel')
    expect(rows[1]).toHaveTextContent('Endommagé')
  })

  it('is read-only for a viewer', async () => {
    server.role = 'Viewer'
    server.repositories = [repositoryIntegrity()]
    open()
    await screen.findByTestId('repository-integrity')
    expect(screen.queryByRole('button', { name: 'Contrôler maintenant' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Réglages' })).not.toBeInTheDocument()
  })
})
