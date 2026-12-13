import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import { detail, installAgentsApi, job, newServer, summary, type FakeAgentsServer } from '@/test/agentsServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { channel, delivery, rule } from '@/test/notificationsServer'
import { renderApp, type RecordedCall } from '@/test/renderApp'

/** The item at `index`; the test fails with a clear message when the list is shorter. */
function at<T>(items: readonly T[], index: number): T {
  const item = items[index]
  if (item === undefined) throw new Error(`No item at ${String(index)} in a list of ${String(items.length)}`)
  return item
}

function seeded(overrides: Partial<FakeAgentsServer> = {}): FakeAgentsServer {
  return newServer({
    agents: [detail(summary('a1', 'web-01'))],
    jobs: [job('j1', 'Documents')],
    channels: [channel('c1', { name: 'Équipe', type: 'webhook' })],
    ...overrides,
  })
}

describe('Notifications page (F30, F31, F36)', () => {
  let server: FakeAgentsServer
  let calls: RecordedCall[]

  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    vi.stubGlobal('EventSource', FakeEventSource)
    server = seeded()
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    window.localStorage.removeItem('bh-locale')
  })

  function open(path = '/notifications') {
    calls = installAgentsApi(server)
    const user = userEvent.setup()
    renderApp(path)
    return user
  }

  const writes = () => calls.filter((c) => c.method !== 'GET' && c.url.startsWith('/api/v1/notifications'))

  it('is reached from the bell and the settings, and lists the channels without their secrets', async () => {
    server.channels = [
      channel('c1', { name: 'Équipe', type: 'webhook', urlHost: 'hooks.example.org' }),
      channel('c2', {
        name: 'Alertes',
        type: 'email',
        isDefault: true,
        recipients: ['ops@example.org'],
        hasUrl: false,
        urlHost: null,
      }),
    ]
    const user = open('/')
    await user.click(await screen.findByRole('button', { name: 'Notifications' }))
    expect(await screen.findByRole('heading', { name: 'Notifications', level: 1 })).toBeInTheDocument()
    const cards = await screen.findAllByTestId('channel')
    expect(cards).toHaveLength(2)
    expect(within(at(cards, 0)).getByText('hooks.example.org')).toBeInTheDocument()
    expect(within(at(cards, 1)).getByText('ops@example.org')).toBeInTheDocument()
    expect(within(at(cards, 1)).getByText('Par défaut')).toBeInTheDocument()
    expect(within(at(cards, 1)).queryByRole('button', { name: 'Supprimer' })).not.toBeInTheDocument()
    expect(document.body.textContent).not.toMatch(/https?:\/\/hooks/)
  })

  it('tells a non administrator it is not for them, without calling the notification API', async () => {
    server.role = 'Viewer'
    open()
    expect(await screen.findByText('Seuls les administrateurs gèrent les notifications.')).toBeInTheDocument()
    expect(calls.some((c) => c.url.startsWith('/api/v1/notifications'))).toBe(false)
  })

  it('creates a webhook channel: the URL is validated, sent once and never shown again', async () => {
    const user = open()
    await screen.findAllByTestId('channel')
    await user.click(screen.getByRole('button', { name: 'Ajouter un canal' }))
    const dialog = await screen.findByRole('dialog')
    await user.selectOptions(within(dialog).getByLabelText('Type'), 'webhook')
    await user.type(within(dialog).getByLabelText('Nom'), 'Supervision')
    await user.type(within(dialog).getByLabelText('URL du webhook'), 'ftp://nope')
    await user.click(within(dialog).getByRole('button', { name: 'Enregistrer' }))
    expect(
      await within(dialog).findByText('Saisissez une adresse http ou https complète.'),
    ).toBeInTheDocument()
    expect(writes()).toHaveLength(0)

    await user.clear(within(dialog).getByLabelText('URL du webhook'))
    await user.type(within(dialog).getByLabelText('URL du webhook'), 'https://hooks.example.org/secret-path')
    await user.click(within(dialog).getByRole('button', { name: 'Enregistrer' }))
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(writes()).toEqual([
      expect.objectContaining({
        method: 'POST',
        body: {
          type: 'webhook',
          name: 'Supervision',
          enabled: true,
          url: 'https://hooks.example.org/secret-path',
        },
      }),
    ])
    expect(await screen.findByText('Supervision')).toBeInTheDocument()
    expect(document.body.textContent).not.toContain('secret-path')
  })

  it('edits a channel without resending its stored URL', async () => {
    const user = open()
    const card = at(await screen.findAllByTestId('channel'), 0)
    await user.click(within(card).getByRole('button', { name: 'Modifier' }))
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByLabelText('URL du webhook')).toHaveValue('')
    expect(within(dialog).getByText(/Adresse enregistrée sur hooks.example.org/)).toBeInTheDocument()
    await user.clear(within(dialog).getByLabelText('Nom'))
    await user.type(within(dialog).getByLabelText('Nom'), 'Équipe infra')
    await user.click(within(dialog).getByRole('button', { name: 'Enregistrer' }))
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(writes()[0]).toMatchObject({
      method: 'PUT',
      body: { type: 'webhook', name: 'Équipe infra', enabled: true },
    })
    expect(writes()[0]?.body).not.toHaveProperty('url')
  })

  it('validates a Telegram channel and an e-mail channel', async () => {
    const user = open()
    await screen.findAllByTestId('channel')
    await user.click(screen.getByRole('button', { name: 'Ajouter un canal' }))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText('Nom'), 'Astreinte')
    await user.type(within(dialog).getByLabelText('Destinataires'), 'pas-une-adresse')
    await user.click(within(dialog).getByRole('button', { name: 'Enregistrer' }))
    expect(await within(dialog).findByText(/au plus 10 adresses e-mail valides/)).toBeInTheDocument()

    await user.selectOptions(within(dialog).getByLabelText('Type'), 'telegram')
    await user.click(within(dialog).getByRole('button', { name: 'Enregistrer' }))
    expect(await within(dialog).findByText(/Un identifiant numérique/)).toBeInTheDocument()
    expect(within(dialog).getByText(/Jeton de bot Telegram attendu/)).toBeInTheDocument()
    expect(writes()).toHaveLength(0)
  })

  it('sends a test and words the failure from its code', async () => {
    const user = open()
    const card = at(await screen.findAllByTestId('channel'), 0)
    await user.click(within(card).getByRole('button', { name: 'Envoyer un test' }))
    expect(await within(card).findByText('Message de test envoyé.')).toBeInTheDocument()

    server.testFailure = { status: 502, code: 'send_failed', message: 'http_503' }
    await user.click(within(card).getByRole('button', { name: 'Envoyer un test' }))
    expect(await within(card).findByText('Le service a refusé le message (HTTP 503).')).toBeInTheDocument()

    server.testFailure = { status: 409, code: 'private_network_blocked' }
    await user.click(within(card).getByRole('button', { name: 'Envoyer un test' }))
    expect(await within(card).findByText(/réseaux privés sont bloqués/)).toBeInTheDocument()
  })

  it('refuses to delete a channel used by a rule, and deletes an unused one', async () => {
    server.channels = [channel('c1', { name: 'Utilisé' }), channel('c2', { name: 'Libre' })]
    server.rules = [rule('r1', 'c1')]
    const user = open()
    const cards = await screen.findAllByTestId('channel')
    await user.click(within(at(cards, 0)).getByRole('button', { name: 'Supprimer' }))
    let dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: 'Supprimer' }))
    expect(await within(dialog).findByText(/utilisé par une règle/)).toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: 'Annuler' }))

    await user.click(
      within(at(await screen.findAllByTestId('channel'), 1)).getByRole('button', { name: 'Supprimer' }),
    )
    dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: 'Supprimer' }))
    await waitFor(() => {
      expect(screen.queryByText('Libre')).not.toBeInTheDocument()
    })
  })

  describe('rules', () => {
    async function openRules() {
      const user = open()
      await user.click(await screen.findByRole('tab', { name: 'Règles' }))
      return user
    }

    it('lists the rules, with the rules of a job read-only', async () => {
      server.rules = [
        rule('r1', 'c1', { name: 'Échecs', filter: { agentIds: ['a1'], groupIds: [], jobIds: [] } }),
        rule('r2', 'c1', {
          name: 'Alerte Documents',
          ownerJobId: 'j1',
          filter: { agentIds: [], groupIds: [], jobIds: ['j1'] },
        }),
        rule('r3', 'c1', { name: 'Hors ligne', event: 'agentOffline', threshold: 20, enabled: false }),
      ]
      await openRules()
      const items = await screen.findAllByTestId('rule')
      expect(items).toHaveLength(3)
      expect(within(at(items, 0)).getByText(/Surveille : web-01/)).toBeInTheDocument()
      expect(within(at(items, 1)).getByText('Alerte du job')).toBeInTheDocument()
      expect(within(at(items, 1)).queryByRole('button', { name: 'Modifier' })).not.toBeInTheDocument()
      expect(within(at(items, 1)).getByRole('link', { name: 'Voir Documents' })).toHaveAttribute(
        'href',
        '/jobs/j1',
      )
      expect(within(at(items, 2)).getByText('Désactivée')).toBeInTheDocument()
      expect(within(at(items, 2)).getByText(/après 20 min/)).toBeInTheDocument()
    })

    it('creates a rule with a threshold, a filter and the anti-burst settings', async () => {
      const user = await openRules()
      await user.click(await screen.findByRole('button', { name: 'Ajouter une règle' }))
      const dialog = await screen.findByRole('dialog')
      await user.type(within(dialog).getByLabelText('Nom'), 'Machines coupées')
      await user.selectOptions(within(dialog).getByLabelText('Événement'), 'agentOffline')
      await user.type(within(dialog).getByLabelText('Hors ligne depuis (minutes)'), '2')
      await user.click(within(dialog).getByRole('button', { name: 'Enregistrer' }))
      expect(await within(dialog).findByText('Saisissez un entier entre 5 et 10080.')).toBeInTheDocument()
      expect(writes()).toHaveLength(0)

      await user.clear(within(dialog).getByLabelText('Hors ligne depuis (minutes)'))
      await user.type(within(dialog).getByLabelText('Hors ligne depuis (minutes)'), '30')
      await user.click(within(dialog).getByRole('checkbox', { name: 'web-01' }))
      await user.clear(within(dialog).getByLabelText(/Délai minimal/))
      await user.type(within(dialog).getByLabelText(/Délai minimal/), '60')
      await user.clear(within(dialog).getByLabelText(/Regroupement/))
      await user.type(within(dialog).getByLabelText(/Regroupement/), '120')
      await user.click(within(dialog).getByRole('button', { name: 'Enregistrer' }))
      await waitFor(() => {
        expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
      })
      expect(writes()).toEqual([
        expect.objectContaining({
          method: 'POST',
          url: '/api/v1/notifications/rules',
          body: {
            name: 'Machines coupées',
            event: 'agentOffline',
            channelId: 'c1',
            enabled: true,
            filter: { agentIds: ['a1'], groupIds: [], jobIds: [] },
            cooldownMinutes: 60,
            groupSeconds: 120,
            notifyRecovery: true,
            threshold: 30,
          },
        }),
      ])
      expect(await screen.findByText('Machines coupées')).toBeInTheDocument()
    })

    it('restricts a rule on a monitor to a run outcome and exactly one job', async () => {
      server.channels = [channel('m1', { name: 'Kuma', type: 'uptimeKuma' })]
      const user = await openRules()
      await user.click(await screen.findByRole('button', { name: 'Ajouter une règle' }))
      const dialog = await screen.findByRole('dialog')
      const events = within(dialog).getByLabelText('Événement')
      expect([...within(events).getAllByRole('option')].map((o) => o.textContent)).toEqual([
        'Sauvegarde réussie',
        'Sauvegarde en échec',
      ])
      expect(within(dialog).queryByLabelText(/Délai minimal/)).not.toBeInTheDocument()
      expect(within(dialog).queryByText('Prévenir du retour à la normale')).not.toBeInTheDocument()
      await user.type(within(dialog).getByLabelText('Nom'), 'Ping Documents')
      await user.click(within(dialog).getByRole('button', { name: 'Enregistrer' }))
      expect(await within(dialog).findByText('Choisissez exactement un job.')).toBeInTheDocument()

      await user.selectOptions(within(dialog).getByLabelText('Job'), 'j1')
      await user.click(within(dialog).getByRole('button', { name: 'Enregistrer' }))
      await waitFor(() => {
        expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
      })
      expect(writes()[0]?.body).toMatchObject({
        event: 'runFailed',
        channelId: 'm1',
        filter: { agentIds: [], groupIds: [], jobIds: ['j1'] },
        cooldownMinutes: 0,
        groupSeconds: 0,
        notifyRecovery: false,
      })
    })

    it('deletes a rule after confirmation', async () => {
      server.rules = [rule('r1', 'c1', { name: 'À retirer' })]
      const user = await openRules()
      await user.click(
        within(at(await screen.findAllByTestId('rule'), 0)).getByRole('button', { name: 'Supprimer' }),
      )
      const dialog = await screen.findByRole('dialog')
      expect(within(dialog).getByText(/Supprimer la règle « À retirer »/)).toBeInTheDocument()
      await user.click(within(dialog).getByRole('button', { name: 'Supprimer' }))
      await waitFor(() => {
        expect(screen.queryByText('À retirer')).not.toBeInTheDocument()
      })
      expect(writes()[0]).toMatchObject({ method: 'DELETE', url: '/api/v1/notifications/rules/r1' })
    })
  })

  describe('send log', () => {
    it('shows the messages with their status and the short error code', async () => {
      server.deliveries = [
        delivery('d1', { status: 'sent' }),
        delivery('d2', {
          status: 'failed',
          attempts: 5,
          lastError: 'http_503',
          event: 'agentOffline',
          subjects: ['web-01'],
        }),
        delivery('d3', { status: 'pending', attempts: 0, sentAt: null }),
      ]
      const user = open()
      await user.click(await screen.findByRole('tab', { name: 'Journal d’envoi' }))
      const rows = await screen.findAllByTestId('delivery')
      expect(rows).toHaveLength(3)
      expect(within(at(rows, 0)).getByText('Envoyé')).toBeInTheDocument()
      expect(within(at(rows, 1)).getByText('Échec')).toBeInTheDocument()
      expect(within(at(rows, 1)).getByText('http_503')).toBeInTheDocument()
      expect(within(at(rows, 1)).getByText('Agent hors ligne')).toBeInTheDocument()
      expect(within(at(rows, 2)).getByText('En attente')).toBeInTheDocument()
    })

    it('says when nothing was sent and asks for more when the page is full', async () => {
      const user = open()
      await user.click(await screen.findByRole('tab', { name: 'Journal d’envoi' }))
      expect(await screen.findByText('Aucun message pour le moment.')).toBeInTheDocument()

      server.deliveries = Array.from({ length: 60 }, (_, i) => delivery(`d${String(i)}`))
      await user.click(screen.getByRole('button', { name: 'Actualiser' }))
      expect(await screen.findAllByTestId('delivery')).toHaveLength(50)
      await user.click(screen.getByRole('button', { name: 'Afficher plus' }))
      await waitFor(() => {
        expect(screen.getAllByTestId('delivery')).toHaveLength(60)
      })
    })
  })

  it('is available in English', async () => {
    // A saved choice of language wins over the brand's default language.
    window.localStorage.setItem('bh-locale', 'en')
    await i18n.changeLanguage('en')
    open()
    expect(await screen.findByRole('heading', { name: 'Notifications', level: 1 })).toBeInTheDocument()
    expect(screen.getByRole('tab', { name: 'Send log' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Add a channel' })).toBeInTheDocument()
  })
})
