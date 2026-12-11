import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import { detail, installAgentsApi, newServer, summary, job, type FakeAgentsServer } from '@/test/agentsServer'
import { container, containerId, databaseInstance, discovery } from '@/test/databasesServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { renderApp, type RecordedCall } from '@/test/renderApp'

const web = summary('a1', 'web-01')

const found = discovery('a1', {
  containers: [
    container(1, 'shop-db', { composeProject: 'shop', engineVersion: '11.4' }),
    container(2, 'cache', {
      image: 'redis:7.4',
      engine: 'redis',
      engineVersion: '7.4',
      port: 6379,
      hasCredentials: false,
    }),
  ],
  projects: [
    { name: 'shop', workingDir: '/srv/shop', runningContainers: 2 },
    { name: 'orphan', workingDir: null, runningContainers: 1 },
  ],
})

const callsTo = (calls: RecordedCall[], method: string, url: string) =>
  calls.filter((c) => c.method === method && c.url === url)

describe('Docker tab of an agent', () => {
  let server: FakeAgentsServer
  let calls: RecordedCall[]

  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    vi.stubGlobal('EventSource', FakeEventSource)
    server = newServer({
      agents: [detail(web, { allowedRoots: ['/srv'] })],
      destinations: [],
      jobs: [job('j1', 'Docs')],
    })
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  const open = () => {
    calls = installAgentsApi(server)
    return renderApp('/agents/a1?tab=docker')
  }

  it('asks to run the first discovery, then lists the containers and the projects', async () => {
    server.docker = {}
    const user = userEvent.setup()
    open()
    const empty = await screen.findByTestId('docker-empty')
    expect(empty).toHaveTextContent('docker.enabled')
    server.docker = { a1: found }
    await user.click(within(empty).getByRole('button', { name: 'Lancer la découverte' }))

    const rows = await screen.findAllByTestId('docker-container')
    expect(rows).toHaveLength(2)
    expect(callsTo(calls, 'POST', '/api/v1/agents/a1/docker/discover')).toHaveLength(1)
    const first = within(rows[0] ?? document.body)
    expect(first.getByText('shop-db')).toBeInTheDocument()
    expect(first.getByText('MariaDB')).toBeInTheDocument()
    expect(first.getByText('Détectés')).toBeInTheDocument()
    expect(within(rows[1] ?? document.body).getByText('Non exploitables')).toBeInTheDocument()
    const projects = screen.getAllByTestId('docker-project')
    expect(projects).toHaveLength(2)
    expect(within(projects[0] ?? document.body).getByText('/srv/shop')).toBeInTheDocument()
    expect(
      within(projects[0] ?? document.body).getByText('2 conteneurs en cours d’exécution'),
    ).toBeInTheDocument()
    expect(within(projects[1] ?? document.body).getByText('Dossier inconnu')).toBeInTheDocument()
    // A project without a known folder cannot be backed up.
    expect(screen.getByRole('link', { name: 'Sauvegarder le projet orphan' })).toHaveAttribute(
      'aria-disabled',
      'true',
    )
    expect(screen.getByRole('link', { name: 'Sauvegarder le projet shop' })).toHaveAttribute(
      'href',
      '/jobs?new=1&agent=a1&compose=shop',
    )
  })

  it('shows the last discovery with its age', async () => {
    server.docker = { a1: found }
    open()
    expect(await screen.findByTestId('docker-summary')).toHaveTextContent('Docker 29.0.1')
    expect(screen.getByRole('button', { name: 'Relancer la découverte' })).toBeEnabled()
  })

  it.each([
    ['docker_disabled', 409, /docker\.enabled/],
    ['agent_offline', 409, /hors ligne/],
    ['agent_timeout', 504, /pas répondu à temps/],
    ['agent_busy', 503, /occupé/],
    ['docker_error', 502, /Docker n’a pas pu être interrogé/],
  ])('explains the answer %s from its code', async (code, status, text) => {
    server.docker = {}
    server.discoverFailure = { status, code }
    const user = userEvent.setup()
    open()
    await user.click(await screen.findByRole('button', { name: 'Lancer la découverte' }))
    expect(await screen.findByRole('alert')).toHaveTextContent(text)
  })

  it('creates the instance of a container in one click, then opens the job editor with it', async () => {
    server.docker = { a1: found }
    const user = userEvent.setup()
    open()
    await user.click(await screen.findByRole('button', { name: 'Sauvegarder la base du conteneur shop-db' }))

    await waitFor(() => {
      expect(callsTo(calls, 'POST', '/api/v1/databases/from-discovery')).toHaveLength(1)
    })
    expect(callsTo(calls, 'POST', '/api/v1/databases/from-discovery')[0]?.body).toEqual({
      agentId: 'a1',
      containerId: containerId(1),
    })
    // No password anywhere: the instance reads the container's credentials when it dumps.
    expect(server.databases[0]).toMatchObject({
      name: 'shop-db',
      credentialsFromContainer: true,
      hasStoredPassword: false,
    })
    expect(await screen.findByRole('dialog', { name: 'Nouveau job' })).toBeInTheDocument()
    expect(screen.getByTestId('where')).toHaveTextContent('/jobs?new=1&agent=a1&database=db-1')
    // The instance is listed once the list is refreshed.
    await waitFor(() => {
      expect(screen.getByLabelText('Instance de la source de base 1')).toHaveValue('db-1')
    })
    expect(screen.getByLabelText('Agent')).toHaveValue('a1')
  })

  it('reuses the instance a container already has', async () => {
    server.docker = { a1: found }
    server.databases = [
      databaseInstance('db9', 'shop', { mode: 'dockerContainer', containerId: containerId(1) }),
    ]
    const user = userEvent.setup()
    open()
    const row = (await screen.findAllByTestId('docker-container'))[0] ?? document.body
    expect(await within(row).findByText('Instance « shop »')).toBeInTheDocument()
    await user.click(within(row).getByRole('button', { name: 'Sauvegarder la base du conteneur shop-db' }))
    expect(await screen.findByRole('dialog', { name: 'Nouveau job' })).toBeInTheDocument()
    expect(callsTo(calls, 'POST', '/api/v1/databases/from-discovery')).toHaveLength(0)
    expect(screen.getByTestId('where')).toHaveTextContent('database=db9')
  })

  it('says why an instance could not be created', async () => {
    server.docker = { a1: found }
    server.databases = [databaseInstance('db9', 'shop-db')]
    const user = userEvent.setup()
    open()
    await user.click(await screen.findByRole('button', { name: 'Sauvegarder la base du conteneur shop-db' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('porte déjà le nom de ce conteneur')
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('opens the job editor with the Compose project of a project', async () => {
    server.docker = { a1: found }
    const user = userEvent.setup()
    open()
    await user.click(await screen.findByRole('link', { name: 'Sauvegarder le projet shop' }))
    expect(await screen.findByRole('dialog', { name: 'Nouveau job' })).toBeInTheDocument()
    expect(await screen.findByLabelText('Projet de la source Compose 1')).toHaveValue('shop')
  })

  it('offers no action to a viewer', async () => {
    server.role = 'Viewer'
    server.docker = { a1: found }
    open()
    expect(await screen.findAllByTestId('docker-container')).toHaveLength(2)
    expect(screen.queryByRole('button', { name: /Sauvegarder la base/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('link', { name: /Sauvegarder le projet/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /découverte/ })).not.toBeInTheDocument()
  })

  it('tells a viewer a discovery is missing without a button', async () => {
    server.role = 'Viewer'
    open()
    expect(await screen.findByTestId('docker-empty')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Lancer la découverte' })).not.toBeInTheDocument()
  })

  it('is not offered on a phone', async () => {
    server.agents = [detail(summary('a1', 'tel', { os: 'android' }))]
    open()
    await screen.findByRole('heading', { name: 'tel' })
    expect(screen.queryByRole('tab', { name: 'Docker' })).not.toBeInTheDocument()
    expect(screen.queryByTestId('docker-tab')).not.toBeInTheDocument()
  })
})
