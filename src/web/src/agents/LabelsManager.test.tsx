import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import { detail, installAgentsApi, newServer, summary, type FakeAgentsServer } from '@/test/agentsServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { renderApp, type RecordedCall } from '@/test/renderApp'
import type { AgentLabel } from './agentsApi'

const prod: AgentLabel = { id: 'g1', name: 'Production', color: 'orange', agentCount: 0 }

async function openManager(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByRole('button', { name: /Groupes et étiquettes/ }))
  return within(await screen.findByRole('dialog', { name: 'Groupes et étiquettes' }))
}

describe('Groups and tags manager', () => {
  let server: FakeAgentsServer
  let calls: RecordedCall[]

  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    vi.stubGlobal('EventSource', FakeEventSource)
    // Fresh objects each time: the fake server edits its labels in place.
    const group = { ...prod }
    server = newServer({
      groups: [group],
      agents: [detail(summary('a1', 'web-01', { groups: [{ ...group }] }))],
    })
    calls = installAgentsApi(server)
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('lists the groups and the tags with how many agents carry each', async () => {
    const user = userEvent.setup()
    renderApp('/agents')
    const dialog = await openManager(user)

    const groups = within(await dialog.findByRole('region', { name: 'Groupes' }))
    expect(groups.getByText('Production')).toBeInTheDocument()
    expect(groups.getByText('1 agent')).toBeInTheDocument()
    expect(
      within(dialog.getByRole('region', { name: 'Étiquettes' })).getByText('Aucune étiquette.'),
    ).toBeInTheDocument()
  })

  it('creates a group with a colour, and the page filter offers it', async () => {
    const user = userEvent.setup()
    renderApp('/agents')
    const dialog = await openManager(user)
    const groups = within(await dialog.findByRole('region', { name: 'Groupes' }))

    await user.type(groups.getByLabelText('Nouveau groupe'), 'Staging')
    await user.click(groups.getByRole('radio', { name: 'Bleu' }))
    await user.click(groups.getByRole('button', { name: 'Ajouter' }))

    expect(await groups.findByText('Staging')).toBeInTheDocument()
    const post = calls.find((c) => c.method === 'POST' && c.url === '/api/v1/agent-groups')
    expect(post?.body).toEqual({ name: 'Staging', color: 'blue' })
    expect(groups.getByLabelText('Nouveau groupe')).toHaveValue('')
    expect(screen.getByRole('option', { name: 'Staging' })).toBeInTheDocument()
  })

  it('tells that a name is already used', async () => {
    const user = userEvent.setup()
    renderApp('/agents')
    const dialog = await openManager(user)
    const groups = within(await dialog.findByRole('region', { name: 'Groupes' }))

    await user.type(groups.getByLabelText('Nouveau groupe'), 'production')
    await user.click(groups.getByRole('button', { name: 'Ajouter' }))

    expect(await groups.findByRole('alert')).toHaveTextContent('Ce nom est déjà utilisé')
  })

  it('renames and recolours a group', async () => {
    const user = userEvent.setup()
    renderApp('/agents')
    const dialog = await openManager(user)
    const groups = within(await dialog.findByRole('region', { name: 'Groupes' }))

    await user.click(await groups.findByRole('button', { name: 'Modifier Production' }))
    const name = groups.getByDisplayValue('Production')
    await user.clear(name)
    await user.type(name, 'Prod')
    const [green] = groups.getAllByRole('radio', { name: 'Vert' })
    if (green === undefined) throw new Error('No green swatch')
    await user.click(green)
    await user.click(groups.getByRole('button', { name: 'Enregistrer' }))

    await waitFor(() => {
      expect(calls.find((c) => c.method === 'PATCH')?.body).toEqual({ name: 'Prod', color: 'green' })
    })
    expect(await groups.findByText('Prod')).toBeInTheDocument()
  })

  it('asks for confirmation before deleting, and tells how many agents lose it', async () => {
    const user = userEvent.setup()
    renderApp('/agents')
    const dialog = await openManager(user)
    const groups = within(await dialog.findByRole('region', { name: 'Groupes' }))

    await user.click(await groups.findByRole('button', { name: 'Supprimer Production' }))
    expect(groups.getByText(/Elle sera retirée de 1 agent\./)).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'DELETE')).toBe(false)

    await user.click(groups.getByRole('button', { name: 'Supprimer' }))

    await waitFor(() => {
      expect(groups.queryByText('Production')).not.toBeInTheDocument()
    })
    expect(calls.find((c) => c.method === 'DELETE')?.url).toBe('/api/v1/agent-groups/g1')
  })
})
