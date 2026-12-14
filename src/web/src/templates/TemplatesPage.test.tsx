import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defaultBrand } from '@/brand/defaultBrand'
import i18n from '@/i18n'
import { destination, summary } from '@/test/agentsServer'
import { at } from '@/test/at'
import { renderApp, respond, stubApi, type RecordedCall } from '@/test/renderApp'
import type { JobTemplate } from './templatesApi'

const builtIn: JobTemplate = {
  id: '00000000-0000-4000-8000-0000000f4001',
  builtIn: true,
  key: 'docker-volumes',
  name: 'Docker volumes',
  description: 'The volumes of a Docker host, every night.',
  parameters: [{ name: 'dockerVolumesRoot', defaultValue: '/var/lib/docker/volumes' }],
  definition: {
    sources: [{ type: 'path', path: '{dockerVolumesRoot}' }],
    schedule: { cron: '0 2 * * *', timeZone: 'Europe/Paris', catchUp: true },
    retention: {
      keepLast: null,
      keepDaily: 7,
      keepWeekly: 4,
      keepMonthly: null,
      keepYearly: null,
      pruneMode: 'weekly',
    },
  },
  createdAt: null,
  updatedAt: null,
}

const own: JobTemplate = {
  id: 't-own',
  builtIn: false,
  key: null,
  name: 'Profil',
  description: 'Mon modèle',
  parameters: [{ name: 'user', defaultValue: null }],
  definition: { sources: [{ type: 'path', path: 'C:\\Users\\{user}' }] },
  createdAt: '2026-12-10T10:00:00Z',
  updatedAt: '2026-12-10T10:00:00Z',
}

interface Setup {
  role?: 'Admin' | 'Viewer'
  apply?: () => Response
}

function install({ role = 'Admin', apply }: Setup = {}): RecordedCall[] {
  const templates = [builtIn, own]
  return stubApi(({ method, url }) => {
    if (url === '/api/v1/branding') return respond(defaultBrand)
    if (url === '/api/v1/auth/me') {
      return respond({
        id: 'u',
        userName: 'alice',
        displayName: null,
        roles: [role],
        twoFactorEnabled: true,
        secondFactorVerified: true,
        insecureHttp: false,
      })
    }
    if (url === '/api/v1/job-templates' && method === 'GET') return respond(templates)
    if (url === '/api/v1/job-templates' && method === 'POST') return respond(own, 201)
    if (url.endsWith('/apply') && method === 'POST') return apply?.()
    if (url === '/api/v1/agents') return respond([summary('a1', 'web-01'), summary('a2', 'db-01')])
    if (url === '/api/v1/agent-groups') return respond([])
    if (url === '/api/v1/destinations') return respond([destination('d1', 'Drive')])
    return undefined
  })
}

describe('Job templates page (F40)', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('lists the built-in templates translated and read-only, then the tenant ones', async () => {
    install()
    renderApp('/admin/templates')
    const cards = await screen.findAllByTestId('template')
    expect(cards).toHaveLength(2)
    expect(within(at(cards, 0)).getByText('Volumes Docker')).toBeInTheDocument()
    expect(within(at(cards, 0)).getByText('Fourni')).toBeInTheDocument()
    // A built-in one is duplicated, never edited nor deleted.
    expect(within(at(cards, 0)).getByRole('button', { name: 'Dupliquer' })).toBeInTheDocument()
    expect(within(at(cards, 0)).queryByRole('button', { name: 'Modifier' })).toBeNull()
    expect(within(at(cards, 0)).queryByRole('button', { name: 'Supprimer' })).toBeNull()
    expect(within(at(cards, 1)).getByRole('button', { name: 'Supprimer' })).toBeInTheDocument()
    expect(within(at(cards, 1)).getByText('{user}')).toBeInTheDocument()
  })

  it('shows no action to a viewer', async () => {
    install({ role: 'Viewer' })
    renderApp('/admin/templates')
    await screen.findAllByTestId('template')
    expect(screen.queryByRole('button', { name: 'Appliquer' })).toBeNull()
    expect(screen.queryByRole('button', { name: 'Nouveau modèle' })).toBeNull()
  })

  it('creates a template and refuses an undeclared parameter before sending', async () => {
    const user = userEvent.setup()
    const calls = install()
    renderApp('/admin/templates')
    await user.click(await screen.findByRole('button', { name: 'Nouveau modèle' }))
    await user.type(screen.getByLabelText('Nom'), 'Profil')
    await user.type(screen.getByLabelText(/^Chemins/), 'C:\\Users\\{{user}')
    await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
    expect(await screen.findByText(/non déclarés : user/)).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'POST' && c.url === '/api/v1/job-templates')).toBe(false)

    await user.click(screen.getByRole('button', { name: 'Ajouter un paramètre' }))
    const row = screen.getByTestId('parameter-row')
    await user.type(within(row).getByLabelText('Nom'), 'user')
    await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
    await waitFor(() => {
      expect(calls.some((c) => c.method === 'POST' && c.url === '/api/v1/job-templates')).toBe(true)
    })
    const post = at(
      calls.filter((c) => c.method === 'POST' && c.url === '/api/v1/job-templates'),
      0,
    ).body as {
      name: string
      parameters: unknown
      definition: { sources: unknown }
    }
    expect(post.name).toBe('Profil')
    expect(post.parameters).toEqual([{ name: 'user', defaultValue: null }])
    expect(post.definition.sources).toEqual([{ type: 'path', path: 'C:\\Users\\{user}' }])
  })

  it('applies a template: a refusal lists the agents, nothing is created', async () => {
    const user = userEvent.setup()
    install({
      apply: () =>
        respond(
          {
            code: 'template_apply_refused',
            title: 'refused',
            failures: [{ agentId: 'a2', agentName: 'db-01', code: 'source_outside_roots', errors: null }],
          },
          409,
        ),
    })
    renderApp('/admin/templates')
    const cards = await screen.findAllByTestId('template')
    await user.click(within(at(cards, 1)).getByRole('button', { name: 'Appliquer' }))
    await user.click(await screen.findByRole('button', { name: 'Créer les jobs' }))
    // Nothing chosen yet: the form says what is missing.
    expect(screen.getByText('Choisissez au moins un agent.')).toBeInTheDocument()
    expect(screen.getByText('Cette valeur est obligatoire.')).toBeInTheDocument()

    await user.click(await screen.findByRole('checkbox', { name: /web-01/ }))
    await user.selectOptions(screen.getByLabelText('Destination'), 'd1')
    await user.type(screen.getByLabelText(/\{user\}/), 'alice')
    await user.click(screen.getByRole('button', { name: 'Créer les jobs' }))
    const refused = await screen.findByTestId('apply-refused')
    expect(refused).toHaveTextContent('db-01 : chemin hors des racines autorisées de l’agent')
  })

  it('applies a template: the repository password is shown once with the jobs created', async () => {
    const user = userEvent.setup()
    const calls = install({
      apply: () =>
        respond(
          {
            jobs: [{ id: 'j1', agentId: 'a1', name: 'Profil' }],
            repositories: [
              { agentId: 'a1', repositoryId: 'r1', path: 'BackupHub/web-01', password: 'S3cret-password' },
            ],
            failures: [],
          },
          201,
        ),
    })
    renderApp('/admin/templates')
    const cards = await screen.findAllByTestId('template')
    await user.click(within(at(cards, 1)).getByRole('button', { name: 'Appliquer' }))
    await user.click(await screen.findByRole('checkbox', { name: /web-01/ }))
    await user.selectOptions(screen.getByLabelText('Destination'), 'd1')
    await user.type(screen.getByLabelText(/\{user\}/), 'alice')
    await user.click(screen.getByRole('button', { name: 'Créer les jobs' }))

    expect(await screen.findByTestId('repository-password')).toHaveTextContent('S3cret-password')
    expect(screen.getByTestId('created-jobs')).toHaveTextContent('Profil')
    const post = at(
      calls.filter((c) => c.url.endsWith('/apply')),
      0,
    ).body as Record<string, unknown>
    expect(post).toMatchObject({
      agentIds: ['a1'],
      destinationId: 'd1',
      enabled: true,
      values: { user: 'alice' },
    })
  })
})
