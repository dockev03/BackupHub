import { QueryClient } from '@tanstack/react-query'
import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n, { changeLocale } from '@/i18n'
import {
  destination,
  detail,
  installAgentsApi,
  newServer,
  summary,
  type FakeAgentsServer,
} from '@/test/agentsServer'
import type { DestinationStorage } from '@/destinations/destinationsApi'
import { FakeEventSource } from '@/test/fakeEventSource'
import { renderApp, type RecordedCall } from '@/test/renderApp'

const web = summary('a1', 'web-01')
const db = summary('a2', 'db-01', { presence: 'Offline' })

function seeded(overrides: Partial<FakeAgentsServer> = {}): FakeAgentsServer {
  return newServer({
    agents: [detail(web), detail(db)],
    destinations: [
      destination('d1', 'Drive principal'),
      destination('d2', 'Drive secours', { status: 'Pending', hasToken: false, tokenExpiresAt: null }),
    ],
    ...overrides,
  })
}

const where = () => screen.getByTestId('where').textContent
const callsTo = (calls: RecordedCall[], method: string, url: string) =>
  calls.filter((c) => c.method === method && c.url === url)

const rcloneOutput = `Paste the following into your remote machine --->
{"access_token":"ya29.x","token_type":"Bearer","refresh_token":"1//r","expiry":"2026-12-10T11:00:00Z"}
<---End paste`

const GiB = 1024 ** 3

/** A 15 Go account at 14 Go, 5 Go of which are the backups of web-01. */
function measured(overrides: Partial<DestinationStorage> = {}): DestinationStorage {
  return {
    destinationId: 'd1',
    name: 'Drive principal',
    storedBytes: 5 * GiB,
    quotaTotalBytes: 15 * GiB,
    quotaUsedBytes: 14 * GiB,
    quotaFreeBytes: GiB,
    quotaTrashedBytes: 0,
    usedPercent: 93.33,
    warning: true,
    collectedAt: new Date(Date.now() - 2 * 3600_000).toISOString(),
    repositories: [
      {
        repositoryId: 'r1',
        agentId: 'a1',
        path: 'BackupHub/a1',
        collectedAt: new Date(Date.now() - 2 * 3600_000).toISOString(),
        storedBytes: 5 * GiB,
        uncompressedBytes: 8 * GiB,
        snapshotCount: 12,
      },
    ],
    trend: [
      { day: '2026-12-09', storedBytes: 4 * GiB, quotaUsedBytes: 13 * GiB },
      { day: '2026-12-10', storedBytes: 5 * GiB, quotaUsedBytes: 14 * GiB },
    ],
    ...overrides,
  }
}

const storageOf = (destinations: DestinationStorage[]) => ({
  warningPercent: 85,
  trendDays: 30,
  destinations,
})

describe('Destinations page', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    FakeEventSource.instances = []
    vi.stubGlobal('EventSource', FakeEventSource)
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  describe('list', () => {
    it('shows each destination with its status, folder and actions for an administrator', async () => {
      installAgentsApi(seeded())
      renderApp('/destinations')

      const cards = await screen.findAllByTestId('destination-card')
      expect(cards).toHaveLength(2)
      const main = within(cards[0] ?? document.body)
      expect(main.getByRole('heading', { name: 'Drive principal' })).toBeInTheDocument()
      expect(main.getByText('Connectée')).toBeInTheDocument()
      expect(main.getByText('BackupHub')).toBeInTheDocument()
      expect(main.getByRole('button', { name: 'Tester la destination Drive principal' })).toBeInTheDocument()
      expect(main.getByRole('button', { name: /Ré-autoriser|Autoriser ou ré-autoriser/ })).toBeInTheDocument()

      // A destination without token cannot be tested: it is offered an authorization instead.
      const pending = within(cards[1] ?? document.body)
      expect(pending.getByText('À autoriser')).toBeInTheDocument()
      expect(pending.queryByRole('button', { name: /^Tester/ })).not.toBeInTheDocument()
      expect(pending.getByRole('button', { name: /Autoriser ou ré-autoriser/ })).toHaveTextContent(
        'Autoriser',
      )
    })

    it('is read only for a viewer', async () => {
      installAgentsApi(seeded({ role: 'Viewer' }))
      renderApp('/destinations')
      await screen.findAllByTestId('destination-card')
      expect(screen.queryByRole('button', { name: 'Nouvelle destination' })).not.toBeInTheDocument()
      expect(screen.queryByRole('button', { name: /Supprimer/ })).not.toBeInTheDocument()
      expect(screen.queryByRole('button', { name: /Tester/ })).not.toBeInTheDocument()
    })

    it('invites an administrator to add a first destination', async () => {
      installAgentsApi(seeded({ destinations: [] }))
      renderApp('/destinations')
      expect(await screen.findByText(/Aucune destination pour l’instant/)).toBeInTheDocument()
      expect(screen.getAllByRole('button', { name: 'Nouvelle destination' })).toHaveLength(2)
    })

    it('says so when the list cannot be loaded', async () => {
      installAgentsApi(seeded({ failDestinations: true }))
      renderApp('/destinations')
      // The page shows its own text, not the server's.
      expect(await screen.findByRole('alert')).toHaveTextContent('Impossible de charger les destinations.')
    })
  })

  describe('creation', () => {
    async function fillClient(user: ReturnType<typeof userEvent.setup>, name = 'Nouveau Drive') {
      await user.type(await screen.findByLabelText('Nom'), name)
      await user.type(screen.getByLabelText('ID client OAuth'), 'my-id.apps.googleusercontent.com')
      await user.type(screen.getByLabelText('Secret client OAuth'), 'GOCSPX-secret')
    }

    it('creates the destination, then goes to Google with the integrated flow when it is available', async () => {
      const assign = vi.fn()
      vi.stubGlobal('location', { href: window.location.href, assign })
      const calls = installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/destinations')

      await user.click(
        (await screen.findAllByRole('button', { name: 'Nouvelle destination' }))[0] ?? document.body,
      )
      // The redirect URI to register in the Google client is given up front.
      expect(await screen.findByTestId('redirect-uri')).toHaveTextContent(
        'https://backup.example.org/api/v1/destinations/oauth/callback',
      )
      await fillClient(user)
      await user.click(screen.getByRole('button', { name: 'Continuer' }))

      expect(callsTo(calls, 'POST', '/api/v1/destinations')[0]?.body).toEqual({
        name: 'Nouveau Drive',
        rootFolder: 'BackupHub',
        clientId: 'my-id.apps.googleusercontent.com',
        clientSecret: 'GOCSPX-secret',
      })
      await user.click(await screen.findByRole('button', { name: 'Autoriser avec Google' }))
      await waitFor(() => {
        expect(assign).toHaveBeenCalledWith('https://accounts.google.test/o/oauth2/v2/auth?state=abc')
      })
      expect(callsTo(calls, 'POST', '/api/v1/destinations/dest-3/oauth/start')).toHaveLength(1)
    })

    it.each([
      ['public_url_missing', 'adresse publique du serveur n’est pas configurée'],
      ['not_https', 'doit être en HTTPS'],
      ['host_is_ip', 'refuse une adresse IP'],
    ])(
      'falls back to rclone authorize by default when the flow is unavailable (%s)',
      async (reason, text) => {
        const calls = installAgentsApi(
          seeded({ oauth: { available: false, reason, redirectUri: null, scope: 'drive.file' } }),
        )
        const user = userEvent.setup()
        renderApp('/destinations')

        await user.click(
          (await screen.findAllByRole('button', { name: 'Nouvelle destination' }))[0] ?? document.body,
        )
        expect(screen.queryByTestId('redirect-uri')).not.toBeInTheDocument()
        await fillClient(user)
        await user.click(screen.getByRole('button', { name: 'Continuer' }))

        expect(await screen.findByText(new RegExp(text))).toBeInTheDocument()
        expect(screen.queryByRole('button', { name: 'Autoriser avec Google' })).not.toBeInTheDocument()
        // The command names the client but never carries its secret.
        const command = screen.getByTestId('authorize-command')
        expect(command).toHaveTextContent(
          'rclone authorize "drive" "my-id.apps.googleusercontent.com" "<client_secret>"',
        )
        expect(command).not.toHaveTextContent('GOCSPX-secret')

        await user.click(screen.getByLabelText('Résultat de rclone authorize'))
        await user.paste(rcloneOutput)
        await user.click(screen.getByRole('button', { name: 'Enregistrer le token' }))

        const put = callsTo(calls, 'PUT', '/api/v1/destinations/dest-3/token')[0]
        expect(put?.body).toEqual({ token: rcloneOutput })
        // Connected: the dialog closes and the list shows the destination as connected.
        await waitFor(() => {
          expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
        })
        const card = (await screen.findAllByTestId('destination-card')).find((c) =>
          c.textContent.includes('Nouveau Drive'),
        )
        expect(within(card ?? document.body).getByText('Connectée')).toBeInTheDocument()
      },
    )

    it('lets the administrator switch between the two methods when both are possible', async () => {
      installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/destinations')
      await user.click(
        (await screen.findAllByRole('button', { name: 'Nouvelle destination' }))[0] ?? document.body,
      )
      await fillClient(user)
      await user.click(screen.getByRole('button', { name: 'Continuer' }))

      await user.click(
        await screen.findByRole('button', { name: 'Utiliser plutôt la méthode rclone authorize' }),
      )
      expect(screen.getByTestId('authorize-command')).toBeInTheDocument()
      await user.click(screen.getByRole('button', { name: 'Utiliser plutôt la redirection vers Google' }))
      expect(screen.getByRole('button', { name: 'Autoriser avec Google' })).toBeInTheDocument()
    })

    it('refuses a pasted text that is not a token, with its own message', async () => {
      installAgentsApi(
        seeded({ oauth: { available: false, reason: 'host_is_ip', redirectUri: null, scope: 'drive.file' } }),
      )
      const user = userEvent.setup()
      renderApp('/destinations')
      await user.click(
        await screen.findByRole('button', { name: /Autoriser ou ré-autoriser la destination Drive secours/ }),
      )
      await user.click(await screen.findByLabelText('Résultat de rclone authorize'))
      await user.paste('this is not a token')
      await user.click(screen.getByRole('button', { name: 'Enregistrer le token' }))

      const alert = await screen.findByRole('alert')
      expect(alert).toHaveTextContent('Ce texte n’est pas un token rclone valide')
      // The server's English text is not shown.
      expect(alert).not.toHaveTextContent('refresh_token.')
    })

    it('checks the form before calling the server', async () => {
      const calls = installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/destinations')
      await user.click(
        (await screen.findAllByRole('button', { name: 'Nouvelle destination' }))[0] ?? document.body,
      )
      await user.type(await screen.findByLabelText('ID client OAuth'), 'has space')
      await user.click(screen.getByRole('button', { name: 'Continuer' }))

      expect(screen.getAllByRole('alert').length).toBeGreaterThanOrEqual(3)
      expect(callsTo(calls, 'POST', '/api/v1/destinations')).toHaveLength(0)
    })

    it('reports a name already taken on the name field', async () => {
      installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/destinations')
      await user.click(
        (await screen.findAllByRole('button', { name: 'Nouvelle destination' }))[0] ?? document.body,
      )
      await fillClient(user, 'drive PRINCIPAL')
      await user.click(screen.getByRole('button', { name: 'Continuer' }))
      expect(await screen.findByText('Une destination porte déjà ce nom.')).toBeInTheDocument()
    })

    it('keeps a destination created but not authorized when the administrator chooses to do it later', async () => {
      installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/destinations')
      await user.click(
        (await screen.findAllByRole('button', { name: 'Nouvelle destination' }))[0] ?? document.body,
      )
      await fillClient(user)
      await user.click(screen.getByRole('button', { name: 'Continuer' }))
      await user.click(await screen.findByRole('button', { name: 'Autoriser plus tard' }))

      const card = (await screen.findAllByTestId('destination-card')).find((c) =>
        c.textContent.includes('Nouveau Drive'),
      )
      expect(within(card ?? document.body).getByText('À autoriser')).toBeInTheDocument()
    })
  })

  describe('re-authorization, rename and deletion', () => {
    it('re-authorizes a connected destination through the same flow', async () => {
      const assign = vi.fn()
      vi.stubGlobal('location', { href: window.location.href, assign })
      const calls = installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/destinations')
      await user.click(
        await screen.findByRole('button', {
          name: 'Autoriser ou ré-autoriser la destination Drive principal',
        }),
      )
      await user.click(await screen.findByRole('button', { name: 'Autoriser avec Google' }))
      await waitFor(() => {
        expect(assign).toHaveBeenCalledTimes(1)
      })
      expect(callsTo(calls, 'POST', '/api/v1/destinations/d1/oauth/start')).toHaveLength(1)
    })

    it('renames a destination and changes its folder', async () => {
      const calls = installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/destinations')
      await user.click(await screen.findByRole('button', { name: 'Renommer la destination Drive principal' }))
      const name = await screen.findByLabelText('Nom')
      await user.clear(name)
      await user.type(name, 'Drive de production')
      const folder = screen.getByLabelText('Dossier racine')
      await user.clear(folder)
      await user.type(folder, 'Prod')
      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))

      expect(callsTo(calls, 'PATCH', '/api/v1/destinations/d1')[0]?.body).toEqual({
        name: 'Drive de production',
        rootFolder: 'Prod',
      })
      expect(await screen.findByRole('heading', { name: 'Drive de production' })).toBeInTheDocument()
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })

    it('reports a rename to a name already taken', async () => {
      installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/destinations')
      await user.click(await screen.findByRole('button', { name: 'Renommer la destination Drive principal' }))
      const name = await screen.findByLabelText('Nom')
      await user.clear(name)
      await user.type(name, 'drive secours')
      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      expect(await screen.findByText('Une destination porte déjà ce nom.')).toBeInTheDocument()
      expect(screen.getByRole('dialog')).toBeInTheDocument()
    })

    it('deletes only after a confirmation and the current code', async () => {
      const calls = installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/destinations')
      const deletions = () => callsTo(calls, 'POST', '/api/v1/destinations/d2/delete')
      await user.click(await screen.findByRole('button', { name: 'Supprimer la destination Drive secours' }))
      const dialog = await screen.findByRole('dialog')
      expect(deletions()).toHaveLength(0)

      await user.click(within(dialog).getByRole('button', { name: 'Annuler' }))
      expect(deletions()).toHaveLength(0)

      await user.click(screen.getByRole('button', { name: 'Supprimer la destination Drive secours' }))
      const confirm = within(await screen.findByRole('dialog'))
      // No code: nothing is sent.
      await user.click(confirm.getByRole('button', { name: 'Supprimer' }))
      expect(confirm.getByText(/Saisissez le code à 6 chiffres/)).toBeInTheDocument()
      expect(deletions()).toHaveLength(0)

      // A wrong code is refused by the server and said so.
      await user.type(confirm.getByLabelText('Code de l’application d’authentification'), '000000')
      await user.click(confirm.getByRole('button', { name: 'Supprimer' }))
      expect(await confirm.findByText(/Code incorrect/)).toBeInTheDocument()

      await user.type(confirm.getByLabelText('Code de l’application d’authentification'), '123 456')
      await user.click(confirm.getByRole('button', { name: 'Supprimer' }))
      await waitFor(() => {
        expect(screen.queryByRole('heading', { name: 'Drive secours' })).not.toBeInTheDocument()
      })
      expect(deletions().at(-1)?.body).toEqual({ code: '123456' })
    })
  })

  describe('test', () => {
    const open = async (user: ReturnType<typeof userEvent.setup>) => {
      await user.click(await screen.findByRole('button', { name: 'Tester la destination Drive principal' }))
      return screen.findByRole('dialog')
    }

    it('offers the online agents only and runs the test on the chosen one', async () => {
      const calls = installAgentsApi(
        seeded({ agents: [detail(web), detail(db), detail(summary('a3', 'app-01'))] }),
      )
      const user = userEvent.setup()
      renderApp('/destinations')
      const dialog = within(await open(user))

      const select = await dialog.findByLabelText('Agent qui exécute le test')
      expect(
        within(select)
          .getAllByRole('option')
          .map((o) => o.textContent),
      ).toEqual(['web-01', 'app-01'])
      expect(callsTo(calls, 'GET', '/api/v1/agents?status=online')).toHaveLength(1)

      await user.selectOptions(select, 'app-01')
      await user.click(dialog.getByRole('button', { name: 'Lancer le test' }))

      const result = await dialog.findByTestId('test-result')
      expect(result).toHaveAttribute('data-code', 'ok')
      expect(result).toHaveTextContent('le test a réussi')
      expect(result).toHaveTextContent('1,2 s')
      expect(callsTo(calls, 'POST', '/api/v1/destinations/d1/test?agentId=a3')).toHaveLength(1)
      expect(dialog.getByRole('button', { name: 'Relancer le test' })).toBeInTheDocument()
    })

    it('shows what rclone said when the destination refuses the test', async () => {
      installAgentsApi(
        seeded({
          testAnswer: {
            status: 200,
            body: {
              succeeded: false,
              code: 'destination_error',
              message: 'couldn’t list: invalid_grant ***',
              durationMs: 800,
            },
          },
        }),
      )
      const user = userEvent.setup()
      renderApp('/destinations')
      const dialog = within(await open(user))
      await user.click(await dialog.findByRole('button', { name: 'Lancer le test' }))

      const result = await dialog.findByTestId('test-result')
      expect(result).toHaveAttribute('data-code', 'destination_error')
      expect(result).toHaveTextContent('La destination a refusé le test.')
      expect(dialog.getByTestId('test-detail')).toHaveTextContent('couldn’t list: invalid_grant ***')
    })

    it.each([
      ['agent_offline', 409, 'L’agent est hors ligne'],
      ['agent_busy', 503, 'L’agent est occupé'],
      ['agent_timeout', 504, 'n’a pas répondu à temps'],
      ['agent_error', 502, 'n’a pas pu exécuter le test'],
      ['agent_not_found', 404, 'Cet agent n’existe plus'],
      ['destination_not_connected', 409, 'pas encore de token'],
      ['destination_not_found', 404, 'Cette destination n’existe plus'],
    ])('explains the stable code %s in its own words', async (code, status, text) => {
      installAgentsApi(seeded({ testAnswer: { status, body: { title: `English title of ${code}`, code } } }))
      const user = userEvent.setup()
      renderApp('/destinations')
      const dialog = within(await open(user))
      await user.click(await dialog.findByRole('button', { name: 'Lancer le test' }))

      const result = await dialog.findByTestId('test-result')
      expect(result).toHaveAttribute('data-code', code)
      expect(result).toHaveTextContent(text)
      // The server's English title never reaches the screen.
      expect(result).not.toHaveTextContent('English title')
      expect(dialog.getByRole('button', { name: 'Relancer le test' })).toBeEnabled()
    })

    it('shows the agent’s own text for agent_error', async () => {
      installAgentsApi(
        seeded({
          testAnswer: {
            status: 502,
            body: {
              title: 'The agent could not run the test.',
              code: 'agent_error',
              message: 'rclone is not installed',
            },
          },
        }),
      )
      const user = userEvent.setup()
      renderApp('/destinations')
      const dialog = within(await open(user))
      await user.click(await dialog.findByRole('button', { name: 'Lancer le test' }))
      expect(await dialog.findByTestId('test-detail')).toHaveTextContent('rclone is not installed')
    })

    it('cannot start without an online agent', async () => {
      installAgentsApi(seeded({ agents: [detail(db)] }))
      const user = userEvent.setup()
      renderApp('/destinations')
      const dialog = within(await open(user))
      expect(await dialog.findByText(/Aucun agent en ligne/)).toBeInTheDocument()
      expect(dialog.getByRole('button', { name: 'Lancer le test' })).toBeDisabled()
    })
  })

  describe('return from Google', () => {
    it('confirms an authorization and cleans the address', async () => {
      installAgentsApi(seeded())
      renderApp('/destinations?oauth=ok&id=d2')
      const banner = await screen.findByTestId('oauth-banner')
      expect(banner).toHaveAttribute('data-code', 'ok')
      expect(banner).toHaveTextContent('Drive secours est connectée')
      await waitFor(() => {
        expect(where()).toBe('/destinations')
      })
    })

    it.each([
      ['state_invalid', 'a expiré ou a déjà été utilisée'],
      ['denied', 'refusé l’accès'],
      ['exchange_failed', 'refusé d’échanger'],
      ['no_refresh_token', 'pas renvoyé de refresh token'],
      ['something_new', 'L’autorisation a échoué'],
    ])('explains the failure code %s', async (code, text) => {
      installAgentsApi(seeded())
      renderApp(`/destinations?oauth=${code}`)
      const banner = await screen.findByRole('alert')
      expect(banner).toHaveTextContent(text)
      expect(banner).toHaveAttribute('data-code', code === 'something_new' ? 'unknown' : code)
    })
  })

  it('is available in English', async () => {
    changeLocale('en')
    installAgentsApi(seeded())
    renderApp('/destinations')
    expect(await screen.findByRole('heading', { name: 'Destinations', level: 1 })).toBeInTheDocument()
    expect(await screen.findByRole('button', { name: 'New destination' })).toBeInTheDocument()
    expect(screen.getByText('Needs authorization')).toBeInTheDocument()
    changeLocale('fr')
  })
  describe('space (F13)', () => {
    it('shows what the backups take, the account use and quota, the warning and the trend', async () => {
      installAgentsApi(seeded({ storage: storageOf([measured()]) }))
      renderApp('/destinations')

      const panel = await screen.findByTestId('destination-storage')
      expect(within(panel).getByTestId('storage-backups')).toHaveTextContent('5 Go')
      expect(within(panel).getByTestId('storage-account')).toHaveTextContent('14 Go sur 15 Go')
      expect(within(panel).getByTestId('storage-percent')).toHaveTextContent('93 %')
      expect(within(panel).getByRole('alert')).toHaveTextContent('au-delà de 85 %')
      expect(within(panel).getByText(/Mesuré il y a 2 heures/)).toBeInTheDocument()
      expect(within(panel).getByTestId('storage-trend')).toBeInTheDocument()
      const repository = within(panel).getByTestId('storage-repository')
      expect(repository).toHaveTextContent('web-01')
      expect(repository).toHaveTextContent('BackupHub/a1')
      expect(repository).toHaveTextContent('5 Go stockés (8 Go avant compression), 12 instantanés')
    })

    it('shows no warning below the threshold and says when the quota is not reported', async () => {
      installAgentsApi(
        seeded({
          storage: storageOf([
            measured({
              quotaTotalBytes: null,
              quotaUsedBytes: null,
              quotaFreeBytes: null,
              quotaTrashedBytes: null,
              usedPercent: null,
              warning: false,
            }),
          ]),
        }),
      )
      renderApp('/destinations')

      const panel = await screen.findByTestId('destination-storage')
      expect(within(panel).getByTestId('storage-account')).toHaveTextContent('Quota non communiqué')
      expect(within(panel).queryByTestId('storage-percent')).not.toBeInTheDocument()
      expect(within(panel).queryByRole('alert')).not.toBeInTheDocument()
    })

    it('says when a repository was never measured', async () => {
      installAgentsApi(
        seeded({
          storage: storageOf([
            measured({
              storedBytes: 0,
              collectedAt: null,
              trend: [],
              repositories: [
                {
                  repositoryId: 'r1',
                  agentId: 'a1',
                  path: 'BackupHub/a1',
                  collectedAt: null,
                  storedBytes: null,
                  uncompressedBytes: null,
                  snapshotCount: null,
                },
              ],
            }),
          ]),
        }),
      )
      renderApp('/destinations')

      const panel = await screen.findByTestId('destination-storage')
      expect(within(panel).getAllByText('Pas encore mesuré.')).toHaveLength(2)
    })

    it('lets an administrator ask for a measure', async () => {
      const calls = installAgentsApi(seeded({ storage: storageOf([measured()]) }))
      renderApp('/destinations')
      const user = userEvent.setup()

      await user.click(await screen.findByRole('button', { name: 'Mesurer maintenant le dépôt de web-01' }))
      expect(await screen.findByText(/Mesure demandée/)).toBeInTheDocument()
      expect(callsTo(calls, 'POST', '/api/v1/repositories/r1/stats/refresh')).toHaveLength(1)
      expect(screen.getByRole('button', { name: 'Mesurer maintenant le dépôt de web-01' })).toBeDisabled()
    })

    it('explains why a measure is refused', async () => {
      installAgentsApi(seeded({ storage: storageOf([measured()]), refreshErrors: { r1: 'agent_offline' } }))
      renderApp('/destinations')
      const user = userEvent.setup()

      await user.click(await screen.findByRole('button', { name: 'Mesurer maintenant le dépôt de web-01' }))
      expect(await screen.findByText('L’agent est hors ligne.')).toBeInTheDocument()
    })

    it('offers no measure to a viewer', async () => {
      installAgentsApi(seeded({ role: 'Viewer', storage: storageOf([measured()]) }))
      renderApp('/destinations')

      await screen.findByTestId('destination-storage')
      expect(screen.queryByRole('button', { name: /Mesurer/ })).not.toBeInTheDocument()
    })
  })

  describe('repository password', () => {
    const password = 'S3cret-repository-password'
    const openName = 'Révéler le mot de passe du dépôt de web-01'
    const revealable = (overrides: Partial<FakeAgentsServer> = {}) =>
      seeded({ storage: storageOf([measured()]), repositoryPasswords: { r1: password }, ...overrides })
    const revealUrl = '/api/v1/repositories/r1/reveal'
    const stored = (storage: Storage) =>
      Array.from({ length: storage.length }, (_, i) => storage.getItem(storage.key(i) ?? ''))

    async function submitCode(user: ReturnType<typeof userEvent.setup>, code: string) {
      await user.click(await screen.findByRole('button', { name: openName }))
      const dialog = within(screen.getByRole('dialog', { name: openName }))
      if (code !== '')
        await user.type(dialog.getByLabelText('Code de l’application d’authentification'), code)
      await user.click(dialog.getByRole('button', { name: 'Révéler' }))
    }

    it('reveals it to an administrator against a code, and asks for a new code the next time', async () => {
      const calls = installAgentsApi(revealable())
      const user = userEvent.setup()
      renderApp('/destinations')

      await submitCode(user, '123 456')
      expect(await screen.findByTestId('repository-password')).toHaveTextContent(password)
      const shown = within(screen.getByRole('dialog', { name: 'Mot de passe du dépôt' }))
      expect(shown.getByText('BackupHub/a1')).toBeInTheDocument()
      expect(callsTo(calls, 'POST', revealUrl).map((c) => c.body)).toEqual([{ code: '123456' }])

      await user.click(shown.getByRole('button', { name: 'Je l’ai noté' }))
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
      expect(document.body).not.toHaveTextContent(password)
      const opener = screen.getByRole('button', { name: openName })
      expect(opener).toHaveFocus()

      await user.click(opener)
      expect(screen.queryByTestId('repository-password')).not.toBeInTheDocument()
      expect(screen.getByLabelText('Code de l’application d’authentification')).toHaveValue('')
      expect(callsTo(calls, 'POST', revealUrl)).toHaveLength(1)
    })

    it('keeps it out of the caches, the browser storage, the address and the console', async () => {
      const consoles = (['log', 'info', 'warn', 'error', 'debug'] as const).map((level) =>
        vi.spyOn(console, level).mockImplementation(() => undefined),
      )
      try {
        installAgentsApi(revealable())
        const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
        const user = userEvent.setup()
        renderApp('/destinations', client)
        await submitCode(user, '123456')
        expect(await screen.findByTestId('repository-password')).toHaveTextContent(password)

        // Already forgotten while the dialog still shows it.
        await waitFor(() => {
          expect(client.getMutationCache().getAll()).toHaveLength(0)
        })
        const queries = client.getQueryCache().getAll()
        expect(queries.length).toBeGreaterThan(0)
        expect(JSON.stringify(queries.map((q) => q.state))).not.toContain(password)
        expect(JSON.stringify([localStorage, sessionStorage].map(stored))).not.toContain(password)
        expect(where()).toBe('/destinations')
        expect(JSON.stringify(consoles.map((spy) => spy.mock.calls))).not.toContain(password)
      } finally {
        for (const spy of consoles) spy.mockRestore()
      }
    })

    it('sends nothing while the code is incomplete', async () => {
      const calls = installAgentsApi(revealable())
      const user = userEvent.setup()
      renderApp('/destinations')

      await submitCode(user, '123')
      expect(
        screen.getByText('Saisissez le code à 6 chiffres de votre application d’authentification.'),
      ).toBeInTheDocument()
      expect(callsTo(calls, 'POST', revealUrl)).toHaveLength(0)
    })

    it('refuses a wrong code, empties the field and accepts another try', async () => {
      installAgentsApi(revealable())
      const user = userEvent.setup()
      renderApp('/destinations')

      await submitCode(user, '000000')
      expect(await screen.findByText(/^Code incorrect/)).toBeInTheDocument()
      expect(screen.queryByTestId('repository-password')).not.toBeInTheDocument()
      const field = screen.getByLabelText('Code de l’application d’authentification')
      expect(field).toHaveValue('')

      await user.type(field, '123456')
      await user.click(screen.getByRole('button', { name: 'Révéler' }))
      expect(await screen.findByTestId('repository-password')).toHaveTextContent(password)
    })

    it.each([
      ['locked_out', 403, /le compte est verrouillé/],
      ['password_unreadable', 409, /ses clés de chiffrement ont été perdues/],
      ['something_else', 500, /n’a pas pu être révélé/],
    ])('explains the refusal %s in its own words', async (code, status, text) => {
      installAgentsApi(revealable({ revealError: { status, code } }))
      const user = userEvent.setup()
      renderApp('/destinations')

      await submitCode(user, '123456')
      const dialog = screen.getByRole('dialog', { name: openName })
      expect(await within(dialog).findByText(text)).toBeInTheDocument()
      expect(dialog).not.toHaveTextContent('English title')
    })

    it('is offered in English too', async () => {
      installAgentsApi(revealable())
      renderApp('/destinations')
      await screen.findByRole('button', { name: openName })
      act(() => {
        changeLocale('en')
      })

      expect(
        await screen.findByRole('button', { name: 'Reveal the password of the repository of web-01' }),
      ).toHaveTextContent('Reveal the password')
    })

    it('is not offered to a viewer', async () => {
      installAgentsApi(revealable({ role: 'Viewer' }))
      renderApp('/destinations')

      await screen.findByTestId('storage-repository')
      expect(screen.queryByRole('button', { name: /Révéler/ })).not.toBeInTheDocument()
    })
  })
})
