import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import { installAgentsApi, newServer } from '@/test/agentsServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { renderApp } from '@/test/renderApp'
import { setupProgress } from './setupStep'

const where = () => screen.getByTestId('where').textContent

async function fillClient(user: ReturnType<typeof userEvent.setup>) {
  await user.type(await screen.findByLabelText('Nom'), 'Premier Drive')
  await user.type(screen.getByLabelText('ID client OAuth'), 'id.apps.googleusercontent.com')
  await user.type(screen.getByLabelText('Secret client OAuth'), 'GOCSPX-secret')
  await user.click(screen.getByRole('button', { name: 'Continuer' }))
}

describe('First-run wizard, step "first destination"', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    FakeEventSource.instances = []
    vi.stubGlobal('EventSource', FakeEventSource)
    setupProgress.write('destination')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    setupProgress.clear()
  })

  it('creates and authorizes the first destination by pasting the token, then ends the wizard', async () => {
    const server = newServer({
      oauth: { available: false, reason: 'host_is_ip', redirectUri: null, scope: 'drive.file' },
    })
    installAgentsApi(server)
    const user = userEvent.setup()
    renderApp('/setup')

    expect(await screen.findByText(/Cette étape est facultative/)).toBeInTheDocument()
    // No test button here: it needs an agent, and none is enrolled yet.
    expect(screen.getByText(/une fois un premier agent ajouté/)).toBeInTheDocument()
    await fillClient(user)
    await user.click(await screen.findByLabelText('Résultat de rclone authorize'))
    await user.paste('{"access_token":"a","token_type":"Bearer","refresh_token":"r"}')
    await user.click(screen.getByRole('button', { name: 'Enregistrer le token' }))

    await waitFor(() => {
      expect(where()).toBe('/')
    })
    expect(server.destinations).toHaveLength(1)
    expect(server.destinations[0]?.status).toBe('Connected')
    expect(setupProgress.read()).toBeUndefined()
  })

  it('drops the wizard progress before leaving for Google, which returns to the Destinations page', async () => {
    const assign = vi.fn()
    vi.stubGlobal('location', { href: window.location.href, assign })
    installAgentsApi(newServer())
    const user = userEvent.setup()
    renderApp('/setup')

    await fillClient(user)
    await user.click(await screen.findByRole('button', { name: 'Autoriser avec Google' }))
    await waitFor(() => {
      expect(assign).toHaveBeenCalledTimes(1)
    })
    expect(setupProgress.read()).toBeUndefined()
  })

  it('can be skipped, leaving the destination for later', async () => {
    const server = newServer()
    installAgentsApi(server)
    const user = userEvent.setup()
    renderApp('/setup')
    await user.click(await screen.findByRole('button', { name: 'Passer cette étape' }))
    await waitFor(() => {
      expect(where()).toBe('/')
    })
    expect(server.destinations).toHaveLength(0)
  })
})
