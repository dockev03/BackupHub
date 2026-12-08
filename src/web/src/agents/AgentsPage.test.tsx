import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n, { changeLocale } from '@/i18n'
import { detail, installAgentsApi, newServer, summary, type FakeAgentsServer } from '@/test/agentsServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { renderApp, type RecordedCall } from '@/test/renderApp'
import type { AgentLabel } from './agentsApi'

const prod: AgentLabel = { id: 'g1', name: 'Production', color: 'orange', agentCount: 0 }
const critical: AgentLabel = { id: 't1', name: 'Critique', color: 'red', agentCount: 0 }

function seeded(overrides: Partial<FakeAgentsServer> = {}): FakeAgentsServer {
  const web = summary('a1', 'web-01', { groups: [prod], tags: [critical] })
  const db = summary('a2', 'db-01', { presence: 'Offline', os: 'windows', lastSeenAt: null })
  return newServer({
    agents: [detail(web), detail(db)],
    groups: [prod],
    tags: [critical],
    ...overrides,
  })
}

/** A missing element fails the test with a clear message instead of a type assertion. */
function fail(): never {
  throw new Error('Expected row not found')
}

const agentListCalls = (calls: RecordedCall[]) =>
  calls.filter((c) => c.method === 'GET' && c.url.startsWith('/api/v1/agents'))

describe('Agents page', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    FakeEventSource.instances = []
    vi.stubGlobal('EventSource', FakeEventSource)
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('lists the agents with their status, system, groups and tags', async () => {
    installAgentsApi(seeded())
    renderApp('/agents')

    const table = await screen.findByRole('table')
    const rows = within(table).getAllByRole('row')
    expect(rows).toHaveLength(3)
    const web = within(rows.at(1) ?? fail())
    expect(web.getByRole('link', { name: 'web-01' })).toHaveAttribute('href', '/agents/a1')
    expect(web.getByText('En ligne')).toBeInTheDocument()
    expect(web.getByText('Production')).toBeInTheDocument()
    expect(web.getByText('Critique')).toBeInTheDocument()
    const db = within(rows.at(2) ?? fail())
    expect(db.getByText('Hors ligne')).toBeInTheDocument()
    expect(db.getByText('Windows')).toBeInTheDocument()
    expect(db.getByText('Jamais')).toBeInTheDocument()
    expect(screen.getByTestId('agents-total')).toHaveTextContent('2 agents')
  })

  it('shows an agent going offline from the server event, without a reload (offline under 90 s)', async () => {
    const server = seeded()
    installAgentsApi(server)
    renderApp('/agents')
    const row = async () => within(await screen.findByRole('row', { name: /web-01/ }))
    expect((await row()).getByText('En ligne')).toBeInTheDocument()
    await waitFor(() => {
      expect(FakeEventSource.instances).toHaveLength(1)
    })

    // The server marks the agent offline, then tells the browser (SSE `agent`, ADR-0015).
    const web = server.agents[0]
    if (web === undefined) throw new Error('seed')
    web.summary.presence = 'Offline'
    act(() => {
      FakeEventSource.instances[0]?.emit('agent', {
        agentId: 'a1',
        state: 'offline',
        at: new Date().toISOString(),
      })
    })

    await waitFor(async () => {
      expect((await row()).getByText('Hors ligne')).toBeInTheDocument()
    })
  })

  it('filters by group, tag, status and text, and keeps the filters in the URL', async () => {
    const calls = installAgentsApi(seeded())
    const user = userEvent.setup()
    renderApp('/agents')
    await screen.findByRole('table')

    await user.selectOptions(screen.getByLabelText('Groupe'), 'g1')
    await waitFor(() => {
      expect(screen.getAllByRole('row')).toHaveLength(2)
    })
    expect(screen.getByTestId('where')).toHaveTextContent('/agents?group=g1')
    expect(agentListCalls(calls).at(-1)?.url).toBe('/api/v1/agents?group=g1')

    await user.selectOptions(screen.getByLabelText('Étiquette'), 't1')
    await waitFor(() => {
      expect(agentListCalls(calls).at(-1)?.url).toBe('/api/v1/agents?group=g1&tag=t1')
    })
    await user.selectOptions(screen.getByLabelText('Statut'), 'offline')
    expect(await screen.findByText('Aucun agent ne correspond aux filtres.')).toBeInTheDocument()

    await user.selectOptions(screen.getByLabelText('Groupe'), '')
    await user.selectOptions(screen.getByLabelText('Étiquette'), '')
    await user.selectOptions(screen.getByLabelText('Statut'), '')
    await user.type(screen.getByLabelText('Rechercher'), 'DB')
    await waitFor(() => {
      expect(screen.getAllByRole('row')).toHaveLength(2)
    })
    expect(screen.getByRole('link', { name: 'db-01' })).toBeInTheDocument()
  })

  it('opens with the filters of the URL', async () => {
    const calls = installAgentsApi(seeded())
    renderApp('/agents?status=offline')
    await screen.findByRole('link', { name: 'db-01' })
    expect(screen.queryByRole('link', { name: 'web-01' })).not.toBeInTheDocument()
    expect(agentListCalls(calls)[0]?.url).toBe('/api/v1/agents?status=offline')
  })

  it('says so when nobody is enrolled yet', async () => {
    installAgentsApi(newServer())
    renderApp('/agents')
    expect(await screen.findByText(/Aucun agent enrôlé pour l'instant/)).toBeInTheDocument()
  })

  it('shows the error when the list cannot be loaded', async () => {
    installAgentsApi(seeded({ failList: true }))
    renderApp('/agents')
    expect(await screen.findByRole('alert')).toHaveTextContent("Les agents n'ont pas pu être chargés.")
  })

  it('hides the administration buttons from a viewer', async () => {
    installAgentsApi(seeded({ role: 'Viewer' }))
    renderApp('/agents')
    await screen.findByRole('table')
    expect(screen.queryByRole('button', { name: /Ajouter un agent/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Groupes et étiquettes/ })).not.toBeInTheDocument()
  })

  it('is in English too', async () => {
    changeLocale('en')
    installAgentsApi(seeded())
    renderApp('/agents')
    expect(await screen.findByText('Offline')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Add an agent/ })).toBeInTheDocument()
    expect(screen.getByRole('columnheader', { name: 'Last activity' })).toBeInTheDocument()
  })
})
