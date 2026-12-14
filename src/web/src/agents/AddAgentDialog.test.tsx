import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import { detail, installAgentsApi, newServer, summary, type FakeAgentsServer } from '@/test/agentsServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { renderApp, type RecordedCall } from '@/test/renderApp'

const token = 'tok_0123456789abcdefghijklmnopqrstuvwxyz-ABCD'

async function openWizard(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByRole('button', { name: /Ajouter un agent/ }))
  return screen.findByRole('dialog', { name: 'Ajouter un agent' })
}

describe('Add an agent wizard', () => {
  let server: FakeAgentsServer
  let calls: RecordedCall[]

  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    FakeEventSource.instances = []
    vi.stubGlobal('EventSource', FakeEventSource)
    server = newServer()
    calls = installAgentsApi(server)
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('creates a token and shows the archive installation command with the token on the standard input', async () => {
    const user = userEvent.setup()
    renderApp('/agents')
    const dialog = within(await openWizard(user))

    // The host is prefilled from the public URL of the server and can be edited.
    expect(dialog.getByLabelText(/Adresse du serveur/)).toHaveValue('backup.example.org')
    await user.type(dialog.getByLabelText(/Libellé du jeton/), 'Serveur web')
    await user.type(dialog.getByLabelText(/Dossiers à sauvegarder/), '/srv{Enter}/home')
    await user.click(dialog.getByRole('button', { name: 'Générer le jeton' }))

    const command = await dialog.findByTestId('install-command')
    expect(command.textContent.split('\n')).toEqual([
      'tar xzf <archive>.tar.gz',
      'cd <archive>',
      `printf '%s' '${token}' | sudo ./install.sh --server https://backup.example.org:9443 --ca-fingerprint ${server.nextToken.caFingerprint} --allowed-root '/srv' --allowed-root '/home' --token-stdin`,
    ])
    expect(command.textContent).not.toMatch(/--token(?!-stdin)/)
    const post = calls.find((c) => c.method === 'POST' && c.url === '/api/v1/enrollment-tokens')
    expect(post?.body).toEqual({ label: 'Serveur web' })
    expect(dialog.getByRole('alert')).toHaveTextContent(/à usage unique.*ne sera plus affiché/)
    expect(dialog.getByText("En attente de l'agent…")).toBeInTheDocument()
  })

  it('switches to the msiexec command of the Windows MSI', async () => {
    const user = userEvent.setup()
    renderApp('/agents')
    const dialog = within(await openWizard(user))
    await user.type(dialog.getByLabelText(/Dossiers à sauvegarder/), 'D:\\Data')
    await user.click(dialog.getByRole('button', { name: 'Générer le jeton' }))
    await dialog.findByTestId('install-command')

    await user.click(dialog.getByRole('tab', { name: 'Windows' }))

    const command = dialog.getByTestId('install-command').textContent
    expect(command).toMatch(/^msiexec \/i "<package>\.msi" \/qn /)
    expect(command).toContain(`ENROLL_TOKEN=${token}`)
    expect(command).toContain('ALLOWED_ROOTS="D:\\Data"')
    expect(command).not.toContain('printf')
    expect(dialog.getByText(/invite de commandes administrateur/)).toBeInTheDocument()
    expect(dialog.getByText(/jamais écrit dans le journal d'installation/)).toBeInTheDocument()
  })

  it('refuses a host that is not a name or an address, and creates nothing', async () => {
    const user = userEvent.setup()
    renderApp('/agents')
    const dialog = within(await openWizard(user))
    const host = dialog.getByLabelText(/Adresse du serveur/)
    await user.clear(host)
    await user.type(host, 'https://x.test:9443')

    await user.click(dialog.getByRole('button', { name: 'Générer le jeton' }))

    expect(await dialog.findByText(/Saisissez un nom de domaine/)).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'POST' && c.url === '/api/v1/enrollment-tokens')).toBe(false)
  })

  it('copies the command to the clipboard', async () => {
    const user = userEvent.setup()
    renderApp('/agents')
    const writeText = vi.spyOn(navigator.clipboard, 'writeText').mockResolvedValue()
    const dialog = within(await openWizard(user))
    await user.click(dialog.getByRole('button', { name: 'Générer le jeton' }))
    await dialog.findByTestId('install-command')

    await user.click(dialog.getByRole('button', { name: 'Copier la commande' }))

    expect(writeText).toHaveBeenCalledWith(expect.stringContaining(`'${token}'`))
    expect(await dialog.findByText('Commande copiée.')).toBeInTheDocument()
  })

  it('shows the agent online once the token is consumed', async () => {
    const user = userEvent.setup()
    renderApp('/agents')
    const dialog = within(await openWizard(user))
    await user.click(dialog.getByRole('button', { name: 'Générer le jeton' }))
    await dialog.findByText("En attente de l'agent…")

    // The agent enrols: the token is consumed and the server tells the browser.
    server.agents.push(detail(summary('new-agent', 'vps-02')))
    const used = server.tokens[0]
    if (used === undefined) throw new Error('token')
    used.state = 'Consumed'
    used.consumedAt = new Date().toISOString()
    used.consumedByAgentId = 'new-agent'
    act(() => {
      FakeEventSource.instances[0]?.emit('agent', {
        agentId: 'new-agent',
        state: 'online',
        at: new Date().toISOString(),
      })
    })

    expect(await dialog.findByText('Agent enrôlé : vps-02')).toBeInTheDocument()
    expect(dialog.getByText('En ligne')).toBeInTheDocument()
    expect(dialog.getByRole('link', { name: "Voir l'agent" })).toHaveAttribute('href', '/agents/new-agent')
    expect(dialog.getByRole('button', { name: 'Terminer' })).toBeInTheDocument()
  })

  it('says when the token has expired', async () => {
    const user = userEvent.setup()
    renderApp('/agents')
    const dialog = within(await openWizard(user))
    await user.click(dialog.getByRole('button', { name: 'Générer le jeton' }))
    await dialog.findByText("En attente de l'agent…")

    const used = server.tokens[0]
    if (used === undefined) throw new Error('token')
    used.state = 'Expired'
    act(() => {
      FakeEventSource.instances[0]?.emit('agent', {
        agentId: 'x',
        state: 'offline',
        at: new Date().toISOString(),
      })
    })

    expect(await dialog.findByText(/Le jeton a expiré/)).toBeInTheDocument()
  })

  it('keeps the token out of the browser storage and forgets it when the window closes', async () => {
    const user = userEvent.setup()
    renderApp('/agents')
    const dialog = within(await openWizard(user))
    await user.click(dialog.getByRole('button', { name: 'Générer le jeton' }))
    await dialog.findByTestId('install-command')

    for (const storage of [window.localStorage, window.sessionStorage]) {
      for (let i = 0; i < storage.length; i += 1) {
        expect(storage.getItem(storage.key(i) ?? '') ?? '').not.toContain(token)
      }
    }
    await user.click(dialog.getByRole('button', { name: 'Fermer' }))
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(document.body.textContent).not.toContain(token)

    // Reopening starts from the form: the token is not shown again.
    await openWizard(user)
    expect(screen.queryByTestId('install-command')).not.toBeInTheDocument()
    expect(document.body.textContent).not.toContain(token)
  })

  it('closes with Escape and gives the focus back to the button that opened it', async () => {
    const user = userEvent.setup()
    renderApp('/agents')
    const opener = await screen.findByRole('button', { name: /Ajouter un agent/ })
    await user.click(opener)
    await screen.findByRole('dialog')

    await user.keyboard('{Escape}')

    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(opener).toHaveFocus()
  })

  it('says so when the server refuses to create the token', async () => {
    // The rest of the API answers as before: only the token creation is refused.
    const answer = globalThis.fetch
    vi.stubGlobal('fetch', (url: string, init?: RequestInit) =>
      url === '/api/v1/enrollment-tokens' && init?.method === 'POST'
        ? Promise.resolve(new Response('{}', { status: 403 }))
        : answer(url, init),
    )
    const user = userEvent.setup()
    renderApp('/agents')
    const dialog = within(await openWizard(user))

    await user.click(dialog.getByRole('button', { name: 'Générer le jeton' }))

    expect(await dialog.findByText('Seul un administrateur peut créer un jeton.')).toBeInTheDocument()
    expect(screen.queryByTestId('install-command')).not.toBeInTheDocument()
  })
})
