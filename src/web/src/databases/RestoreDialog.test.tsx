import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import { detail, installAgentsApi, job, newServer, summary, type FakeAgentsServer } from '@/test/agentsServer'
import { databaseInstance, restore } from '@/test/databasesServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { renderApp, type RecordedCall } from '@/test/renderApp'

const callsTo = (calls: RecordedCall[], method: string, url: string) =>
  calls.filter((c) => c.method === method && c.url === url)

const restoreCalls = (calls: RecordedCall[]) => callsTo(calls, 'POST', '/api/v1/databases/db1/restore')

function seeded(overrides: Partial<FakeAgentsServer> = {}): FakeAgentsServer {
  return newServer({
    agents: [detail(summary('a1', 'web-01'))],
    databases: [
      databaseInstance('db1', 'prod', { engine: 'postgresql' }),
      databaseInstance('db2', 'recette', { engine: 'postgresql' }),
      databaseInstance('db3', 'autre-moteur', { engine: 'mariadb' }),
      databaseInstance('db4', 'cache', { engine: 'redis', hasStoredPassword: false }),
      databaseInstance('db5', 'local', {
        engine: 'sqlite',
        filePath: '/srv/a.db',
        username: null,
        hasStoredPassword: false,
      }),
    ],
    jobs: [
      job('j1', 'Bases prod', {
        sources: [{ type: 'database', instanceId: 'db1', databases: ['shop', 'crm'] }],
      }),
      job('j2', 'Tout', { sources: [{ type: 'database', instanceId: 'db2', databases: [] }] }),
      job('j3', 'Fichiers'),
    ],
    ...overrides,
  })
}

describe('Database restore', () => {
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

  async function openRestore(name: string) {
    calls = installAgentsApi(server)
    const user = userEvent.setup()
    renderApp('/databases')
    await user.click(await screen.findByRole('button', { name: `Restaurer une base de ${name}` }))
    return { user, dialog: within(await screen.findByRole('dialog')) }
  }

  it('restores into a NEW database by default: nothing to confirm, nothing overwritten', async () => {
    const { user, dialog } = await openRestore('prod')
    // The job and the database are those the instance backs up; the proposed name is the one the server uses.
    await waitFor(() => {
      expect(dialog.getByLabelText('Job (dépôt du snapshot)')).toHaveValue('j1')
    })
    expect(dialog.getByLabelText('Base à restaurer')).toHaveValue('shop')
    expect(dialog.getByRole('radio', { name: /Dans une nouvelle base/ })).toBeChecked()
    expect(dialog.getByLabelText('Nom de la base cible (facultatif)')).toHaveAttribute(
      'placeholder',
      expect.stringMatching(/^shop_restore_\d{8}$/) as unknown,
    )
    expect(dialog.queryByTestId('overwrite-confirmation')).not.toBeInTheDocument()
    // The jobs of another instance, and the file jobs, are not offered.
    expect(dialog.queryByRole('option', { name: 'Tout' })).not.toBeInTheDocument()
    expect(dialog.queryByRole('option', { name: 'Fichiers' })).not.toBeInTheDocument()
    // Only the instances of the same agent and engine are targets.
    expect(within(dialog.getByLabelText('Instance cible')).getAllByRole('option')).toHaveLength(2)
    expect(dialog.queryByRole('option', { name: 'autre-moteur' })).not.toBeInTheDocument()

    await user.selectOptions(dialog.getByLabelText('Base à restaurer'), 'crm')
    await user.selectOptions(dialog.getByLabelText('Instance cible'), 'db2')
    await user.click(dialog.getByRole('button', { name: 'Restaurer dans une nouvelle base' }))

    await waitFor(() => {
      expect(restoreCalls(calls)).toHaveLength(1)
    })
    expect(restoreCalls(calls)[0]?.body).toEqual({ jobId: 'j1', database: 'crm', targetInstanceId: 'db2' })
    expect(await dialog.findByTestId('restore-progress')).toHaveTextContent('En attente')
  })

  it('follows the restore to its end and shows what it restored', async () => {
    const { user, dialog } = await openRestore('prod')
    await waitFor(() => {
      expect(dialog.getByLabelText('Base à restaurer')).toHaveValue('shop')
    })
    await user.click(dialog.getByRole('button', { name: 'Restaurer dans une nouvelle base' }))
    const progress = await dialog.findByTestId('restore-progress')
    expect(progress).toHaveTextContent(/shop → shop_restore_\d{8}/)
    expect(dialog.getByRole('button', { name: 'Annuler la restauration' })).toBeInTheDocument()

    // The agent reports its end: the next poll shows it.
    const created = server.restores[0]
    if (created === undefined) throw new Error('no restore')
    Object.assign(created, { status: 'succeeded', bytesRestored: 5 * 1024 * 1024, durationMs: 65_000 })
    await waitFor(
      () => {
        expect(dialog.getByTestId('restore-progress')).toHaveTextContent('Réussie')
      },
      { timeout: 4000 },
    )
    expect(dialog.getByTestId('restore-progress')).toHaveTextContent(/restaurée \(5 Mo en 1 min 05 s\)/)
    expect(dialog.queryByRole('button', { name: 'Annuler la restauration' })).not.toBeInTheDocument()
  })

  it('cancels a restore in progress', async () => {
    server.restoreStatus = 'running'
    const { user, dialog } = await openRestore('prod')
    await waitFor(() => {
      expect(dialog.getByLabelText('Base à restaurer')).toHaveValue('shop')
    })
    await user.click(dialog.getByRole('button', { name: 'Restaurer dans une nouvelle base' }))
    await user.click(await dialog.findByRole('button', { name: 'Annuler la restauration' }))
    await waitFor(() => {
      expect(
        callsTo(calls, 'POST', `/api/v1/databases/restores/${server.restores[0]?.id ?? ''}/cancel`),
      ).toHaveLength(1)
    })
    await waitFor(
      () => {
        expect(dialog.getByTestId('restore-progress')).toHaveTextContent('Annulée')
      },
      { timeout: 4000 },
    )
  })

  it('says when the agent could not be asked to cancel', async () => {
    server.restoreStatus = 'running'
    server.cancelRestoreFailure = { status: 409, code: 'restore_not_running' }
    const { user, dialog } = await openRestore('prod')
    await waitFor(() => {
      expect(dialog.getByLabelText('Base à restaurer')).toHaveValue('shop')
    })
    await user.click(dialog.getByRole('button', { name: 'Restaurer dans une nouvelle base' }))
    await user.click(await dialog.findByRole('button', { name: 'Annuler la restauration' }))
    expect(await dialog.findByRole('alert')).toHaveTextContent('L’annulation n’a pas pu être demandée')
  })

  describe('over an existing database', () => {
    async function chooseOverwrite() {
      const opened = await openRestore('prod')
      await waitFor(() => {
        expect(opened.dialog.getByLabelText('Base à restaurer')).toHaveValue('shop')
      })
      await opened.user.click(opened.dialog.getByRole('radio', { name: /Par-dessus une base existante/ }))
      return opened
    }

    it('needs the database typed twice and the current authenticator code, and warns about the risk', async () => {
      const { user, dialog } = await chooseOverwrite()
      const confirmation = within(dialog.getByTestId('overwrite-confirmation'))
      expect(confirmation.getByText(/sera remplacé/)).toBeInTheDocument()
      expect(dialog.getByRole('button', { name: 'Écraser la base' })).toBeInTheDocument()

      // Nothing is sent while a condition is missing.
      await user.click(dialog.getByRole('button', { name: 'Écraser la base' }))
      expect(restoreCalls(calls)).toHaveLength(0)
      expect(dialog.getAllByRole('alert').length).toBeGreaterThanOrEqual(2)

      await user.type(dialog.getByLabelText('Base à écraser'), 'shop')
      await user.type(dialog.getByLabelText('Retapez le nom de la base à écraser'), 'shap')
      await user.type(dialog.getByLabelText('Code de l’application d’authentification'), '12 34')
      await user.click(dialog.getByRole('button', { name: 'Écraser la base' }))
      expect(restoreCalls(calls)).toHaveLength(0)
      expect(dialog.getByText(/doit être identique/)).toBeInTheDocument()
      expect(dialog.getByText('Saisissez le code à six chiffres.')).toBeInTheDocument()

      await user.clear(dialog.getByLabelText('Retapez le nom de la base à écraser'))
      await user.type(dialog.getByLabelText('Retapez le nom de la base à écraser'), 'shop')
      await user.clear(dialog.getByLabelText('Code de l’application d’authentification'))
      await user.type(dialog.getByLabelText('Code de l’application d’authentification'), '123 456')
      await user.click(dialog.getByRole('button', { name: 'Écraser la base' }))
      await waitFor(() => {
        expect(restoreCalls(calls)).toHaveLength(1)
      })
      // The code is sent without its spaces.
      expect(restoreCalls(calls)[0]?.body).toEqual({
        jobId: 'j1',
        database: 'shop',
        targetDatabase: 'shop',
        overwrite: true,
        confirmDatabase: 'shop',
        code: '123456',
      })
    })

    it('asks for the code again after a wrong one, and never keeps it', async () => {
      server.restoreFailure = { status: 400, code: 'invalid_code' }
      const { user, dialog } = await chooseOverwrite()
      await user.type(dialog.getByLabelText('Base à écraser'), 'shop')
      await user.type(dialog.getByLabelText('Retapez le nom de la base à écraser'), 'shop')
      await user.type(dialog.getByLabelText('Code de l’application d’authentification'), '000000')
      await user.click(dialog.getByRole('button', { name: 'Écraser la base' }))
      await waitFor(() => {
        expect(dialog.getAllByRole('alert').some((a) => a.textContent.includes('Code invalide'))).toBe(true)
      })
      expect(dialog.getByLabelText('Code de l’application d’authentification')).toHaveValue('')
      // Still in the form: nothing was started.
      expect(dialog.queryByTestId('restore-progress')).not.toBeInTheDocument()
    })
  })

  it.each([
    ['locked_out', 403, /verrouillé/],
    ['database_not_backed_up', 409, /ne sauvegarde pas cette base/],
    ['restore_target_not_found', 404, /n’existe pas sur l’agent/],
    ['restore_engine_mismatch', 409, /autre moteur/],
    ['overwrite_required', 409, /écrasement/],
    ['run_in_progress', 409, /déjà une sauvegarde ou une restauration/],
    ['agent_too_old', 409, /mettez-le à jour/],
    ['agent_offline', 409, /hors ligne/],
    ['agent_timeout', 504, /pas répondu à temps/],
  ])('explains the answer %s from its code, not from the server text', async (code, status, text) => {
    server.restoreFailure = { status, code }
    const { user, dialog } = await openRestore('prod')
    await waitFor(() => {
      expect(dialog.getByLabelText('Base à restaurer')).toHaveValue('shop')
    })
    await user.click(dialog.getByRole('button', { name: 'Restaurer dans une nouvelle base' }))
    const alert = await dialog.findByRole('alert')
    expect(alert).toHaveTextContent(text)
  })

  it('asks for the name of the database when the job backs up all of them, and refuses an unsafe one', async () => {
    const { user, dialog } = await openRestore('recette')
    const database = await dialog.findByLabelText('Base à restaurer')
    expect(database.tagName).toBe('INPUT')
    expect(dialog.getByText(/sauvegarde toutes les bases/)).toBeInTheDocument()
    await user.type(database, 'x; DROP')
    await user.click(dialog.getByRole('button', { name: 'Restaurer dans une nouvelle base' }))
    expect(dialog.getByText('Indiquez un nom de base valide.')).toBeInTheDocument()
    expect(callsTo(calls, 'POST', '/api/v1/databases/db2/restore')).toHaveLength(0)
  })

  it('accepts a precise snapshot only as 8 to 64 hexadecimal digits', async () => {
    const { user, dialog } = await openRestore('prod')
    await waitFor(() => {
      expect(dialog.getByLabelText('Base à restaurer')).toHaveValue('shop')
    })
    await user.click(dialog.getByLabelText('Choisir un snapshot précis (par défaut : le dernier)'))
    await user.type(dialog.getByLabelText('Identifiant du snapshot'), '--tag=x')
    await user.click(dialog.getByRole('button', { name: 'Restaurer dans une nouvelle base' }))
    expect(dialog.getByText('Un identifiant de 8 à 64 chiffres hexadécimaux.')).toBeInTheDocument()
    expect(restoreCalls(calls)).toHaveLength(0)
    await user.clear(dialog.getByLabelText('Identifiant du snapshot'))
    await user.type(dialog.getByLabelText('Identifiant du snapshot'), 'abcdef12')
    await user.click(dialog.getByRole('button', { name: 'Restaurer dans une nouvelle base' }))
    await waitFor(() => {
      expect(restoreCalls(calls)).toHaveLength(1)
    })
    expect(restoreCalls(calls)[0]?.body).toMatchObject({ snapshot: 'abcdef12' })
  })

  it('says when no job backs up the instance', async () => {
    server.jobs = [job('j3', 'Fichiers')]
    const { dialog } = await openRestore('prod')
    expect(await dialog.findByText(/Aucun job ne sauvegarde de base de cette instance/)).toBeInTheDocument()
    expect(dialog.getByRole('button', { name: 'Restaurer dans une nouvelle base' })).toBeDisabled()
  })

  it('shows the manual procedure for Redis, with its name in the commands, and sends nothing', async () => {
    const { dialog } = await openRestore('cache')
    const manual = within(await dialog.findByTestId('manual-restore'))
    expect(manual.getByText(/Redis ne recharge pas un fichier RDB/)).toBeInTheDocument()
    expect(manual.getByText(/--tag bh-db:cache\/_all/)).toBeInTheDocument()
    expect(dialog.queryByRole('button', { name: /Restaurer dans/ })).not.toBeInTheDocument()
    expect(callsTo(calls, 'POST', '/api/v1/databases/db4/restore')).toHaveLength(0)
  })

  it('shows the manual procedure for SQLite', async () => {
    const { dialog } = await openRestore('local')
    const manual = within(await dialog.findByTestId('manual-restore'))
    expect(manual.getByText(/--tag bh-db:local\/main/)).toBeInTheDocument()
    expect(manual.getByText(/PRAGMA integrity_check/)).toBeInTheDocument()
  })

  it('falls back on the manual procedure when the server answers restore_not_supported', async () => {
    server.restoreFailure = { status: 409, code: 'restore_not_supported' }
    const { user, dialog } = await openRestore('prod')
    await waitFor(() => {
      expect(dialog.getByLabelText('Base à restaurer')).toHaveValue('shop')
    })
    await user.click(dialog.getByRole('button', { name: 'Restaurer dans une nouvelle base' }))
    expect(await dialog.findByTestId('manual-restore')).toBeInTheDocument()
  })

  it('keeps a past restore listed once the dialog is closed', async () => {
    server.restores = [restore('r1', { sourceInstanceId: 'db1' })]
    calls = installAgentsApi(server)
    renderApp('/databases')
    expect(await screen.findAllByTestId('restore-row')).toHaveLength(1)
  })
})
