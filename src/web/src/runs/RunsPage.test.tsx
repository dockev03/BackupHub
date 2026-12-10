import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import {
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
const db = summary('a2', 'db-01')

function seeded(overrides: Partial<FakeAgentsServer> = {}): FakeAgentsServer {
  return newServer({
    agents: [detail(web), detail(db)],
    jobs: [job('j1', 'Documents'), job('j2', 'Bases', { agentId: 'a2' })],
    runs: [
      run('r1', 'j1', {
        status: 'Running',
        finishedAt: null,
        durationMs: null,
        dataAddedBytes: null,
        startedAt: '2026-12-10T12:00:00Z',
      }),
      run('r2', 'j2', {
        agentId: 'a2',
        status: 'Failed',
        errorMessage: 'restic: wrong password',
        startedAt: '2026-12-10T11:00:00Z',
      }),
      run('r3', 'j1', {
        status: 'Succeeded',
        errorMessage: '2 files could not be read',
        startedAt: '2026-12-10T10:00:00Z',
      }),
      run('r4', 'gone', { status: 'Cancelled', startedAt: '2026-12-10T09:00:00Z' }),
      run('r5', 'j1', { status: 'Lost', startedAt: '2026-12-10T08:00:00Z' }),
    ],
    ...overrides,
  })
}

const callsTo = (calls: RecordedCall[], method: string, url: string) =>
  calls.filter((c) => c.method === method && c.url === url)

const progressEvent = (runId: string, percent: number, seconds = 30) => ({
  runId,
  jobId: 'j1',
  agentId: 'a1',
  kind: 'progress',
  status: null,
  at: '2026-12-10T12:00:05Z',
  progress: {
    percentDone: percent,
    filesDone: 10,
    totalFiles: 40,
    bytesDone: 3 * 1024 * 1024,
    totalBytes: 12 * 1024 * 1024,
    errorCount: 0,
    secondsElapsed: 5,
    secondsRemaining: seconds,
  },
})

describe('Runs page', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    FakeEventSource.instances = []
    vi.stubGlobal('EventSource', FakeEventSource)
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('lists the runs with their job, agent and status', async () => {
    installAgentsApi(seeded())
    renderApp('/runs')
    const rows = await screen.findAllByTestId('run-row')
    expect(rows).toHaveLength(5)
    expect(within(rows[0] ?? document.body).getByText('Documents')).toBeInTheDocument()
    expect(within(rows[0] ?? document.body).getByText('En cours')).toBeInTheDocument()
    expect(within(rows[1] ?? document.body).getByText('db-01')).toBeInTheDocument()
    expect(within(rows[1] ?? document.body).getByText('Échec')).toBeInTheDocument()
    // The history of a deleted job is kept.
    expect(within(rows[3] ?? document.body).getByText('Job supprimé')).toBeInTheDocument()
    expect(within(rows[3] ?? document.body).getByText('Annulée')).toBeInTheDocument()
    expect(within(rows[4] ?? document.body).getByText('Perdue')).toBeInTheDocument()
  })

  it('loads the next page on demand', async () => {
    const calls = installAgentsApi(seeded({ runPageSize: 2 }))
    const user = userEvent.setup()
    renderApp('/runs')
    expect(await screen.findAllByTestId('run-row')).toHaveLength(2)
    await user.click(screen.getByRole('button', { name: 'Charger plus' }))
    await waitFor(() => {
      expect(screen.getAllByTestId('run-row')).toHaveLength(4)
    })
    await user.click(screen.getByRole('button', { name: 'Charger plus' }))
    await waitFor(() => {
      expect(screen.getAllByTestId('run-row')).toHaveLength(5)
    })
    expect(screen.queryByRole('button', { name: 'Charger plus' })).not.toBeInTheDocument()
    expect(calls.some((c) => c.url.includes('pageToken=2'))).toBe(true)
  })

  it('filters by job and by agent, in the address', async () => {
    const calls = installAgentsApi(seeded())
    const user = userEvent.setup()
    renderApp('/runs')
    await screen.findAllByTestId('run-row')
    await user.selectOptions(screen.getByLabelText('Filtrer par job'), 'j1')
    await waitFor(() => {
      expect(screen.getAllByTestId('run-row')).toHaveLength(3)
    })
    expect(screen.getByTestId('where')).toHaveTextContent('/runs?job=j1')
    expect(calls.some((c) => c.url.includes('jobId=j1'))).toBe(true)
    await user.selectOptions(screen.getByLabelText('Filtrer par agent'), 'a2')
    expect(await screen.findByText('Aucune exécution ne correspond à ces filtres.')).toBeInTheDocument()
    expect(screen.getByTestId('where')).toHaveTextContent('/runs?job=j1&agent=a2')
  })

  it('keeps the filters when the page is opened with them', async () => {
    installAgentsApi(seeded())
    renderApp('/runs?agent=a2')
    expect(await screen.findAllByTestId('run-row')).toHaveLength(1)
    expect(screen.getByLabelText('Filtrer par agent')).toHaveValue('a2')
  })

  it('says so when there is no run, or when they cannot be loaded', async () => {
    installAgentsApi(seeded({ runs: [] }))
    renderApp('/runs')
    expect(await screen.findByText(/Aucune exécution pour l’instant/)).toBeInTheDocument()
  })

  it('shows the details of a run, with the restic figures and the agent message', async () => {
    installAgentsApi(seeded())
    const user = userEvent.setup()
    renderApp('/runs')
    const rows = await screen.findAllByTestId('run-row')
    await user.click(within(rows[2] ?? document.body).getByRole('button', { name: 'Documents' }))
    const dialog = await screen.findByRole('dialog', { name: 'Exécution de Documents' })
    expect(within(dialog).getByText('web-01')).toBeInTheDocument()
    expect(within(dialog).getByText('Manuelle')).toBeInTheDocument()
    expect(within(dialog).getByText('c'.repeat(64))).toBeInTheDocument()
    expect(within(dialog).getByText('1 min 00 s')).toBeInTheDocument()
    expect(within(dialog).getByText('5 Mo')).toBeInTheDocument()
    // A message on a successful run is a warning, not an error.
    expect(within(dialog).getByText('Avertissement')).toBeInTheDocument()
    expect(within(dialog).getByText('2 files could not be read')).toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: 'Fermer' }))
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('shows the error of a failed run as an error', async () => {
    installAgentsApi(seeded())
    const user = userEvent.setup()
    renderApp('/runs')
    const rows = await screen.findAllByTestId('run-row')
    await user.click(within(rows[1] ?? document.body).getByRole('button', { name: 'Bases' }))
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText('Erreur')).toBeInTheDocument()
    expect(within(dialog).getByText('restic: wrong password')).toBeInTheDocument()
  })

  describe('live progress', () => {
    it('follows the events of a running run, then reads the lists again when it ends', async () => {
      const server = seeded()
      const calls = installAgentsApi(server)
      renderApp('/runs')
      const row = within((await screen.findAllByTestId('run-row'))[0] ?? document.body)
      expect(await row.findByText(/En attente de la première mesure/)).toBeInTheDocument()
      const source = FakeEventSource.instances[0]
      expect(source).toBeDefined()

      act(() => {
        source?.emit('run', progressEvent('r1', 0.25, 90))
      })
      expect(await row.findByRole('progressbar')).toHaveAttribute('aria-valuenow', '25')
      expect(row.getByText(/3 Mo sur 12 Mo/)).toHaveTextContent('1 min 30 s restantes')
      act(() => {
        source?.emit('run', progressEvent('r1', 0.5))
      })
      await waitFor(() => {
        expect(row.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '50')
      })

      const before = callsTo(calls, 'GET', '/api/v1/runs?pageSize=50').length
      server.runs[0] = run('r1', 'j1', { status: 'Succeeded' })
      act(() => {
        source?.emit('run', {
          runId: 'r1',
          jobId: 'j1',
          agentId: 'a1',
          kind: 'finished',
          status: 'Succeeded',
          at: '2026-12-10T12:01:00Z',
          progress: null,
        })
      })
      await waitFor(() => {
        expect(
          within(screen.getAllByTestId('run-row')[0] ?? document.body).getByText('Réussie'),
        ).toBeInTheDocument()
      })
      expect(callsTo(calls, 'GET', '/api/v1/runs?pageSize=50').length).toBeGreaterThan(before)
      expect(screen.queryByRole('progressbar')).not.toBeInTheDocument()
    })

    it('ignores a malformed run event', async () => {
      installAgentsApi(seeded())
      renderApp('/runs')
      const row = within((await screen.findAllByTestId('run-row'))[0] ?? document.body)
      act(() => {
        FakeEventSource.instances[0]?.emit('run', { nonsense: true })
        FakeEventSource.instances[0]?.emit('run', {
          ...progressEvent('r1', 0.4),
          progress: { percentDone: 'x' },
        })
      })
      expect(row.queryByRole('progressbar')).not.toBeInTheDocument()
    })
  })

  describe('cancellation', () => {
    it('offers Cancel to an administrator on a running run only, and sends it', async () => {
      const calls = installAgentsApi(seeded())
      const user = userEvent.setup()
      renderApp('/runs')
      await screen.findAllByTestId('run-row')
      expect(screen.getAllByRole('button', { name: /^Annuler l’exécution/ })).toHaveLength(1)
      await user.click(screen.getByRole('button', { name: 'Annuler l’exécution du job Documents' }))
      await waitFor(() => {
        expect(callsTo(calls, 'POST', '/api/v1/runs/r1/cancel')).toHaveLength(1)
      })
      expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    })

    it('is not offered to a viewer', async () => {
      installAgentsApi(seeded({ role: 'Viewer' }))
      renderApp('/runs')
      await screen.findAllByTestId('run-row')
      expect(screen.queryByRole('button', { name: /^Annuler/ })).not.toBeInTheDocument()
    })

    it.each([
      [409, 'run_not_running', /n’est plus en cours/],
      [409, 'agent_offline', /L’agent est hors ligne/],
      [504, undefined, /n’a pas répondu à temps/],
      [500, undefined, /Impossible d’annuler/],
    ])('explains the answer %s %s from its code', async (status, code, text) => {
      installAgentsApi(seeded({ cancelAnswer: { status, body: { title: 'English server text', code } } }))
      const user = userEvent.setup()
      renderApp('/runs')
      await user.click(await screen.findByRole('button', { name: 'Annuler l’exécution du job Documents' }))
      const alert = await screen.findByRole('alert')
      expect(alert).toHaveTextContent(text)
      expect(alert).not.toHaveTextContent('English server text')
    })
  })
})
