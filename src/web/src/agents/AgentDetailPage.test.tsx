import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import { detail, installAgentsApi, newServer, summary, type FakeAgentsServer } from '@/test/agentsServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { renderApp, type RecordedCall } from '@/test/renderApp'
import type { AgentLabel } from './agentsApi'

const prod: AgentLabel = { id: 'g1', name: 'Production', color: 'orange', agentCount: 0 }
const staging: AgentLabel = { id: 'g2', name: 'Staging', color: 'blue', agentCount: 0 }
const critical: AgentLabel = { id: 't1', name: 'Critique', color: 'red', agentCount: 0 }

describe('Agent detail page', () => {
  let server: FakeAgentsServer
  let calls: RecordedCall[]

  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    vi.stubGlobal('EventSource', FakeEventSource)
    server = newServer({
      groups: [prod, staging],
      tags: [critical],
      agents: [detail(summary('a1', 'web-01', { groups: [prod], hostname: 'vps-web' }))],
    })
    calls = installAgentsApi(server)
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('shows what the agent reports, its certificate, roots and hooks', async () => {
    renderApp('/agents/a1')

    expect(await screen.findByRole('heading', { name: 'web-01' })).toBeInTheDocument()
    expect(screen.getByText('En ligne')).toBeInTheDocument()
    expect(screen.getByText('vps-web')).toBeInTheDocument()
    expect(screen.getByText('Linux Debian 13')).toBeInTheDocument()
    expect(screen.getByText('restic 0.20.0')).toBeInTheDocument()
    expect(screen.getByText('0123456789ABCDEF')).toBeInTheDocument()
    expect(screen.getByText('/srv')).toBeInTheDocument()
    expect(screen.getByText('stop-stack')).toBeInTheDocument()
    expect(screen.getAllByText("Défini localement sur l'agent, en lecture seule.")).toHaveLength(2)
  })

  it('renames the agent', async () => {
    const user = userEvent.setup()
    renderApp('/agents/a1')
    await user.click(await screen.findByRole('button', { name: "Renommer l'agent" }))
    const field = screen.getByLabelText("Nom de l'agent")
    await user.clear(field)
    await user.type(field, 'Serveur web')
    await user.click(screen.getByRole('button', { name: 'Enregistrer' }))

    expect(await screen.findByRole('heading', { name: 'Serveur web' })).toBeInTheDocument()
    expect(calls.find((c) => c.method === 'PATCH')).toMatchObject({
      url: '/api/v1/agents/a1',
      body: { name: 'Serveur web' },
    })
  })

  it('revokes only after a confirmation that says it is irreversible', async () => {
    const user = userEvent.setup()
    renderApp('/agents/a1')
    await user.click(await screen.findByRole('button', { name: 'Révoquer' }))

    const dialog = within(await screen.findByRole('dialog', { name: 'Révoquer cet agent ?' }))
    expect(dialog.getByText(/irréversible/)).toBeInTheDocument()
    expect(calls.some((c) => c.url.endsWith('/revoke'))).toBe(false)
    // 10c-2: the current TOTP code is asked again; nothing is sent without it.
    await user.click(dialog.getByRole('button', { name: 'Révoquer définitivement' }))
    expect(dialog.getByText(/Saisissez le code à 6 chiffres/)).toBeInTheDocument()
    expect(calls.some((c) => c.url.endsWith('/revoke'))).toBe(false)

    await user.type(dialog.getByLabelText('Code de l’application d’authentification'), '000000')
    await user.click(dialog.getByRole('button', { name: 'Révoquer définitivement' }))
    expect(await dialog.findByText(/Code incorrect/)).toBeInTheDocument()

    await user.type(dialog.getByLabelText('Code de l’application d’authentification'), '123456')
    await user.click(dialog.getByRole('button', { name: 'Révoquer définitivement' }))
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    const revoke = calls.filter((c) => c.url.endsWith('/revoke')).at(-1)
    expect(revoke?.method).toBe('POST')
    expect(revoke?.body).toEqual({ code: '123456' })
    expect(await screen.findByText('Révoqué')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Révoquer' })).not.toBeInTheDocument()
    expect(screen.getByText('Aucun certificat actif.')).toBeInTheDocument()
  })

  it('cancelling the confirmation revokes nothing', async () => {
    const user = userEvent.setup()
    renderApp('/agents/a1')
    await user.click(await screen.findByRole('button', { name: 'Révoquer' }))
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Annuler' }))

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(calls.some((c) => c.url.endsWith('/revoke'))).toBe(false)
  })

  it('assigns groups and tags by replacing the list', async () => {
    const user = userEvent.setup()
    renderApp('/agents/a1')
    const groups = within(await screen.findByRole('group', { name: 'Groupes' }))
    expect(await groups.findByRole('checkbox', { name: 'Production' })).toBeChecked()

    await user.click(groups.getByRole('checkbox', { name: 'Staging' }))
    await waitFor(() => {
      expect(calls.filter((c) => c.method === 'PUT').at(-1)).toMatchObject({
        url: '/api/v1/agents/a1/groups',
        body: { ids: ['g1', 'g2'] },
      })
    })
    await user.click(groups.getByRole('checkbox', { name: 'Production' }))
    await waitFor(() => {
      expect(calls.filter((c) => c.method === 'PUT').at(-1)?.body).toEqual({ ids: ['g2'] })
    })

    const tags = within(screen.getByRole('group', { name: 'Étiquettes' }))
    await user.click(await tags.findByRole('checkbox', { name: 'Critique' }))
    await waitFor(() => {
      expect(calls.filter((c) => c.method === 'PUT').at(-1)).toMatchObject({
        url: '/api/v1/agents/a1/tags',
        body: { ids: ['t1'] },
      })
    })
  })

  it('is read-only for a viewer', async () => {
    server.role = 'Viewer'
    renderApp('/agents/a1')
    await screen.findByRole('heading', { name: 'web-01' })

    expect(screen.queryByRole('button', { name: 'Révoquer' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: "Renommer l'agent" })).not.toBeInTheDocument()
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument()
    expect(screen.getByText('Production')).toBeInTheDocument()
  })

  it('says when the agent does not exist', async () => {
    renderApp('/agents/unknown')
    expect(await screen.findByText('Agent introuvable.')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Retour aux agents' })).toHaveAttribute('href', '/agents')
  })
})
