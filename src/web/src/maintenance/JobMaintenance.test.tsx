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
  summary,
  type FakeAgentsServer,
} from '@/test/agentsServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { deletion, protectionOf, restoreTest, restoreTestsOf } from '@/test/maintenanceServer'
import { renderApp, type RecordedCall } from '@/test/renderApp'
import { snapshot } from '@/test/snapshotsServer'

/** The element at `index`, failing the test when there is none. */
function at(items: readonly HTMLElement[], index: number): HTMLElement {
  const item = items[index]
  if (item === undefined) throw new Error(`No element at ${String(index)}`)
  return item
}

const iso = (daysAgo: number) => new Date(Date.now() - daysAgo * 86_400_000).toISOString()
const old = snapshot('aaaaaaaa', iso(30))
const middle = snapshot('bbbbbbbb', iso(10))
const young = snapshot('cccccccc', iso(1))

function seeded(overrides: Partial<FakeAgentsServer> = {}): FakeAgentsServer {
  return newServer({
    agents: [detail(summary('a1', 'web-01'))],
    destinations: [destination('d1', 'Drive')],
    jobs: [job('j1', 'Documents')],
    snapshots: { j1: [old, middle, young] },
    ...overrides,
  })
}

describe('Job detail: restore tests and deletions (F23, F26)', () => {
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

  function open(tab: 'tests' | 'deletions') {
    calls = installAgentsApi(server)
    const user = userEvent.setup()
    renderApp(`/jobs/j1?tab=${tab}`)
    return user
  }

  describe('restore tests', () => {
    it('shows the schedule, the verdict, the files and a report to download', async () => {
      server.restoreTests['j1'] = restoreTestsOf('j1', [
        restoreTest('t2', {
          passed: false,
          files: [
            { snapshotId: 'a'.repeat(64), path: '/srv/a.txt', size: 2048, result: 'Identical' },
            { snapshotId: 'a'.repeat(64), path: '/srv/b.txt', size: 10, result: 'Different' },
          ],
        }),
        restoreTest('t1', { passed: true }),
      ])
      const user = open('tests')
      const rows = await screen.findAllByTestId('restore-test')
      expect(rows).toHaveLength(2)
      expect(within(at(rows, 0)).getByTestId('test-verdict')).toHaveTextContent('Non réussi')
      expect(within(at(rows, 1)).getByTestId('test-verdict')).toHaveTextContent('Réussi')
      expect(screen.getByRole('alert')).toHaveTextContent('Le dernier test n’a pas réussi')
      expect(within(at(rows, 0)).getByRole('link', { name: 'Rapport' })).toHaveAttribute(
        'href',
        '/api/v1/restore-tests/t2/report',
      )
      await user.click(within(at(rows, 0)).getByRole('button', { name: /Afficher les 2 fichiers/ }))
      expect(screen.getByText('Identique à la source')).toBeInTheDocument()
      expect(screen.getByText('Différent')).toBeInTheDocument()
      expect(screen.getByText('/srv/b.txt')).toBeInTheDocument()
    })

    it('warns when temporary files were left on the agent', async () => {
      server.restoreTests['j1'] = restoreTestsOf('j1', [restoreTest('t1', { temporaryFilesLeft: true })])
      open('tests')
      expect(await screen.findByText(/Des fichiers temporaires restent/)).toBeInTheDocument()
    })

    it('starts a test then cancels it', async () => {
      const user = open('tests')
      await user.click(await screen.findByRole('button', { name: 'Lancer un test maintenant' }))
      expect(await screen.findByRole('button', { name: 'Annuler le test' })).toBeInTheDocument()
      expect(calls.some((c) => c.method === 'POST' && c.url === '/api/v1/jobs/j1/restore-tests')).toBe(true)
      await user.click(screen.getByRole('button', { name: 'Annuler le test' }))
      expect(await screen.findByRole('button', { name: 'Lancer un test maintenant' })).toBeInTheDocument()
    })

    it('saves the settings after checking the values', async () => {
      const user = open('tests')
      const sample = await screen.findByLabelText('Fichiers par test')
      await user.clear(sample)
      await user.type(sample, '0')
      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      expect(await screen.findByText('Saisissez un nombre entier entre 1 et 100.')).toBeInTheDocument()
      expect(calls.some((c) => c.method === 'PUT')).toBe(false)
      await user.clear(sample)
      await user.type(sample, '25')
      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      expect(await screen.findByText('Réglages enregistrés.')).toBeInTheDocument()
      expect(calls.find((c) => c.method === 'PUT')?.body).toEqual({
        enabled: true,
        intervalDays: 7,
        sampleSize: 25,
      })
    })

    it('hides the actions from a viewer', async () => {
      server.role = 'Viewer'
      open('tests')
      await screen.findByTestId('next-test')
      expect(screen.queryByRole('button', { name: 'Lancer un test maintenant' })).not.toBeInTheDocument()
      expect(screen.queryByRole('button', { name: 'Enregistrer' })).not.toBeInTheDocument()
    })
  })

  describe('deletions', () => {
    it('lists the requests with their date of sending and cancels one during its grace period', async () => {
      server.deletions['j1'] = [
        deletion('d2', { effectiveAt: new Date(Date.now() + 5 * 3_600_000).toISOString() }),
        deletion('d1', { status: 'Succeeded', message: null }),
      ]
      const user = open('deletions')
      const rows = await screen.findAllByTestId('deletion-request')
      expect(rows).toHaveLength(2)
      expect(within(at(rows, 0)).getByTestId('deletion-effective')).toHaveTextContent('dans 5 heures')
      expect(within(at(rows, 1)).queryByRole('button', { name: 'Annuler la demande' })).toBeNull()
      await user.click(within(at(rows, 0)).getByRole('button', { name: 'Annuler la demande' }))
      await waitFor(() => {
        expect(
          within(at(screen.getAllByTestId('deletion-request'), 0)).getByText('Annulée'),
        ).toBeInTheDocument()
      })
      expect(calls.some((c) => c.method === 'POST' && c.url === '/api/v1/deletion-requests/d2/cancel')).toBe(
        true,
      )
    })

    it('greys the snapshots younger than the minimum age and asks for the code', async () => {
      const user = open('deletions')
      await user.click(await screen.findByRole('button', { name: 'Demander une suppression' }))
      const dialog = within(await screen.findByRole('dialog'))
      expect(await dialog.findByRole('checkbox', { name: 'Supprimer le snapshot aaaaaaaa' })).toBeEnabled()
      expect(dialog.getByRole('checkbox', { name: 'Supprimer le snapshot cccccccc' })).toBeDisabled()
      expect(dialog.getByText('Moins de 7 jours')).toBeInTheDocument()

      // Nothing chosen, no code: refused before the API.
      await user.click(dialog.getByRole('button', { name: 'Planifier la suppression' }))
      expect(await dialog.findByText('Choisissez au moins un snapshot.')).toBeInTheDocument()
      expect(calls.some((c) => c.method === 'POST')).toBe(false)

      await user.click(dialog.getByRole('checkbox', { name: 'Supprimer le snapshot aaaaaaaa' }))
      await user.click(dialog.getByRole('checkbox', { name: 'Supprimer le snapshot bbbbbbbb' }))
      expect(dialog.getByText('2 snapshots choisis')).toBeInTheDocument()

      // A wrong code is refused by the API and cleared.
      const code = dialog.getByLabelText('Code de l’application d’authentification')
      await user.type(code, '000000')
      await user.click(dialog.getByRole('button', { name: 'Planifier la suppression' }))
      expect(await dialog.findByText(/Code incorrect/)).toBeInTheDocument()
      expect(code).toHaveValue('')

      await user.type(code, '123 456')
      await user.click(dialog.getByRole('button', { name: 'Planifier la suppression' }))
      await waitFor(() => {
        expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
      })
      const sent = calls.filter((c) => c.method === 'POST' && c.url === '/api/v1/jobs/j1/deletion-requests')
      expect(sent.at(-1)?.body).toEqual({ snapshotIds: [old.id, middle.id], code: '123456' })
      expect(await screen.findByTestId('deletion-request')).toHaveTextContent('2 snapshots')
    })

    it('words a snapshot the server finds too recent', async () => {
      server.maintenanceFailure = { status: 409, code: 'snapshot_too_recent' }
      const user = open('deletions')
      await user.click(await screen.findByRole('button', { name: 'Demander une suppression' }))
      const dialog = within(await screen.findByRole('dialog'))
      await user.click(await dialog.findByRole('checkbox', { name: 'Supprimer le snapshot aaaaaaaa' }))
      await user.type(dialog.getByLabelText('Code de l’application d’authentification'), '123456')
      await user.click(dialog.getByRole('button', { name: 'Planifier la suppression' }))
      expect(await dialog.findByText(/plus récent que l’âge minimal/)).toBeInTheDocument()
    })

    it('uses the minimum age and the grace period of the protection', async () => {
      server.protection = protectionOf(30, 48)
      const user = open('deletions')
      expect(await screen.findByText(/avant 30 jours.*48 h/)).toBeInTheDocument()
      await user.click(screen.getByRole('button', { name: 'Demander une suppression' }))
      const dialog = within(await screen.findByRole('dialog'))
      // 10 days old: allowed under the default, not under 30 days.
      expect(await dialog.findByRole('checkbox', { name: 'Supprimer le snapshot bbbbbbbb' })).toBeDisabled()
      expect(dialog.getByRole('checkbox', { name: 'Supprimer le snapshot aaaaaaaa' })).toBeEnabled()
    })

    it('does not offer a deletion to a viewer', async () => {
      server.role = 'Viewer'
      open('deletions')
      await screen.findByText('Aucune demande de suppression pour ce job.')
      expect(screen.queryByRole('button', { name: 'Demander une suppression' })).not.toBeInTheDocument()
    })
  })
})
