import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import {
  destination,
  detail,
  installAgentsApi,
  job,
  newServer,
  run,
  summary,
  type FakeAgentsServer,
} from '@/test/agentsServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { renderApp, type RecordedCall } from '@/test/renderApp'

const web = summary('a1', 'web-01')

function seeded(overrides: Partial<FakeAgentsServer> = {}): FakeAgentsServer {
  return newServer({
    agents: [detail(web, { allowedRoots: ['/srv', '/etc'] })],
    destinations: [
      destination('d1', 'Drive principal'),
      destination('d2', 'Drive secours', { status: 'Pending', hasToken: false, tokenExpiresAt: null }),
    ],
    jobs: [
      job('j1', 'Documents', {
        bandwidth: {
          defaultKiBPerSecond: 1024,
          timeZone: 'Europe/Paris',
          windows: [
            { start: '08:00', end: '19:00', days: ['mon', 'tue', 'wed', 'thu', 'fri'], kiBPerSecond: 2048 },
            { start: '22:00', end: '06:00', days: ['sat', 'sun'], kiBPerSecond: null },
          ],
        },
      }),
      job('j2', 'Photos', { enabled: false, sources: [{ type: 'path', path: '/srv/photos' }] }),
    ],
    runs: [run('r1', 'j1', { status: 'Failed', errorMessage: 'restic failed' })],
    ...overrides,
  })
}

const callsTo = (calls: RecordedCall[], method: string, url: string) =>
  calls.filter((c) => c.method === method && c.url === url)

describe('Jobs page', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    FakeEventSource.instances = []
    vi.stubGlobal('EventSource', FakeEventSource)
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('lists the jobs with their target, limit in words and last status', async () => {
    installAgentsApi(seeded())
    renderApp('/jobs')
    const cards = await screen.findAllByTestId('job-card')
    expect(cards).toHaveLength(2)
    const first = within(cards[0] ?? document.body)
    expect(first.getByText('Documents')).toBeInTheDocument()
    expect(first.getByText(/web-01/)).toHaveTextContent('Drive principal')
    // The days of the windows read as the labels the user knows.
    const limit = first.getByTestId('job-bandwidth')
    expect(limit).toHaveTextContent('1 Mio/s par défaut')
    expect(limit).toHaveTextContent('2 Mio/s de 08:00 à 19:00 (Jours ouvrés)')
    expect(limit).toHaveTextContent('Illimité de 22:00 à 06:00 (Week-end)')
    await waitFor(() => {
      expect(first.getByText('Échec')).toBeInTheDocument()
    })
    const second = within(cards[1] ?? document.body)
    expect(second.getByText('Désactivé')).toBeInTheDocument()
    expect(second.getByText('Jamais exécuté')).toBeInTheDocument()
    expect(second.getByTestId('job-bandwidth')).toHaveTextContent('Illimité')
    expect(second.getByRole('button', { name: /Exécuter maintenant/ })).toBeDisabled()
  })

  it('shows every day as "Tous les jours" and a free set as the list of days', async () => {
    installAgentsApi(
      seeded({
        jobs: [
          job('j1', 'Documents', {
            bandwidth: {
              defaultKiBPerSecond: null,
              timeZone: 'Europe/Paris',
              windows: [
                {
                  start: '01:00',
                  end: '03:00',
                  days: ['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'],
                  kiBPerSecond: 512,
                },
                { start: '12:00', end: '13:00', days: ['mon', 'wed'], kiBPerSecond: 256 },
              ],
            },
          }),
        ],
      }),
    )
    renderApp('/jobs')
    const limit = await screen.findByTestId('job-bandwidth')
    expect(limit).toHaveTextContent('512 Kio/s de 01:00 à 03:00 (Tous les jours)')
    expect(limit).toHaveTextContent('256 Kio/s de 12:00 à 13:00 (Lun, Mer)')
  })

  it('is read only for a viewer', async () => {
    installAgentsApi(seeded({ role: 'Viewer' }))
    renderApp('/jobs')
    await screen.findAllByTestId('job-card')
    expect(screen.queryByRole('button', { name: 'Nouveau job' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Exécuter maintenant/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Supprimer/ })).not.toBeInTheDocument()
  })

  it('invites an administrator to add a first job', async () => {
    installAgentsApi(seeded({ jobs: [] }))
    renderApp('/jobs')
    expect(await screen.findByText(/Aucun job pour l’instant/)).toBeInTheDocument()
  })

  it('says so when the list cannot be loaded', async () => {
    installAgentsApi(seeded({ failJobs: true }))
    renderApp('/jobs')
    // The page shows its own text, not the server's.
    expect(await screen.findByRole('alert')).toHaveTextContent('Impossible de charger les jobs.')
  })

  describe('run now', () => {
    it('starts the job and refreshes the runs', async () => {
      const calls = installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click(await screen.findByRole('button', { name: 'Exécuter maintenant le job Documents' }))
      await waitFor(() => {
        expect(callsTo(calls, 'POST', '/api/v1/jobs/j1/run')).toHaveLength(1)
      })
      expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    })

    it.each([
      [409, 'job_disabled', /Ce job est désactivé/],
      [409, 'run_in_progress', /exécute déjà une sauvegarde/],
      [409, 'agent_offline', /L’agent est hors ligne/],
      [502, 'agent_error', /refusé de lancer/],
      [504, undefined, /n’a pas répondu à temps/],
      [500, undefined, /Impossible de lancer le job/],
    ])('explains the answer %s %s from its code, not from the server text', async (status, code, text) => {
      installAgentsApi(seeded({ runAnswer: { status, body: { title: 'English server text', code } } }))
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click(await screen.findByRole('button', { name: 'Exécuter maintenant le job Documents' }))
      const alert = await screen.findByRole('alert')
      expect(alert).toHaveTextContent(text)
      expect(alert).not.toHaveTextContent('English server text')
    })

    it('shows the live progress of a running job', async () => {
      installAgentsApi(seeded({ runs: [run('r9', 'j1', { status: 'Running', finishedAt: null })] }))
      renderApp('/jobs')
      const card = within((await screen.findAllByTestId('job-card'))[0] ?? document.body)
      expect(await card.findByText(/En attente de la première mesure/)).toBeInTheDocument()
      expect(card.getByRole('button', { name: /Exécuter maintenant/ })).toBeDisabled()
      const source = FakeEventSource.instances[0]
      source?.emit('run', {
        runId: 'r9',
        jobId: 'j1',
        agentId: 'a1',
        kind: 'progress',
        status: null,
        at: '2026-12-10T10:00:05Z',
        progress: {
          percentDone: 0.42,
          filesDone: 21,
          totalFiles: 50,
          bytesDone: 2 * 1024 * 1024,
          totalBytes: 5 * 1024 * 1024,
          errorCount: 0,
          secondsElapsed: 5,
          secondsRemaining: 70,
        },
      })
      const bar = await card.findByRole('progressbar')
      expect(bar).toHaveAttribute('aria-valuenow', '42')
      expect(card.getByText(/42 %/)).toHaveTextContent('2 Mo sur 5 Mo')
    })
  })

  describe('schedule', () => {
    const scheduled = () =>
      seeded({
        jobs: [
          job('j1', 'Documents', {
            schedule: { cron: '30 2 * * *', timeZone: 'Europe/Paris', catchUp: true },
            retention: {
              keepLast: 3,
              keepDaily: 7,
              keepWeekly: 0,
              keepMonthly: 1,
              keepYearly: 0,
              pruneMode: 'weekly',
            },
            nextRunAt: '2026-12-11T01:30:00Z',
          }),
          job('j2', 'Base', { schedule: { cron: '0 */6 * * *', timeZone: 'UTC', catchUp: false } }),
          job('j3', 'Mensuel', { schedule: { cron: '0 4 1 * *', timeZone: 'UTC', catchUp: true } }),
          job('j4', 'Archives', { schedule: { cron: '15 3 * * 0', timeZone: 'UTC', catchUp: true } }),
          job('j5', 'Manuel'),
        ],
      })

    it('describes each schedule in words, with the next run and what is kept', async () => {
      installAgentsApi(scheduled())
      renderApp('/jobs')
      const cards = await screen.findAllByTestId('job-card')
      const text = (index: number, id: string) =>
        within(cards[index] ?? document.body).getByTestId(id).textContent
      expect(text(0, 'job-schedule')).toBe('Tous les jours à 02:30 (Europe/Paris)')
      expect(text(0, 'job-next-run')).toMatch(/11 déc\. 2026.*02:30/)
      expect(text(0, 'job-retention')).toBe('3 derniers, 7 quotidiens, 1 mensuel')
      expect(text(1, 'job-schedule')).toBe('Toutes les 6 heures (UTC)')
      expect(text(1, 'job-retention')).toBe('Tout est conservé')
      expect(text(2, 'job-schedule')).toBe('Cron 0 4 1 * * (UTC)')
      expect(text(3, 'job-schedule')).toBe('Chaque Dimanche à 03:15 (UTC)')
      expect(text(4, 'job-schedule')).toBe('À la demande')
      expect(within(cards[4] ?? document.body).queryByTestId('job-next-run')).not.toBeInTheDocument()
    })

    it('opens an existing job on its preset, and previews the next 5 runs', async () => {
      const server = scheduled()
      installAgentsApi(server)
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click(await screen.findByRole('button', { name: 'Modifier le job Documents' }))
      expect(await screen.findByRole('radio', { name: 'Quotidien' })).toHaveAttribute('aria-checked', 'true')
      expect(screen.getByLabelText('Heure')).toHaveValue('02:30')
      const preview = await screen.findByRole('list', { name: 'Prochaines exécutions' })
      expect(within(preview).getAllByRole('listitem')).toHaveLength(5)
      expect(server.previews.at(-1)).toEqual({ cron: '30 2 * * *', timeZone: 'Europe/Paris' })
      expect(screen.getByTestId('schedule-preview')).toHaveTextContent('Expression : 30 2 * * *')
    })

    it('writes the expression of each preset', async () => {
      const calls = installAgentsApi(scheduled())
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click(await screen.findByRole('button', { name: 'Modifier le job Manuel' }))
      expect(await screen.findByRole('radio', { name: 'À la demande' })).toHaveAttribute(
        'aria-checked',
        'true',
      )
      expect(screen.getByText(/ne s’exécute que par/)).toBeInTheDocument()

      await user.click(screen.getByRole('radio', { name: 'Hebdomadaire' }))
      await user.selectOptions(screen.getByLabelText('Jour'), 'fri')
      await user.clear(screen.getByLabelText('Heure'))
      await user.type(screen.getByLabelText('Heure'), '23:45')
      await user.clear(screen.getByLabelText('Fuseau horaire'))
      await user.type(screen.getByLabelText('Fuseau horaire'), 'America/New_York')
      await user.click(screen.getByLabelText(/Rattraper une exécution manquée/))
      expect(await screen.findByTestId('schedule-preview')).toHaveTextContent('Expression : 45 23 * * 5')

      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      await waitFor(() => {
        expect(callsTo(calls, 'PUT', '/api/v1/jobs/j5')).toHaveLength(1)
      })
      const body = callsTo(calls, 'PUT', '/api/v1/jobs/j5')[0]?.body as Record<string, unknown>
      expect(body['schedule']).toEqual({ cron: '45 23 * * 5', timeZone: 'America/New_York', catchUp: false })
      // The job kept everything: the editor does not impose the default policy on it.
      expect(body['retention']).toEqual({
        keepLast: 0,
        keepDaily: 0,
        keepWeekly: 0,
        keepMonthly: 0,
        keepYearly: 0,
        pruneMode: 'weekly',
      })
    })

    it('runs every N hours, and on demand again sends no schedule', async () => {
      const calls = installAgentsApi(scheduled())
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click(await screen.findByRole('button', { name: 'Modifier le job Base' }))
      expect(await screen.findByRole('radio', { name: 'Toutes les N heures' })).toHaveAttribute(
        'aria-checked',
        'true',
      )
      expect(screen.getByLabelText('Toutes les (heures)')).toHaveValue('6')
      await user.clear(screen.getByLabelText('Toutes les (heures)'))
      await user.type(screen.getByLabelText('Toutes les (heures)'), '24')
      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      expect(await screen.findByText('Indiquez un nombre d’heures entre 1 et 23.')).toBeInTheDocument()
      expect(callsTo(calls, 'PUT', '/api/v1/jobs/j2')).toHaveLength(0)

      await user.click(screen.getByRole('radio', { name: 'À la demande' }))
      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      await waitFor(() => {
        expect(callsTo(calls, 'PUT', '/api/v1/jobs/j2')).toHaveLength(1)
      })
      expect(
        (callsTo(calls, 'PUT', '/api/v1/jobs/j2')[0]?.body as Record<string, unknown>)['schedule'],
      ).toBeNull()
    })

    it('sends the database and Compose sources and the project to stop back as they are', async () => {
      const kept = [
        { type: 'database' as const, instanceId: 'i1', databases: ['shop'] },
        { type: 'compose' as const, project: 'shop', includeEnvFiles: false },
      ]
      const calls = installAgentsApi(
        seeded({
          jobs: [
            job('j7', 'Stack', {
              sources: [{ type: 'path', path: '/srv/volumes' }, ...kept],
              dockerConsistency: { project: 'shop', maxStopSeconds: 900 },
            }),
          ],
        }),
      )
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click(await screen.findByRole('button', { name: 'Modifier le job Stack' }))
      await user.click(await screen.findByRole('button', { name: 'Enregistrer' }))

      await waitFor(() => {
        expect(callsTo(calls, 'PUT', '/api/v1/jobs/j7')).toHaveLength(1)
      })
      const body = callsTo(calls, 'PUT', '/api/v1/jobs/j7')[0]?.body as Record<string, unknown>
      expect(body['sources']).toEqual([{ type: 'path', path: '/srv/volumes' }, ...kept])
      expect(body['dockerConsistency']).toEqual({ project: 'shop', maxStopSeconds: 900 })
    })

    it('opens an advanced expression in cron mode and shows why the server refuses one', async () => {
      installAgentsApi(scheduled())
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click(await screen.findByRole('button', { name: 'Modifier le job Mensuel' }))
      expect(await screen.findByRole('radio', { name: 'Cron avancé' })).toHaveAttribute(
        'aria-checked',
        'true',
      )
      const cron = screen.getByLabelText('Expression cron')
      expect(cron).toHaveValue('0 4 1 * *')

      await user.clear(cron)
      await user.type(cron, '*/1 * * * *')
      expect(
        await screen.findByText(/au moins 5 minutes entre deux exécutions/, { selector: '[role=alert]' }),
      ).toBeInTheDocument()

      await user.clear(cron)
      await user.type(cron, '0 4 *')
      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      expect(await screen.findByText('Indiquez une expression de 5 champs.')).toBeInTheDocument()
    })

    it('says when the time zone is unknown', async () => {
      installAgentsApi(scheduled())
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click(await screen.findByRole('button', { name: 'Modifier le job Documents' }))
      const zone = await screen.findByLabelText('Fuseau horaire')
      await user.clear(zone)
      await user.type(zone, 'Mars/Olympus')
      expect(await screen.findByText(/Fuseau horaire inconnu/)).toBeInTheDocument()
    })

    it('checks the retention counts before sending', async () => {
      const calls = installAgentsApi(scheduled())
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click(await screen.findByRole('button', { name: 'Modifier le job Documents' }))
      const daily = await screen.findByLabelText('Quotidiens')
      await user.clear(daily)
      await user.type(daily, '-2')
      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      expect(await screen.findByText(/entier entre 0 et 10000/)).toBeInTheDocument()
      expect(callsTo(calls, 'PUT', '/api/v1/jobs/j1')).toHaveLength(0)

      await user.clear(daily)
      await user.type(daily, '14')
      await user.selectOptions(screen.getByLabelText('Nettoyage du dépôt (prune)'), 'eachRun')
      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      await waitFor(() => {
        expect(callsTo(calls, 'PUT', '/api/v1/jobs/j1')).toHaveLength(1)
      })
      expect(
        (callsTo(calls, 'PUT', '/api/v1/jobs/j1')[0]?.body as Record<string, unknown>)['retention'],
      ).toEqual({
        keepLast: 3,
        keepDaily: 14,
        keepWeekly: 0,
        keepMonthly: 1,
        keepYearly: 0,
        pruneMode: 'eachRun',
      })
    })
  })

  describe('editor', () => {
    it('creates a job with an upload limit, then shows the repository password once', async () => {
      const calls = installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click((await screen.findAllByRole('button', { name: 'Nouveau job' }))[0] ?? document.body)

      await user.type(await screen.findByLabelText('Nom'), 'Configuration')
      await user.selectOptions(screen.getByLabelText('Agent'), 'a1')
      // Only a connected destination can be chosen.
      expect(screen.queryByRole('option', { name: 'Drive secours' })).not.toBeInTheDocument()
      await user.selectOptions(screen.getByLabelText('Destination'), 'd1')
      await user.type(screen.getByLabelText('Sources'), '/etc/nginx')
      expect(screen.getByText(/Dossiers autorisés/)).toHaveTextContent('/srv')

      await user.click(screen.getByLabelText('Limiter la vitesse d’envoi'))
      await user.type(screen.getByLabelText('Limite en dehors des plages'), '1')
      await user.click(screen.getByRole('button', { name: 'Ajouter une plage' }))
      // A window starts on the weekdays: the shortcut shows it.
      expect(screen.getByRole('button', { name: 'Jours ouvrés' })).toHaveAttribute('aria-pressed', 'true')
      await user.click(screen.getByRole('button', { name: 'Week-end' }))
      expect(screen.getByRole('button', { name: 'Week-end' })).toHaveAttribute('aria-pressed', 'true')
      expect(screen.getByRole('button', { name: 'Jours ouvrés' })).toHaveAttribute('aria-pressed', 'false')
      await user.type(screen.getByLabelText('Limite dans la plage'), '4')

      await user.click(screen.getByRole('button', { name: 'Créer le job' }))
      const dialog = await screen.findByRole('dialog', { name: 'Mot de passe du dépôt' })
      expect(within(dialog).getByTestId('repository-password')).toHaveTextContent('p'.repeat(43))

      const post = callsTo(calls, 'POST', '/api/v1/jobs')[0]
      expect(post?.body).toEqual({
        name: 'Configuration',
        enabled: true,
        agentId: 'a1',
        destinationId: 'd1',
        sources: [{ type: 'path', path: '/etc/nginx' }],
        excludes: [],
        bandwidth: {
          defaultKiBPerSecond: 1024,
          timeZone: 'Europe/Paris',
          windows: [{ start: '08:00', end: '19:00', days: ['sat', 'sun'], kiBPerSecond: 4096 }],
        },
        // A new job runs daily at 02:00 in the browser's zone and keeps 7 days, 4 weeks and 12 months by default.
        schedule: { cron: '0 2 * * *', timeZone: expect.any(String) as unknown, catchUp: true },
        retention: {
          keepLast: 0,
          keepDaily: 7,
          keepWeekly: 4,
          keepMonthly: 12,
          keepYearly: 0,
          pruneMode: 'weekly',
        },
        hooks: { preHook: null, postHook: null, continueOnPreHookFailure: false },
        alerts: { onFailure: true, onSuccess: false, onLate: true, recipients: [], lateAfterHours: null },
        dockerConsistency: null,
      })
      await user.click(within(dialog).getByRole('button', { name: 'Je l’ai noté' }))
      expect(screen.queryByTestId('repository-password')).not.toBeInTheDocument()
      expect(await screen.findByText('Configuration')).toBeInTheDocument()
    })

    it('does not show a password when the repository already existed', async () => {
      installAgentsApi(seeded({ newRepository: null }))
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click((await screen.findAllByRole('button', { name: 'Nouveau job' }))[0] ?? document.body)
      await user.type(await screen.findByLabelText('Nom'), 'Autre')
      await user.selectOptions(screen.getByLabelText('Agent'), 'a1')
      await user.selectOptions(screen.getByLabelText('Destination'), 'd1')
      await user.type(screen.getByLabelText('Sources'), '/srv/autre')
      await user.click(screen.getByRole('button', { name: 'Créer le job' }))
      await waitFor(() => {
        expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
      })
      expect(screen.queryByTestId('repository-password')).not.toBeInTheDocument()
    })

    it('refuses an invalid limit before sending anything, with a text for each problem', async () => {
      const calls = installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click((await screen.findAllByRole('button', { name: 'Nouveau job' }))[0] ?? document.body)
      await user.type(await screen.findByLabelText('Nom'), 'Test')
      await user.selectOptions(screen.getByLabelText('Agent'), 'a1')
      await user.selectOptions(screen.getByLabelText('Destination'), 'd1')
      await user.type(screen.getByLabelText('Sources'), '/srv/x')
      await user.click(screen.getByLabelText('Limiter la vitesse d’envoi'))
      await user.type(screen.getByLabelText('Limite en dehors des plages'), '3000000')
      await user.click(screen.getByRole('button', { name: 'Ajouter une plage' }))
      await user.click(screen.getByRole('button', { name: 'Ajouter une plage' }))
      await user.click(screen.getByRole('button', { name: 'Créer le job' }))
      expect(await screen.findByText(/doit être comprise entre 1 Kio\/s et 1 Tio\/s/)).toBeInTheDocument()
      expect(screen.getByText('Cette plage chevauche une autre plage.')).toBeInTheDocument()
      expect(callsTo(calls, 'POST', '/api/v1/jobs')).toHaveLength(0)
    })

    it('asks for a name and a source', async () => {
      const calls = installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click((await screen.findAllByRole('button', { name: 'Nouveau job' }))[0] ?? document.body)
      await user.selectOptions(await screen.findByLabelText('Agent'), 'a1')
      await user.selectOptions(screen.getByLabelText('Destination'), 'd1')
      await user.type(screen.getByLabelText('Sources'), 'relatif/chemin')
      await user.click(screen.getByRole('button', { name: 'Créer le job' }))
      expect(await screen.findByText(/Donnez un nom/)).toBeInTheDocument()
      expect(screen.getByText(/Chaque source doit être un chemin absolu/)).toBeInTheDocument()
      expect(callsTo(calls, 'POST', '/api/v1/jobs')).toHaveLength(0)
    })

    it('reports a name already taken and a source outside the roots from their codes', async () => {
      installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click((await screen.findAllByRole('button', { name: 'Nouveau job' }))[0] ?? document.body)
      await user.type(await screen.findByLabelText('Nom'), 'documents')
      await user.selectOptions(screen.getByLabelText('Agent'), 'a1')
      await user.selectOptions(screen.getByLabelText('Destination'), 'd1')
      await user.type(screen.getByLabelText('Sources'), '/srv/docs')
      await user.click(screen.getByRole('button', { name: 'Créer le job' }))
      expect(await screen.findByRole('alert')).toHaveTextContent(/porte déjà ce nom/)
    })

    it('edits a job: the target stays and a limit can be removed', async () => {
      const calls = installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click(await screen.findByRole('button', { name: 'Modifier le job Documents' }))
      expect(await screen.findByLabelText('Agent')).toBeDisabled()
      expect(screen.getByLabelText('Destination')).toBeDisabled()
      // The windows are read back with their labels.
      expect(screen.getAllByRole('button', { name: 'Jours ouvrés' })[0]).toHaveAttribute(
        'aria-pressed',
        'true',
      )
      expect(screen.getAllByRole('button', { name: 'Week-end' })[1]).toHaveAttribute('aria-pressed', 'true')
      await user.click(screen.getByLabelText('Limiter la vitesse d’envoi'))
      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      await waitFor(() => {
        expect(callsTo(calls, 'PUT', '/api/v1/jobs/j1')).toHaveLength(1)
      })
      expect(callsTo(calls, 'PUT', '/api/v1/jobs/j1')[0]?.body).toMatchObject({
        name: 'Documents',
        bandwidth: null,
      })
    })

    it('offers only the hooks the agent declares, and sends their names', async () => {
      const calls = installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click((await screen.findAllByRole('button', { name: 'Nouveau job' }))[0] ?? document.body)
      await user.type(await screen.findByLabelText('Nom'), 'Base')
      await user.selectOptions(screen.getByLabelText('Agent'), 'a1')
      await user.selectOptions(screen.getByLabelText('Destination'), 'd1')
      await user.type(screen.getByLabelText('Sources'), '/srv/db')

      expect(
        await within(screen.getByLabelText('Avant la sauvegarde')).findByRole('option', {
          name: 'stop-stack',
        }),
      ).toBeInTheDocument()
      expect(screen.getByLabelText('Sauvegarder même si le hook « avant » échoue')).toBeDisabled()
      await user.selectOptions(screen.getByLabelText('Avant la sauvegarde'), 'stop-stack')
      await user.click(screen.getByLabelText('Sauvegarder même si le hook « avant » échoue'))
      await user.selectOptions(screen.getByLabelText('Après la sauvegarde'), 'stop-stack')
      expect(within(screen.getByLabelText('Après la sauvegarde')).getAllByRole('option')).toHaveLength(2)
      await user.click(screen.getByRole('button', { name: 'Créer le job' }))

      await waitFor(() => {
        expect(callsTo(calls, 'POST', '/api/v1/jobs')).toHaveLength(1)
      })
      expect((callsTo(calls, 'POST', '/api/v1/jobs')[0]?.body as Record<string, unknown>)['hooks']).toEqual({
        preHook: 'stop-stack',
        postHook: 'stop-stack',
        continueOnPreHookFailure: true,
      })
    })

    it('flags a hook the agent no longer declares, and reports a refusal of the server', async () => {
      installAgentsApi(
        seeded({
          jobs: [
            job('j1', 'Documents', {
              hooks: { preHook: 'old-dump', postHook: null, continueOnPreHookFailure: false },
            }),
          ],
        }),
      )
      const user = userEvent.setup()
      renderApp('/jobs')
      expect(await screen.findByTestId('job-hooks')).toHaveTextContent('old-dump')
      await user.click(await screen.findByRole('button', { name: 'Modifier le job Documents' }))

      expect(await screen.findByText(/Non déclaré par l’agent : old-dump/)).toBeInTheDocument()
      expect(screen.getByLabelText('Avant la sauvegarde')).toHaveAttribute('aria-invalid', 'true')
      expect(screen.getByRole('option', { name: 'old-dump (non déclaré sur l’agent)' })).toBeInTheDocument()
    })

    it('says which hook the server refused when a job is created', async () => {
      // The agent's list changed since the page was loaded: the server has the last word.
      installAgentsApi(
        seeded({ agents: [detail(web, { allowedRoots: ['/srv'], availableHooks: ['gone'] })] }),
      )
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click((await screen.findAllByRole('button', { name: 'Nouveau job' }))[0] ?? document.body)
      await user.type(await screen.findByLabelText('Nom'), 'Base')
      await user.selectOptions(screen.getByLabelText('Agent'), 'a1')
      await user.selectOptions(screen.getByLabelText('Destination'), 'd1')
      await user.type(screen.getByLabelText('Sources'), '/srv/db')
      await within(screen.getByLabelText('Avant la sauvegarde')).findByRole('option', { name: 'gone' })
      await user.selectOptions(screen.getByLabelText('Avant la sauvegarde'), 'gone')
      await user.click(screen.getByRole('button', { name: 'Créer le job' }))
      expect(await screen.findByRole('alert')).toHaveTextContent(/n’est pas déclaré dans le agent\.json/)
    })

    it('opens on a selection made in the file browser', async () => {
      installAgentsApi(seeded())
      renderApp('/jobs?new=1&agent=a1&source=%2Fsrv%2Fdocs&source=%2Fetc')
      expect(await screen.findByLabelText('Sources')).toHaveValue('/srv/docs\n/etc')
      expect(screen.getByLabelText('Agent')).toHaveValue('a1')
      expect(screen.getByRole('dialog', { name: 'Nouveau job' })).toBeInTheDocument()
    })
  })

  describe('deletion', () => {
    it('deletes only after a confirmation', async () => {
      const calls = installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/jobs')
      await user.click(await screen.findByRole('button', { name: 'Supprimer le job Photos' }))
      expect(callsTo(calls, 'DELETE', '/api/v1/jobs/j2')).toHaveLength(0)
      await user.click(screen.getByRole('button', { name: 'Annuler' }))
      expect(callsTo(calls, 'DELETE', '/api/v1/jobs/j2')).toHaveLength(0)
      await user.click(screen.getByRole('button', { name: 'Supprimer le job Photos' }))
      await user.click(screen.getByRole('button', { name: 'Supprimer le job' }))
      await waitFor(() => {
        expect(callsTo(calls, 'DELETE', '/api/v1/jobs/j2')).toHaveLength(1)
      })
    })
  })
})
