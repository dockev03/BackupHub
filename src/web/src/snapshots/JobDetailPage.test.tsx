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
import { renderApp, type RecordedCall } from '@/test/renderApp'
import { fileRestore, snapshot } from '@/test/snapshotsServer'
import type { FsEntry } from '@/files/filesApi'

const older = snapshot('aaaaaaaa', '2026-12-10T08:00:00Z')
const newer = snapshot('bbbbbbbb', '2026-12-11T08:00:00Z', { parent: older.id, totalFilesProcessed: 14 })
const database = snapshot('cccccccc', '2026-12-11T09:00:00Z', { tags: ['bh-job:j1', 'bh-db:db1/shop'] })

const entry = (name: string, type: FsEntry['type'], sizeBytes = 0): FsEntry => ({
  name,
  type,
  sizeBytes,
  modifiedAt: '2026-12-10T07:00:00Z',
  readable: true,
})

/** The element at `index`, failing the test when there is none. */
function at(items: readonly HTMLElement[], index: number): HTMLElement {
  const item = items[index]
  if (item === undefined) throw new Error(`No element at ${String(index)}`)
  return item
}

const posted = (calls: RecordedCall[], snapshotId: string) =>
  calls.filter((c) => c.method === 'POST' && c.url === `/api/v1/jobs/j1/snapshots/${snapshotId}/restore`)

function seeded(overrides: Partial<FakeAgentsServer> = {}): FakeAgentsServer {
  return newServer({
    agents: [
      detail(summary('a1', 'web-01')),
      detail(summary('a2', 'secours')),
      detail(summary('a3', 'ancien', { presence: 'Revoked' })),
    ],
    destinations: [destination('d1', 'Drive')],
    jobs: [job('j1', 'Documents')],
    snapshots: { j1: [older, newer, database] },
    snapshotTree: {
      [`${newer.id}:/`]: [entry('srv', 'directory')],
      [`${newer.id}:/srv`]: [entry('docs', 'directory'), entry('photo.jpg', 'file', 2048)],
      [`${newer.id}:/srv/docs`]: [entry('rapport.txt', 'file', 120)],
    },
    ...overrides,
  })
}

describe('Job detail: snapshots and file restores', () => {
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

  function open(path = '/jobs/j1') {
    calls = installAgentsApi(server)
    const user = userEvent.setup()
    renderApp(path)
    return user
  }

  it('lists the snapshots newest first, filtered by content', async () => {
    const user = open()
    expect(await screen.findByRole('heading', { name: 'Documents' })).toBeInTheDocument()
    expect(await screen.findByText('web-01 → Drive')).toBeInTheDocument()
    const rows = await screen.findAllByTestId('snapshot-row')
    expect(rows.map((r) => within(r).getAllByRole('cell')[2]?.textContent)).toEqual([
      'cccccccc',
      'bbbbbbbb',
      'aaaaaaaa',
    ])
    expect(within(at(rows, 0)).getByText('Bases')).toBeInTheDocument()

    await user.selectOptions(screen.getByLabelText('Contenu'), 'database')
    await waitFor(() => {
      expect(screen.getAllByTestId('snapshot-row')).toHaveLength(1)
    })
    // kind=database needs an instance: the whole list is read and filtered by tag.
    expect(calls.some((c) => c.url.includes('kind=database'))).toBe(false)
    await user.selectOptions(screen.getByLabelText('Contenu'), 'paths')
    await waitFor(() => {
      expect(screen.getAllByTestId('snapshot-row')).toHaveLength(2)
    })
    expect(calls.some((c) => c.url === '/api/v1/jobs/j1/snapshots?kind=paths')).toBe(true)
  })

  it('says why the snapshots cannot be read, from the API code and the agent message', async () => {
    server.snapshotsFailure = { status: 502, code: 'agent_error', detail: 'repository is locked' }
    open()
    expect(await screen.findByText('L’agent a renvoyé une erreur.')).toBeInTheDocument()
    expect(screen.getByText('repository is locked')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Réessayer' })).toBeInTheDocument()
  })

  it('shows an empty repository plainly', async () => {
    server.snapshots = {}
    open()
    expect(await screen.findByText(/Aucun snapshot pour ce filtre/)).toBeInTheDocument()
  })

  it('compares two snapshots, oldest first, grouped by kind of change', async () => {
    server.snapshotDiff = {
      from: older.id,
      to: newer.id,
      changes: [
        { path: '/srv/docs/rapport.txt', kind: 'modified' },
        { path: '/srv/docs/budget.ods', kind: 'added' },
        { path: '/srv/notes.md', kind: 'removed' },
      ],
      truncated: false,
      statistics: {
        changedFiles: 1,
        addedFiles: 1,
        addedDirs: 0,
        addedOthers: 0,
        addedBytes: 2048,
        removedFiles: 1,
        removedDirs: 0,
        removedOthers: 0,
        removedBytes: 512,
      },
    }
    const user = open()
    const compare = await screen.findByRole('button', { name: 'Comparer' })
    expect(compare).toBeDisabled()
    await screen.findAllByTestId('snapshot-row')
    // Rows: database (newest), newer, older. Ticked newest first: the request still reads oldest to newest.
    const box = (index: number) =>
      within(at(screen.getAllByTestId('snapshot-row'), index)).getByRole('checkbox')
    await user.click(box(0))
    await user.click(box(2))
    expect(box(1)).toBeDisabled()
    await user.click(box(0))
    await user.click(box(1))
    await user.click(compare)

    expect(await screen.findByText('Modifié (1)')).toBeInTheDocument()
    expect(
      calls.some((c) => c.url === `/api/v1/jobs/j1/snapshots/diff?from=${older.id}&to=${newer.id}`),
    ).toBe(true)
    expect(within(screen.getByTestId('diff-added')).getByText('/srv/docs/budget.ods')).toBeInTheDocument()
    expect(within(screen.getByTestId('diff-removed')).getByText('/srv/notes.md')).toBeInTheDocument()
    expect(screen.getByText('Fichiers : 1, dossiers : 0 (2 Ko)')).toBeInTheDocument()
  })

  it('browses a snapshot folder by folder and keeps the selection across folders', async () => {
    const user = open()
    await user.click(
      await screen.findByRole('button', { name: /Parcourir le snapshot du 11 déc\. 2026.*08:00/ }),
    )
    await user.click(await screen.findByRole('button', { name: 'Ouvrir srv' }))
    await user.click(await screen.findByRole('checkbox', { name: 'Sélectionner photo.jpg' }))
    await user.click(screen.getByRole('button', { name: 'Ouvrir docs' }))
    await user.click(await screen.findByRole('checkbox', { name: 'Sélectionner rapport.txt' }))
    const selection = within(screen.getByRole('list', { name: 'Éléments sélectionnés' }))
    expect(selection.getByText('/srv/photo.jpg')).toBeInTheDocument()
    expect(selection.getByText('/srv/docs/rapport.txt')).toBeInTheDocument()
    expect(calls.some((c) => c.url === `/api/v1/jobs/j1/snapshots/${newer.id}/tree?path=%2Fsrv%2Fdocs`)).toBe(
      true,
    )

    // Back up the trail through the breadcrumb.
    await user.click(screen.getByRole('button', { name: 'srv' }))
    expect(await screen.findByRole('button', { name: 'Ouvrir docs' })).toBeInTheDocument()
  })

  it('restores the selection on the same agent, then follows and cancels it', async () => {
    const user = open()
    await user.click(
      await screen.findByRole('button', { name: /Parcourir le snapshot du 11 déc\. 2026.*08:00/ }),
    )
    await user.click(await screen.findByRole('button', { name: 'Ouvrir srv' }))
    await user.click(await screen.findByRole('checkbox', { name: 'Sélectionner docs' }))
    await user.click(screen.getByRole('button', { name: 'Restaurer la sélection' }))

    const dialog = within(await screen.findByRole('dialog'))
    expect(dialog.getByText('1 élément sélectionné')).toBeInTheDocument()
    expect(dialog.getByText('/srv/docs')).toBeInTheDocument()
    expect(dialog.getByText(/Aucun fichier existant n’est écrasé/)).toBeInTheDocument()
    expect(dialog.getByLabelText(/^Le même agent \(web-01\)/)).toBeChecked()
    await user.click(dialog.getByRole('button', { name: 'Restaurer' }))

    await waitFor(() => {
      expect(posted(calls, newer.id)).toHaveLength(1)
    })
    expect(posted(calls, newer.id)[0]?.body).toEqual({ paths: ['/srv/docs'] })
    expect(await dialog.findByText('En attente')).toBeInTheDocument()
    await user.click(dialog.getByRole('button', { name: 'Annuler la restauration' }))
    expect(await dialog.findByText('Annulée')).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'POST' && c.url === '/api/v1/file-restores/fr-1/cancel')).toBe(true)
  })

  it('restores a whole snapshot on another agent only with the TOTP code, typed again after a wrong one', async () => {
    const user = open()
    await user.click(
      await screen.findByRole('button', { name: /Restaurer tout le snapshot du 10 déc\. 2026/ }),
    )
    const dialog = within(await screen.findByRole('dialog'))
    expect(dialog.getByText('Tout le snapshot')).toBeInTheDocument()
    await user.click(dialog.getByLabelText(/^Un autre agent/))
    expect(dialog.getByText(/accès au dépôt de « web-01 »/)).toBeInTheDocument()
    // Neither the job's own agent nor a revoked one is a target.
    const target = dialog.getByLabelText('Agent cible')
    expect(
      within(target)
        .getAllByRole('option')
        .map((o) => o.textContent),
    ).toEqual(['secours'])

    await user.click(dialog.getByRole('button', { name: 'Restaurer sur cet agent' }))
    expect(dialog.getByText('Saisissez le code à six chiffres.')).toBeInTheDocument()
    expect(posted(calls, older.id)).toHaveLength(0)

    server.restoreFilesFailure = { status: 400, code: 'invalid_code' }
    await user.type(dialog.getByLabelText('Code de l’application d’authentification'), '123 456')
    await user.click(dialog.getByRole('button', { name: 'Restaurer sur cet agent' }))
    expect(await dialog.findByText(/Code incorrect/)).toBeInTheDocument()
    expect(posted(calls, older.id)[0]?.body).toEqual({ targetAgentId: 'a2', code: '123456' })
    expect(dialog.getByLabelText('Code de l’application d’authentification')).toHaveValue('')

    server.restoreFilesFailure = null
    await user.type(dialog.getByLabelText('Code de l’application d’authentification'), '654321')
    await user.click(dialog.getByRole('button', { name: 'Restaurer sur cet agent' }))
    expect(await dialog.findByTestId('file-restore-progress')).toBeInTheDocument()
    expect(dialog.getByText('Autre agent')).toBeInTheDocument()
  })

  it.each([
    ['agent_offline', 409, /L’agent est hors ligne/],
    ['run_in_progress', 409, /déjà en cours sur l’agent cible/],
    ['restore_disabled', 409, /aucun dossier de restauration/],
    ['agent_too_old', 409, /trop ancienne/],
    ['agent_revoked', 409, /L’agent cible est révoqué/],
    ['locked_out', 403, /Trop d’essais/],
    ['agent_timeout', 504, /n’a pas répondu à temps/],
  ])('words the refusal %s of a restore', async (code, status, text) => {
    server.restoreFilesFailure = { status, code }
    const user = open()
    await user.click(
      await screen.findByRole('button', { name: /Restaurer tout le snapshot du 10 déc\. 2026/ }),
    )
    const dialog = within(await screen.findByRole('dialog'))
    await user.click(dialog.getByRole('button', { name: 'Restaurer' }))
    expect(await dialog.findByText(text)).toBeInTheDocument()
  })

  it('lists the file restores of the job, with cancel for an administrator', async () => {
    server.fileRestores = [
      fileRestore('fr-2', {
        status: 'running',
        targetAgentId: 'a2',
        crossAgent: true,
        paths: ['/srv/a', '/srv/b'],
      }),
      fileRestore('fr-1', {
        status: 'succeeded',
        restoreDirectory: '/var/lib/agent/restore/20261211-100000-aaaaaaaa',
        entriesRestored: 4,
        bytesRestored: 3072,
        durationMs: 1500,
      }),
    ]
    const user = open('/jobs/j1?tab=restores')
    const items = await screen.findAllByTestId('file-restore')
    expect(within(at(items, 0)).getByText('Vers secours : 2 éléments')).toBeInTheDocument()
    expect(
      within(at(items, 1)).getByText('/var/lib/agent/restore/20261211-100000-aaaaaaaa'),
    ).toBeInTheDocument()
    expect(within(at(items, 1)).getByText(/Fichiers et dossiers restaurés : 4/)).toBeInTheDocument()
    await user.click(within(at(items, 0)).getByRole('button', { name: 'Annuler la restauration' }))
    await waitFor(() => {
      expect(calls.some((c) => c.method === 'POST' && c.url === '/api/v1/file-restores/fr-2/cancel')).toBe(
        true,
      )
    })
  })

  it('lets a reader browse and compare, never restore', async () => {
    server.role = 'Viewer'
    server.fileRestores = [fileRestore('fr-1', { status: 'running' })]
    const user = open()
    await screen.findAllByTestId('snapshot-row')
    expect(screen.queryByRole('button', { name: /Restaurer tout le snapshot/ })).not.toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /Parcourir le snapshot du 11 déc\. 2026.*08:00/ }))
    expect(await screen.findByRole('button', { name: 'Ouvrir srv' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Restaurer la sélection' })).not.toBeInTheDocument()
    await user.click(screen.getByRole('tab', { name: 'Restaurations' }))
    await screen.findAllByTestId('file-restore')
    expect(screen.queryByRole('button', { name: 'Annuler la restauration' })).not.toBeInTheDocument()
  })

  it('opens from the job list', async () => {
    const user = open('/jobs')
    await user.click(await screen.findByRole('link', { name: 'Documents' }))
    expect(await screen.findByRole('tab', { name: 'Snapshots' })).toHaveAttribute('aria-selected', 'true')
  })
})
