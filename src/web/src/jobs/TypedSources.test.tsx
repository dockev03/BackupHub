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
import { databaseInstance, discovery } from '@/test/databasesServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { renderApp, type RecordedCall } from '@/test/renderApp'
import { toDatabaseSources, validateTypedSources, databaseNames, newDatabaseDraft } from './typedSources'

const callsTo = (calls: RecordedCall[], method: string, url: string) =>
  calls.filter((c) => c.method === method && c.url === url)

function seeded(overrides: Partial<FakeAgentsServer> = {}): FakeAgentsServer {
  return newServer({
    agents: [detail(summary('a1', 'web-01'), { allowedRoots: ['/srv'] }), detail(summary('a2', 'autre'))],
    destinations: [destination('d1', 'Drive principal')],
    databases: [
      databaseInstance('db1', 'prod', { engine: 'postgresql' }),
      databaseInstance('db2', 'cache', { engine: 'redis', hasStoredPassword: false }),
      databaseInstance('db3', 'ailleurs', { agentId: 'a2' }),
    ],
    docker: {
      a1: discovery('a1', {
        projects: [
          { name: 'shop', workingDir: '/srv/shop', runningContainers: 2 },
          { name: 'blog', workingDir: '/srv/blog', runningContainers: 1 },
        ],
      }),
    },
    ...overrides,
  })
}

describe('Typed sources of a job', () => {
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

  async function openNew() {
    calls = installAgentsApi(server)
    const user = userEvent.setup()
    renderApp('/jobs')
    await user.click((await screen.findAllByRole('button', { name: 'Nouveau job' }))[0] ?? document.body)
    const dialog = within(await screen.findByRole('dialog', { name: 'Nouveau job' }))
    await user.type(dialog.getByLabelText('Nom'), 'Stack')
    await user.selectOptions(dialog.getByLabelText('Agent'), 'a1')
    await user.selectOptions(dialog.getByLabelText('Destination'), 'd1')
    return { user, dialog }
  }

  it('creates a job with databases, a Compose project and the stop of a project', async () => {
    const { user, dialog } = await openNew()

    // Only the instances of the chosen agent are offered.
    await waitFor(() => {
      expect(dialog.getByRole('button', { name: 'Ajouter une base de données' })).toBeEnabled()
    })
    await user.click(dialog.getByRole('button', { name: 'Ajouter une base de données' }))
    const instance = dialog.getByLabelText('Instance de la source de base 1')
    expect(within(instance).queryByRole('option', { name: /ailleurs/ })).not.toBeInTheDocument()
    await user.selectOptions(instance, 'db1')
    await user.type(dialog.getByLabelText('Bases de la source 1 (vide : toutes)'), 'shop, crm  shop')

    await user.click(dialog.getByRole('button', { name: 'Ajouter un projet Compose' }))
    await user.selectOptions(dialog.getByLabelText('Projet de la source Compose 1'), 'shop')
    await user.click(dialog.getByLabelText('Inclure les fichiers .env (source 1)'))

    await user.click(dialog.getByLabelText('Arrêter un projet Compose pendant la sauvegarde'))
    await user.selectOptions(dialog.getByLabelText('Projet à arrêter'), 'shop')
    const seconds = dialog.getByLabelText('Durée d’arrêt maximale (secondes)')
    expect(seconds).toHaveValue(1800)
    await user.clear(seconds)
    await user.type(seconds, '900')

    await user.click(dialog.getByRole('button', { name: 'Créer le job' }))
    await waitFor(() => {
      expect(callsTo(calls, 'POST', '/api/v1/jobs')).toHaveLength(1)
    })
    const body = callsTo(calls, 'POST', '/api/v1/jobs')[0]?.body as Record<string, unknown>
    expect(body['sources']).toEqual([
      { type: 'database', instanceId: 'db1', databases: ['shop', 'crm'] },
      { type: 'compose', project: 'shop', includeEnvFiles: false },
    ])
    expect(body['dockerConsistency']).toEqual({ project: 'shop', maxStopSeconds: 900 })
  })

  it('needs no path when the job has another source', async () => {
    const { user, dialog } = await openNew()
    await waitFor(() => {
      expect(dialog.getByRole('button', { name: 'Ajouter une base de données' })).toBeEnabled()
    })
    await user.click(dialog.getByRole('button', { name: 'Créer le job' }))
    expect(await dialog.findByText('Indiquez au moins une source.')).toBeInTheDocument()
    await user.click(dialog.getByRole('button', { name: 'Ajouter une base de données' }))
    await user.selectOptions(dialog.getByLabelText('Instance de la source de base 1'), 'db1')
    await user.click(dialog.getByRole('button', { name: 'Créer le job' }))
    await waitFor(() => {
      expect(callsTo(calls, 'POST', '/api/v1/jobs')).toHaveLength(1)
    })
  })

  it('refuses what the server refuses, before sending anything', async () => {
    const { user, dialog } = await openNew()
    await waitFor(() => {
      expect(dialog.getByRole('button', { name: 'Ajouter une base de données' })).toBeEnabled()
    })
    await user.type(dialog.getByLabelText('Sources'), '/srv/docs')
    await user.click(dialog.getByRole('button', { name: 'Ajouter une base de données' }))
    await user.click(dialog.getByRole('button', { name: 'Créer le job' }))
    expect(
      await dialog.findByText('Choisissez une instance pour chaque source de base de données.'),
    ).toBeInTheDocument()

    await user.selectOptions(dialog.getByLabelText('Instance de la source de base 1'), 'db1')
    await user.type(dialog.getByLabelText('Bases de la source 1 (vide : toutes)'), '-bad')
    await user.click(dialog.getByRole('button', { name: 'Créer le job' }))
    expect(await dialog.findByText(/Un nom de base ne contient que des lettres/)).toBeInTheDocument()

    await user.click(dialog.getByRole('button', { name: 'Ajouter une base de données' }))
    await user.selectOptions(dialog.getByLabelText('Instance de la source de base 2'), 'db1')
    await user.click(dialog.getByRole('button', { name: 'Créer le job' }))
    expect(await dialog.findByText(/Une instance ne peut apparaître qu’une fois/)).toBeInTheDocument()

    await user.click(dialog.getByLabelText('Arrêter un projet Compose pendant la sauvegarde'))
    await user.selectOptions(dialog.getByLabelText('Projet à arrêter'), 'blog')
    await user.clear(dialog.getByLabelText('Durée d’arrêt maximale (secondes)'))
    await user.type(dialog.getByLabelText('Durée d’arrêt maximale (secondes)'), '10')
    await user.click(dialog.getByRole('button', { name: 'Créer le job' }))
    expect(
      await dialog.findByText('La durée d’arrêt maximale va de 60 à 21600 secondes.'),
    ).toBeInTheDocument()
    expect(callsTo(calls, 'POST', '/api/v1/jobs')).toHaveLength(0)
  })

  it('lists no database for a Redis or SQLite instance, saved whole', async () => {
    const { user, dialog } = await openNew()
    await waitFor(() => {
      expect(dialog.getByRole('button', { name: 'Ajouter une base de données' })).toBeEnabled()
    })
    await user.click(dialog.getByRole('button', { name: 'Ajouter une base de données' }))
    await user.selectOptions(dialog.getByLabelText('Instance de la source de base 1'), 'db2')
    expect(
      dialog.getByText('Cette instance est sauvegardée en entier, en un seul snapshot.'),
    ).toBeInTheDocument()
    expect(dialog.queryByLabelText('Bases de la source 1 (vide : toutes)')).not.toBeInTheDocument()
    await user.click(dialog.getByRole('button', { name: 'Créer le job' }))
    await waitFor(() => {
      expect(callsTo(calls, 'POST', '/api/v1/jobs')).toHaveLength(1)
    })
    expect((callsTo(calls, 'POST', '/api/v1/jobs')[0]?.body as { sources: unknown[] }).sources).toEqual([
      { type: 'database', instanceId: 'db2', databases: [] },
    ])
  })

  it('guides to the Docker tab when the agent has no discovery, and to the Databases page without an instance', async () => {
    server.docker = {}
    server.databases = []
    const { dialog } = await openNew()
    expect(await dialog.findByText(/Aucune découverte Docker pour cet agent/)).toBeInTheDocument()
    expect(dialog.getByRole('link', { name: 'Ouvrir l’onglet Docker' })).toHaveAttribute(
      'href',
      '/agents/a1?tab=docker',
    )
    expect(dialog.getByRole('link', { name: 'Ouvrir la page Bases' })).toHaveAttribute('href', '/databases')
    expect(dialog.getByRole('button', { name: 'Ajouter un projet Compose' })).toBeDisabled()
    expect(dialog.getByRole('button', { name: 'Ajouter une base de données' })).toBeDisabled()
  })

  it('forgets the typed sources when the agent changes: they belong to an agent', async () => {
    const { user, dialog } = await openNew()
    await waitFor(() => {
      expect(dialog.getByRole('button', { name: 'Ajouter une base de données' })).toBeEnabled()
    })
    await user.click(dialog.getByRole('button', { name: 'Ajouter une base de données' }))
    await user.selectOptions(dialog.getByLabelText('Instance de la source de base 1'), 'db1')
    await user.selectOptions(dialog.getByLabelText('Agent'), 'a2')
    expect(dialog.queryByLabelText('Instance de la source de base 1')).not.toBeInTheDocument()
  })

  it('edits the sources of an existing job instead of sending them back untouched', async () => {
    server.jobs = [
      job('j7', 'Stack', {
        sources: [
          { type: 'path', path: '/srv/volumes' },
          { type: 'database', instanceId: 'db1', databases: ['shop'] },
          { type: 'compose', project: 'shop', includeEnvFiles: true },
        ],
        dockerConsistency: { project: 'shop', maxStopSeconds: 900 },
      }),
    ]
    calls = installAgentsApi(server)
    const user = userEvent.setup()
    renderApp('/jobs')
    const card = within(await screen.findByTestId('job-card'))
    // The card shows the typed sources in words.
    expect(await card.findByTestId('job-databases')).toHaveTextContent('prod : shop')
    expect(card.getByTestId('job-compose')).toHaveTextContent('shop')
    expect(card.getByTestId('job-consistency')).toHaveTextContent('Arrête « shop » (au plus 900 s)')

    await user.click(card.getByRole('button', { name: 'Modifier le job Stack' }))
    const dialog = within(await screen.findByRole('dialog', { name: 'Modifier le job' }))
    await waitFor(() => {
      expect(dialog.getByLabelText('Instance de la source de base 1')).toHaveValue('db1')
    })
    expect(dialog.getByLabelText('Bases de la source 1 (vide : toutes)')).toHaveValue('shop')
    await user.click(dialog.getByRole('button', { name: 'Retirer la source Compose 1' }))
    await user.click(dialog.getByLabelText('Arrêter un projet Compose pendant la sauvegarde'))
    await user.clear(dialog.getByLabelText('Bases de la source 1 (vide : toutes)'))
    await user.click(dialog.getByRole('button', { name: 'Enregistrer' }))
    await waitFor(() => {
      expect(callsTo(calls, 'PUT', '/api/v1/jobs/j7')).toHaveLength(1)
    })
    const body = callsTo(calls, 'PUT', '/api/v1/jobs/j7')[0]?.body as Record<string, unknown>
    expect(body['sources']).toEqual([
      { type: 'path', path: '/srv/volumes' },
      { type: 'database', instanceId: 'db1', databases: [] },
    ])
    expect(body['dockerConsistency']).toBeNull()
  })

  it.each([
    ['database_instance_unknown', /instance de base n’existe pas/],
    ['compose_project_unknown', /absent de la dernière découverte/],
  ])('explains the server answer %s', async (code, text) => {
    server.jobs = []
    const { user, dialog } = await openNew()
    await user.type(dialog.getByLabelText('Sources'), '/srv/docs')
    // The fake answers a creation with 201: replace it by a refusal.
    const original = fetch
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) =>
        url === '/api/v1/jobs' && init?.method === 'POST'
          ? Promise.resolve(
              new Response(JSON.stringify({ title: 'x', code }), {
                status: 400,
                headers: { 'Content-Type': 'application/json' },
              }),
            )
          : original(url, init),
      ),
    )
    await user.click(dialog.getByRole('button', { name: 'Créer le job' }))
    expect(await dialog.findByRole('alert')).toHaveTextContent(text)
  })
})

describe('typed source rules', () => {
  it('reads database names separated by commas, blanks or semicolons, once each', () => {
    expect(databaseNames('shop, crm;shop\n erp ')).toEqual(['shop', 'crm', 'erp'])
    expect(databaseNames('  ')).toEqual([])
  })

  it('sends an empty list for "all databases"', () => {
    expect(toDatabaseSources([{ ...newDatabaseDraft('db1'), databasesText: '' }])).toEqual([
      { type: 'database', instanceId: 'db1', databases: [] },
    ])
  })

  it('finds every issue once', () => {
    const issues = validateTypedSources(
      [
        { key: 'a', instanceId: '', databasesText: '' },
        { key: 'b', instanceId: 'x', databasesText: '-bad' },
        { key: 'c', instanceId: 'x', databasesText: '' },
        { key: 'd', instanceId: 'r', databasesText: 'shop' },
      ],
      [
        { key: 'e', project: '', includeEnvFiles: true },
        { key: 'f', project: 'p', includeEnvFiles: true },
        { key: 'g', project: 'p', includeEnvFiles: true },
      ],
      { project: '', maxStopSeconds: '59' },
      (id) => (id === 'r' ? 'redis' : 'mysql'),
    )
    expect(issues.sort()).toEqual(
      [
        'databaseInstance',
        'databaseDuplicate',
        'databaseName',
        'databaseWhole',
        'composeProject',
        'composeDuplicate',
        'consistencyProject',
        'consistencySeconds',
      ].sort(),
    )
  })
})
