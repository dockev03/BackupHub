import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import { detail, installAgentsApi, newServer, summary, type FakeAgentsServer } from '@/test/agentsServer'
import { containerId, container, databaseInstance, discovery, restore } from '@/test/databasesServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { renderApp, type RecordedCall } from '@/test/renderApp'
import { defaultRestoreName } from './engines'
import { toInstanceFields, validateInstance, emptyInstanceDraft } from './instanceDraft'

const callsTo = (calls: RecordedCall[], method: string, url: string) =>
  calls.filter((c) => c.method === method && c.url === url)

function seeded(overrides: Partial<FakeAgentsServer> = {}): FakeAgentsServer {
  return newServer({
    agents: [detail(summary('a1', 'web-01'))],
    databases: [
      databaseInstance('db1', 'prod', {
        engine: 'postgresql',
        mode: 'remote',
        host: 'db.example.org',
        port: 5432,
        username: 'backup',
      }),
      databaseInstance('db2', 'shop', {
        engine: 'mariadb',
        mode: 'dockerContainer',
        containerId: containerId(1),
        composeProject: 'shop',
        credentialsFromContainer: true,
        hasStoredPassword: false,
        username: null,
      }),
      databaseInstance('db3', 'app', {
        engine: 'sqlite',
        mode: 'local',
        filePath: '/srv/app.db',
        username: null,
        hasStoredPassword: false,
      }),
    ],
    restores: [
      restore('r1', {
        sourceInstanceId: 'db1',
        targetInstanceId: 'db1',
        database: 'crm',
        targetDatabase: 'crm_restore_20261211',
      }),
    ],
    ...overrides,
  })
}

describe('Databases page', () => {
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

  const open = () => {
    calls = installAgentsApi(server)
    return renderApp('/databases')
  }

  it('is reachable from the navigation bar', async () => {
    const user = userEvent.setup()
    calls = installAgentsApi(server)
    renderApp('/')
    await user.click(await screen.findByRole('link', { name: 'Bases' }))
    expect(await screen.findByRole('heading', { name: 'Bases de données' })).toBeInTheDocument()
  })

  it('lists the instances with how the agent reaches them and where the credentials come from', async () => {
    open()
    const cards = await screen.findAllByTestId('database-card')
    expect(cards).toHaveLength(3)
    const [remote, container, file] = cards.map((c) => within(c))
    expect(remote?.getByRole('heading', { name: 'prod' })).toBeInTheDocument()
    expect(remote?.getByTestId('database-target')).toHaveTextContent('db.example.org:5432')
    expect(remote?.getByTestId('database-credentials')).toHaveTextContent(
      'Mot de passe enregistré (utilisateur backup)',
    )
    expect(remote?.getByTestId('database-last-restore')).toHaveTextContent('crm_restore_20261211')
    expect(container?.getByTestId('database-target')).toHaveTextContent(containerId(1).slice(0, 12))
    expect(container?.getByTestId('database-credentials')).toHaveTextContent('Lus dans le conteneur')
    expect(file?.getByTestId('database-target')).toHaveTextContent('/srv/app.db')
    // A file has no credentials.
    expect(file?.queryByTestId('database-credentials')).not.toBeInTheDocument()
    // No secret in the page.
    expect(document.body).not.toHaveTextContent(/password|motdepasse/i)
  })

  it('is read only for a viewer, and says when there is no instance', async () => {
    server.role = 'Viewer'
    open()
    expect(await screen.findAllByTestId('database-card')).toHaveLength(3)
    expect(screen.queryByRole('button', { name: /Restaurer/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Nouvelle instance' })).not.toBeInTheDocument()
  })

  it('shows an empty state', async () => {
    server.databases = []
    open()
    expect(await screen.findByTestId('databases-empty')).toBeInTheDocument()
  })

  it('creates a remote instance with its password, sending the unused fields as null', async () => {
    server.databases = []
    const user = userEvent.setup()
    open()
    await user.click(await screen.findByRole('button', { name: 'Nouvelle instance' }))
    const dialog = await screen.findByRole('dialog', { name: 'Nouvelle instance de base de données' })
    const form = within(dialog)

    await user.click(form.getByRole('button', { name: 'Créer l’instance' }))
    expect(form.getByText('Choisissez un agent.')).toBeInTheDocument()
    expect(form.getByText(/Le nom compte de 1/)).toBeInTheDocument()

    await user.selectOptions(form.getByLabelText('Agent'), 'a1')
    await user.type(form.getByLabelText('Nom'), 'compta')
    await user.selectOptions(form.getByLabelText('Accès'), 'remote')
    await user.type(form.getByLabelText('Hôte'), 'db.example.org')
    await user.type(form.getByLabelText('Mot de passe'), 'S3cret!')
    // A stored password needs its user (except for Redis).
    await user.click(form.getByRole('button', { name: 'Créer l’instance' }))
    expect(form.getByText(/demande l’utilisateur/)).toBeInTheDocument()
    expect(callsTo(calls, 'POST', '/api/v1/databases')).toHaveLength(0)

    await user.type(form.getByLabelText('Utilisateur'), 'backup')
    await user.click(form.getByRole('button', { name: 'Créer l’instance' }))
    await waitFor(() => {
      expect(callsTo(calls, 'POST', '/api/v1/databases')).toHaveLength(1)
    })
    expect(callsTo(calls, 'POST', '/api/v1/databases')[0]?.body).toEqual({
      agentId: 'a1',
      name: 'compta',
      engine: 'postgresql',
      mode: 'remote',
      containerId: null,
      composeProject: null,
      host: 'db.example.org',
      port: null,
      username: 'backup',
      credentialsFromContainer: false,
      filePath: null,
      password: 'S3cret!',
    })
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(await screen.findByRole('heading', { name: 'compta' })).toBeInTheDocument()
    // The page never shows the password back.
    expect(document.body).not.toHaveTextContent('S3cret!')
  })

  it('creates a container instance from the last discovery, with the container credentials', async () => {
    server.databases = []
    server.docker = {
      a1: discovery('a1', {
        containers: [
          container(1, 'shop-db', { composeProject: 'shop' }),
          container(2, 'pg', { engine: 'postgresql', image: 'postgres:17' }),
        ],
      }),
    }
    const user = userEvent.setup()
    open()
    await user.click(await screen.findByRole('button', { name: 'Nouvelle instance' }))
    const form = within(await screen.findByRole('dialog'))
    await user.selectOptions(form.getByLabelText('Agent'), 'a1')
    await user.selectOptions(form.getByLabelText('Moteur'), 'mariadb')
    await user.selectOptions(form.getByLabelText('Accès'), 'dockerContainer')
    await user.type(form.getByLabelText('Nom'), 'shop')
    // Only the containers of the chosen engine are offered.
    expect(await form.findByRole('option', { name: 'shop-db (mariadb:11.4)' })).toBeInTheDocument()
    expect(form.queryByRole('option', { name: /pg/ })).not.toBeInTheDocument()
    await user.selectOptions(form.getByLabelText('Conteneur'), containerId(1))
    expect(form.getByLabelText(/Utiliser les identifiants du conteneur/)).toBeChecked()
    expect(form.queryByLabelText('Mot de passe')).not.toBeInTheDocument()
    await user.click(form.getByRole('button', { name: 'Créer l’instance' }))
    await waitFor(() => {
      expect(callsTo(calls, 'POST', '/api/v1/databases')).toHaveLength(1)
    })
    expect(callsTo(calls, 'POST', '/api/v1/databases')[0]?.body).toMatchObject({
      mode: 'dockerContainer',
      containerId: containerId(1),
      composeProject: 'shop',
      credentialsFromContainer: true,
    })
    expect(callsTo(calls, 'POST', '/api/v1/databases')[0]?.body).not.toHaveProperty('password')
  })

  it('asks for a file only for SQLite: local, no port, user or password', async () => {
    server.databases = []
    const user = userEvent.setup()
    open()
    await user.click(await screen.findByRole('button', { name: 'Nouvelle instance' }))
    const form = within(await screen.findByRole('dialog'))
    await user.selectOptions(form.getByLabelText('Agent'), 'a1')
    await user.selectOptions(form.getByLabelText('Moteur'), 'sqlite')
    expect(form.getByLabelText('Accès')).toBeDisabled()
    expect(form.queryByLabelText('Port')).not.toBeInTheDocument()
    expect(form.queryByLabelText('Utilisateur')).not.toBeInTheDocument()
    expect(form.queryByLabelText('Mot de passe')).not.toBeInTheDocument()
    await user.type(form.getByLabelText('Nom'), 'appli')
    await user.type(form.getByLabelText('Chemin du fichier SQLite'), 'relatif.db')
    await user.click(form.getByRole('button', { name: 'Créer l’instance' }))
    expect(form.getByText(/chemin absolu du fichier/)).toBeInTheDocument()
    await user.clear(form.getByLabelText('Chemin du fichier SQLite'))
    await user.type(form.getByLabelText('Chemin du fichier SQLite'), '/srv/app.db')
    await user.click(form.getByRole('button', { name: 'Créer l’instance' }))
    await waitFor(() => {
      expect(callsTo(calls, 'POST', '/api/v1/databases')).toHaveLength(1)
    })
    expect(callsTo(calls, 'POST', '/api/v1/databases')[0]?.body).toMatchObject({
      engine: 'sqlite',
      mode: 'local',
      filePath: '/srv/app.db',
      port: null,
      username: null,
    })
  })

  it('shows a taken name from the server answer, not from its text', async () => {
    const user = userEvent.setup()
    open()
    await user.click(await screen.findByRole('button', { name: 'Nouvelle instance' }))
    const form = within(await screen.findByRole('dialog'))
    await user.selectOptions(form.getByLabelText('Agent'), 'a1')
    await user.type(form.getByLabelText('Nom'), 'prod')
    await user.click(form.getByRole('button', { name: 'Créer l’instance' }))
    expect(await form.findByRole('alert')).toHaveTextContent('porte déjà ce nom')
  })

  it('edits an instance: the password is never shown, a new one replaces it, or it is removed', async () => {
    const user = userEvent.setup()
    open()
    await user.click(await screen.findByRole('button', { name: 'Modifier prod' }))
    const form = within(await screen.findByRole('dialog', { name: 'Modifier l’instance' }))
    expect(form.getByLabelText('Agent')).toBeDisabled()
    expect(form.getByLabelText('Nouveau mot de passe')).toHaveValue('')
    expect(form.getByText(/Un mot de passe est enregistré/)).toBeInTheDocument()
    await user.click(form.getByLabelText('Supprimer le mot de passe enregistré'))
    await user.clear(form.getByLabelText('Utilisateur'))
    await user.click(form.getByRole('button', { name: 'Enregistrer' }))
    await waitFor(() => {
      expect(callsTo(calls, 'PUT', '/api/v1/databases/db1')).toHaveLength(1)
    })
    const body = callsTo(calls, 'PUT', '/api/v1/databases/db1')[0]?.body as Record<string, unknown>
    expect(body['removePassword']).toBe(true)
    expect(body).not.toHaveProperty('password')
    expect(body['username']).toBeNull()
  })

  it('deletes an instance after a confirmation, and explains when jobs use it', async () => {
    const user = userEvent.setup()
    server.deleteFailure = { status: 409, code: 'database_instance_in_use' }
    open()
    await user.click(await screen.findByRole('button', { name: 'Supprimer prod' }))
    let dialog = within(await screen.findByRole('dialog', { name: 'Supprimer l’instance' }))
    await user.click(dialog.getByRole('button', { name: 'Supprimer' }))
    expect(await dialog.findByRole('alert')).toHaveTextContent('Des jobs utilisent cette instance')
    await user.click(dialog.getByRole('button', { name: 'Annuler' }))

    server.deleteFailure = null
    await user.click(screen.getByRole('button', { name: 'Supprimer prod' }))
    dialog = within(await screen.findByRole('dialog', { name: 'Supprimer l’instance' }))
    await user.click(dialog.getByRole('button', { name: 'Supprimer' }))
    await waitFor(() => {
      expect(screen.getAllByTestId('database-card')).toHaveLength(2)
    })
    expect(callsTo(calls, 'DELETE', '/api/v1/databases/db1')).toHaveLength(2)
  })

  it('lists the recent restores and cancels one that is running', async () => {
    server.restores = [
      restore('r2', {
        status: 'running',
        finishedAt: null,
        targetDatabase: 'shop_restore_20261211',
        database: 'shop',
        sourceInstanceId: 'db2',
        targetInstanceId: 'db2',
      }),
      restore('r3', { status: 'failed', message: 'pg_restore: error', overwrite: true }),
      restore('r1'),
    ]
    const user = userEvent.setup()
    open()
    const rows = await screen.findAllByTestId('restore-row')
    expect(rows).toHaveLength(3)
    expect(within(rows[0] ?? document.body).getByText('En cours')).toBeInTheDocument()
    expect(within(rows[1] ?? document.body).getByText('Échec')).toBeInTheDocument()
    expect(within(rows[1] ?? document.body).getByText('pg_restore: error')).toBeInTheDocument()
    expect(within(rows[1] ?? document.body).getByText('Écrasement d’une base existante')).toBeInTheDocument()
    expect(within(rows[2] ?? document.body).getByText('Réussie')).toBeInTheDocument()
    // Only an active restore can be cancelled.
    expect(screen.getAllByRole('button', { name: 'Annuler la restauration' })).toHaveLength(1)
    await user.click(screen.getByRole('button', { name: 'Annuler la restauration' }))
    await waitFor(() => {
      expect(callsTo(calls, 'POST', '/api/v1/databases/restores/r2/cancel')).toHaveLength(1)
    })
  })
})

describe('instance rules', () => {
  it('proposes the name the server proposes: <base>_restore_<date>, within 64 characters', () => {
    expect(defaultRestoreName('shop', new Date('2026-12-11T23:59:00Z'))).toBe('shop_restore_20261211')
    expect(defaultRestoreName('x'.repeat(64), new Date('2026-01-02T00:00:00Z'))).toHaveLength(64)
    expect(
      defaultRestoreName('x'.repeat(64), new Date('2026-01-02T00:00:00Z')).endsWith('_restore_20260102'),
    ).toBe(true)
  })

  it('sends the unused fields as null and a password only when typed', () => {
    const fields = toInstanceFields({
      ...emptyInstanceDraft,
      name: ' crm ',
      engine: 'mysql',
      mode: 'local',
      port: '3307',
      username: 'bk',
    })
    expect(fields).toEqual({
      name: 'crm',
      engine: 'mysql',
      mode: 'local',
      containerId: null,
      composeProject: null,
      host: null,
      port: 3307,
      username: 'bk',
      credentialsFromContainer: false,
      filePath: null,
    })
  })

  it('refuses what the server refuses', () => {
    const draft = {
      ...emptyInstanceDraft,
      name: 'a',
      mode: 'remote' as const,
      host: 'bad host',
      port: '70000',
      username: '-x',
    }
    expect(validateInstance(draft, false)).toEqual(expect.arrayContaining(['host', 'port', 'username']))
    expect(validateInstance({ ...emptyInstanceDraft, name: 'a', password: 'x' }, false)).toContain(
      'usernameRequired',
    )
    // Redis keeps a password without a user; a stored one is kept unless removed.
    expect(
      validateInstance({ ...emptyInstanceDraft, name: 'a', engine: 'redis', password: 'x' }, false),
    ).toEqual([])
    expect(validateInstance({ ...emptyInstanceDraft, name: 'a' }, true)).toContain('usernameRequired')
    expect(validateInstance({ ...emptyInstanceDraft, name: 'a', removePassword: true }, true)).toEqual([])
    expect(
      validateInstance(
        { ...emptyInstanceDraft, name: 'a', engine: 'sqlite', mode: 'local', filePath: 'x.db' },
        false,
      ),
    ).toContain('filePath')
  })
})
