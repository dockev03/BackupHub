import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import {
  detail,
  fsEntry,
  installAgentsApi,
  newServer,
  summary,
  type FakeAgentsServer,
} from '@/test/agentsServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { renderApp, type RecordedCall } from '@/test/renderApp'
import { busyRetry } from './filesApi'
import { rowHeight } from './FileList'

const names = (count: number, prefix = 'file') =>
  Array.from({ length: count }, (_, i) => fsEntry(`${prefix}-${String(i).padStart(5, '0')}`))

const fsCalls = (calls: RecordedCall[], path: string) =>
  calls.filter(
    (c) => c.url.includes('/fs?') && new URL(c.url, 'https://x.test').searchParams.get('path') === path,
  )

describe('Files tab', () => {
  let server: FakeAgentsServer
  let calls: RecordedCall[]
  const original = { ...busyRetry }

  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    FakeEventSource.instances = []
    vi.stubGlobal('EventSource', FakeEventSource)
    server = newServer({
      agents: [detail(summary('a1', 'web-01'), { allowedRoots: ['/srv'] })],
      fsTree: {
        '': [fsEntry('/srv', 'directory')],
        '/srv': [
          fsEntry('data', 'directory'),
          fsEntry('notes.txt', 'file', { sizeBytes: 2048 }),
          fsEntry('secret.db', 'file', { readable: false }),
        ],
        '/srv/data': [fsEntry('a.log'), fsEntry('logs', 'directory')],
        '/srv/data/logs': [fsEntry('old.log')],
      },
    })
    calls = installAgentsApi(server)
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    Object.assign(busyRetry, original)
  })

  it('opens the tab on the list of roots, then browses with the breadcrumb', async () => {
    const user = userEvent.setup()
    renderApp('/agents/a1')
    await user.click(await screen.findByRole('tab', { name: 'Fichiers' }))

    expect(await screen.findByRole('button', { name: 'Ouvrir /srv' })).toBeInTheDocument()
    expect(screen.getByText(/aucun contenu de fichier n'est lu/)).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Ouvrir /srv' }))

    expect(await screen.findByText('notes.txt')).toBeInTheDocument()
    expect(screen.getByText('2 Ko')).toBeInTheDocument()
    expect(screen.getByTestId('where')).toHaveTextContent('?tab=files&path=%2Fsrv')
    await user.click(screen.getByRole('button', { name: 'Ouvrir data' }))
    expect(await screen.findByText('a.log')).toBeInTheDocument()

    const trail = within(screen.getByRole('navigation', { name: 'Chemin' }))
    expect(trail.getByText('data')).toHaveAttribute('aria-current', 'page')
    await user.click(trail.getByRole('button', { name: '/srv' }))
    expect(await screen.findByText('notes.txt')).toBeInTheDocument()
    await user.click(trail.getByRole('button', { name: 'Racines' }))
    expect(await screen.findByRole('button', { name: 'Ouvrir /srv' })).toBeInTheDocument()
  })

  it('reopens at the folder named by the URL', async () => {
    renderApp('/agents/a1?tab=files&path=%2Fsrv%2Fdata')

    expect(await screen.findByText('a.log')).toBeInTheDocument()
    expect(screen.getByRole('tab', { name: 'Fichiers' })).toHaveAttribute('aria-selected', 'true')
  })

  it('loads the tree one level at a time, only when a branch is opened', async () => {
    const user = userEvent.setup()
    renderApp('/agents/a1?tab=files')
    const tree = within(await screen.findByRole('tree', { name: 'Racines autorisées' }))
    await screen.findByRole('button', { name: 'Ouvrir /srv' })

    expect(fsCalls(calls, '/srv')).toHaveLength(0)
    await user.click(tree.getByRole('button', { name: 'Déplier /srv' }))
    expect(await tree.findByRole('button', { name: 'data' })).toBeInTheDocument()
    expect(tree.queryByText('notes.txt')).not.toBeInTheDocument()
    expect(fsCalls(calls, '/srv/data')).toHaveLength(0)
    await user.click(tree.getByRole('button', { name: 'data' }))
    expect(await screen.findByText('a.log')).toBeInTheDocument()
    expect(await tree.findByRole('button', { name: 'logs' })).toBeInTheDocument()
  })

  it('shows an unreadable entry, greyed and not selectable, without hiding the rest', async () => {
    renderApp('/agents/a1?tab=files&path=%2Fsrv')

    expect(await screen.findByText('notes.txt')).toBeInTheDocument()
    expect(screen.getByText('secret.db')).toBeInTheDocument()
    expect(screen.getByRole('checkbox', { name: 'Sélectionner secret.db' })).toBeDisabled()
    expect(screen.getByRole('img', { name: /Illisible/ })).toBeInTheDocument()
    expect(screen.getByRole('checkbox', { name: 'Sélectionner notes.txt' })).toBeEnabled()
  })

  it('reads the next page with the token of the one before, until the last', async () => {
    const user = userEvent.setup()
    server.fsTree['/srv/big'] = names(450)
    renderApp('/agents/a1?tab=files&path=%2Fsrv%2Fbig')

    expect(await screen.findByText('200 éléments chargés')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Afficher la suite' }))
    expect(await screen.findByText('400 éléments chargés')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Afficher la suite' }))
    expect(await screen.findByText('450 éléments chargés')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Afficher la suite' })).not.toBeInTheDocument()

    const tokens = fsCalls(calls, '/srv/big').map((c) =>
      new URL(c.url, 'https://x.test').searchParams.get('pageToken'),
    )
    expect(tokens).toEqual([null, '200', '400'])
  })

  it('asks for the next page by itself when the end of the loaded rows comes into view', async () => {
    server.fsTree['/srv/big'] = names(1000)
    renderApp('/agents/a1?tab=files&path=%2Fsrv%2Fbig')
    const scroller = await screen.findByTestId('file-scroller')
    await screen.findByText('200 éléments chargés')
    expect(fsCalls(calls, '/srv/big')).toHaveLength(1)

    fireEvent.scroll(scroller, { target: { scrollTop: rowHeight * 170 } })

    expect(await screen.findByText('400 éléments chargés')).toBeInTheDocument()
  })

  it('keeps a folder of more than 10 000 entries light: only the rows in view are drawn', async () => {
    server.fsPageSize = 20_000
    server.fsTree['/srv/huge'] = names(10_050)
    renderApp('/agents/a1?tab=files&path=%2Fsrv%2Fhuge')
    const scroller = await screen.findByTestId('file-scroller')

    expect(await screen.findByText('file-00000')).toBeInTheDocument()
    expect(screen.getByText(/^10\s?050 éléments chargés$/)).toBeInTheDocument()
    expect(screen.getAllByRole('row').length).toBeLessThan(60)
    expect(screen.getByRole('table')).toHaveAttribute('aria-rowcount', '10051')

    fireEvent.scroll(scroller, { target: { scrollTop: rowHeight * 5000 } })

    expect(await screen.findByText('file-05000')).toBeInTheDocument()
    expect(screen.queryByText('file-00000')).not.toBeInTheDocument()
    expect(screen.getAllByRole('row').length).toBeLessThan(60)
  })

  describe('errors, worded from the `code` of the problem', () => {
    it.each([
      [409, 'agent_offline', 'Agent hors ligne'],
      [504, 'agent_timeout', "L'agent ne répond pas"],
      [403, 'forbidden_path', 'Hors des racines autorisées'],
      [404, 'path_not_found', 'Dossier introuvable'],
      [400, 'invalid_path', 'Chemin invalide'],
      [502, 'agent_error', 'Lecture impossible'],
    ])('%i %s shows "%s"', async (status, code, title) => {
      server.fsErrors['/srv/x'] = { status, code }
      renderApp('/agents/a1?tab=files&path=%2Fsrv%2Fx')

      expect(await screen.findByRole('heading', { name: title })).toBeInTheDocument()
      expect(screen.getByRole('alert')).toHaveAttribute('data-fs-state')
    })

    it('does not wait forever on an agent that is offline: the answer is shown at once with a way to try again', async () => {
      const user = userEvent.setup()
      server.fsErrors['/srv/x'] = { status: 409, code: 'agent_offline' }
      renderApp('/agents/a1?tab=files&path=%2Fsrv%2Fx')
      await screen.findByRole('heading', { name: 'Agent hors ligne' })

      delete server.fsErrors['/srv/x']
      server.fsTree['/srv/x'] = [fsEntry('back.txt')]
      await user.click(screen.getByRole('button', { name: 'Réessayer' }))

      expect(await screen.findByText('back.txt')).toBeInTheDocument()
    })

    it('resumes by itself when the agent comes back online', async () => {
      server.agents = [detail(summary('a1', 'web-01', { presence: 'Offline' }), { allowedRoots: ['/srv'] })]
      server.fsErrors['/srv'] = { status: 409, code: 'agent_offline' }
      renderApp('/agents/a1?tab=files&path=%2Fsrv')
      await screen.findByRole('heading', { name: 'Agent hors ligne' })

      delete server.fsErrors['/srv']
      const agent = server.agents[0]
      if (agent !== undefined) agent.summary.presence = 'Online'
      FakeEventSource.instances[0]?.emit('agent', {
        agentId: 'a1',
        state: 'online',
        at: new Date().toISOString(),
      })

      expect(await screen.findByText('notes.txt')).toBeInTheDocument()
    })

    it('asks a busy agent again, then says so once it gave up', async () => {
      busyRetry.delayMs = 5
      busyRetry.attempts = 2
      server.fsErrors['/srv/x'] = { status: 503, code: 'agent_busy' }
      renderApp('/agents/a1?tab=files&path=%2Fsrv%2Fx')

      expect(await screen.findByRole('heading', { name: 'Agent occupé' })).toBeInTheDocument()
      expect(fsCalls(calls, '/srv/x')).toHaveLength(3)
    })

    it('goes back to the roots from a forbidden folder, and to the parent from a missing one', async () => {
      const user = userEvent.setup()
      server.fsErrors['/srv/x'] = { status: 403, code: 'forbidden_path' }
      renderApp('/agents/a1?tab=files&path=%2Fsrv%2Fx')
      await user.click(await screen.findByRole('button', { name: 'Revenir aux racines' }))
      expect(await screen.findByRole('button', { name: 'Ouvrir /srv' })).toBeInTheDocument()
    })

    it('climbs one folder from a folder that no longer exists', async () => {
      const user = userEvent.setup()
      renderApp('/agents/a1?tab=files&path=%2Fsrv%2Fgone')
      await user.click(await screen.findByRole('button', { name: 'Remonter au dossier parent' }))
      expect(await screen.findByText('notes.txt')).toBeInTheDocument()
    })
  })

  it('offers no "show more" in the tree once a page holds files: folders come first, none is left', async () => {
    server.fsTree['/srv/big'] = names(450)
    server.fsTree['/srv'] = [fsEntry('big', 'directory')]
    renderApp('/agents/a1?tab=files&path=%2Fsrv%2Fbig')
    await screen.findByText('200 éléments chargés')
    const tree = within(screen.getByRole('tree', { name: 'Racines autorisées' }))

    // The current folder is on the trail: the tree opened it by itself.
    expect(await tree.findByRole('button', { name: 'Replier big' })).toBeInTheDocument()
    // The list below does offer more (450 entries), the tree does not (no folder in it).
    expect(screen.getByRole('button', { name: 'Afficher la suite' })).toBeInTheDocument()
    expect(tree.queryByRole('button', { name: 'Afficher la suite' })).not.toBeInTheDocument()
  })

  it('says a folder is empty, and an agent without roots has nothing to browse', async () => {
    server.fsTree['/srv/empty'] = []
    renderApp('/agents/a1?tab=files&path=%2Fsrv%2Fempty')

    expect(await screen.findByText('Ce dossier est vide.')).toBeInTheDocument()
  })

  it('warns that the list may be stale when the agent went offline but the folder is loaded', async () => {
    server.agents = [detail(summary('a1', 'web-01', { presence: 'Offline' }), { allowedRoots: ['/srv'] })]
    renderApp('/agents/a1?tab=files&path=%2Fsrv')

    expect(await screen.findByText('notes.txt')).toBeInTheDocument()
    expect(screen.getByText(/peut ne plus être à jour/)).toBeInTheDocument()
  })

  describe('selection', () => {
    it('is kept while moving between folders and tabs, and leaves a covered path alone', async () => {
      const user = userEvent.setup()
      renderApp('/agents/a1?tab=files&path=%2Fsrv')
      await user.click(await screen.findByRole('checkbox', { name: 'Sélectionner notes.txt' }))
      await user.click(screen.getByRole('checkbox', { name: 'Sélectionner data' }))

      const panel = within(screen.getByRole('region', { name: 'Sélection' }))
      expect(panel.getByText('2 éléments sélectionnés')).toBeInTheDocument()
      expect(panel.getByText('/srv/notes.txt')).toBeInTheDocument()
      expect(panel.getByText('/srv/data')).toBeInTheDocument()

      await user.click(screen.getByRole('button', { name: 'Ouvrir data' }))
      const included = await screen.findByRole('checkbox', { name: 'Sélectionner a.log' })
      expect(included).toBeChecked()
      expect(included).toBeDisabled()
      expect(screen.getAllByText('Inclus par un dossier sélectionné').length).toBeGreaterThan(0)

      await user.click(screen.getByRole('tab', { name: 'Aperçu' }))
      expect(await screen.findByText('Informations')).toBeInTheDocument()
      await user.click(screen.getByRole('tab', { name: 'Fichiers' }))
      expect(await screen.findByText('2 éléments sélectionnés')).toBeInTheDocument()
    })

    it('offers an administrator to create a job with the selection', async () => {
      const user = userEvent.setup()
      renderApp('/agents/a1?tab=files&path=%2Fsrv')
      const panel = () => within(screen.getByRole('region', { name: 'Sélection' }))
      await screen.findByRole('checkbox', { name: 'Sélectionner notes.txt' })
      expect(
        panel().queryByRole('link', { name: 'Créer un job avec cette sélection' }),
      ).not.toBeInTheDocument()
      await user.click(screen.getByRole('checkbox', { name: 'Sélectionner notes.txt' }))
      await user.click(screen.getByRole('checkbox', { name: 'Sélectionner data' }))
      const link = await waitFor(() =>
        panel().getByRole('link', { name: 'Créer un job avec cette sélection' }),
      )
      expect(link).toHaveAttribute(
        'href',
        '/jobs?new=1&agent=a1&source=%2Fsrv%2Fnotes.txt&source=%2Fsrv%2Fdata',
      )
    })

    it('drops one item or all from the panel, which unticks the list', async () => {
      const user = userEvent.setup()
      renderApp('/agents/a1?tab=files&path=%2Fsrv')
      await user.click(await screen.findByRole('checkbox', { name: 'Sélectionner notes.txt' }))
      await user.click(screen.getByRole('button', { name: 'Retirer /srv/notes.txt de la sélection' }))

      expect(screen.getByRole('checkbox', { name: 'Sélectionner notes.txt' })).not.toBeChecked()
      await user.click(screen.getByRole('checkbox', { name: 'Sélectionner data' }))
      await user.click(screen.getByRole('button', { name: 'Tout désélectionner' }))
      expect(screen.getByRole('checkbox', { name: 'Sélectionner data' })).not.toBeChecked()
    })
  })

  it('has no Files tab for a phone', async () => {
    server.agents = [detail(summary('a1', 'phone', { os: 'android' }), { allowedRoots: [] })]
    renderApp('/agents/a1?tab=files')

    expect(await screen.findByRole('heading', { name: 'phone' })).toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: 'Fichiers' })).not.toBeInTheDocument()
    expect(screen.getByText('Informations')).toBeInTheDocument()
  })

  it('does not browse a revoked agent', async () => {
    server.agents = [detail(summary('a1', 'web-01', { presence: 'Revoked' }), { allowedRoots: ['/srv'] })]
    renderApp('/agents/a1?tab=files')

    expect(await screen.findByText(/Cet agent est révoqué/)).toBeInTheDocument()
    await waitFor(() => {
      expect(calls.some((c) => c.url.includes('/fs?'))).toBe(false)
    })
  })

  it('browses Windows paths with backslashes', async () => {
    const user = userEvent.setup()
    server.agents = [detail(summary('a1', 'pc', { os: 'windows' }), { allowedRoots: ['D:\\'] })]
    server.fsTree = {
      '': [fsEntry('D:\\', 'directory')],
      'D:\\': [fsEntry('Photos', 'directory')],
      'D:\\Photos': [fsEntry('a.jpg')],
    }
    renderApp('/agents/a1?tab=files&path=D%3A%5C')
    await user.click(await screen.findByRole('button', { name: 'Ouvrir Photos' }))

    expect(await screen.findByText('a.jpg')).toBeInTheDocument()
    await user.click(screen.getByRole('checkbox', { name: 'Sélectionner a.jpg' }))
    expect(screen.getByText('D:\\Photos\\a.jpg')).toBeInTheDocument()
  })
})
