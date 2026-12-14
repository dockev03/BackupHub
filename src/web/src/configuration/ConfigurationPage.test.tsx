import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defaultBrand } from '@/brand/defaultBrand'
import i18n from '@/i18n'
import { summary } from '@/test/agentsServer'
import { at } from '@/test/at'
import { renderApp, respond, stubApi, type RecordedCall } from '@/test/renderApp'
import type { ImportPreview } from './configurationApi'

const passphrase = 'correct horse battery'

const preview = (overrides: Partial<ImportPreview> = {}): ImportPreview => ({
  exportedAt: '2026-12-14T10:00:00Z',
  includesSecrets: true,
  mode: 'Merge',
  agents: [
    {
      sourceId: 'src-1',
      name: 'old-web',
      hostname: 'old-web',
      targetId: null,
      match: 'Unresolved',
      candidates: ['a2'],
    },
  ],
  items: [
    {
      kind: 'job',
      key: 'Documents',
      sourceId: 'j1',
      targetId: null,
      action: 'Add',
      fields: [],
      reason: null,
    },
    {
      kind: 'destination',
      key: 'Drive',
      sourceId: 'd1',
      targetId: 'd9',
      action: 'Update',
      fields: ['rootFolder', 'secret'],
      reason: null,
    },
    {
      kind: 'job',
      key: 'Orphan',
      sourceId: 'j2',
      targetId: null,
      action: 'Skip',
      fields: [],
      reason: 'agent_unresolved',
    },
    {
      kind: 'channel',
      key: 'Mail',
      sourceId: 'c1',
      targetId: 'c1',
      action: 'Unchanged',
      fields: [],
      reason: null,
    },
  ],
  counts: { added: 1, updated: 1, unchanged: 1, deleted: 0, skipped: 1, conflicts: 0 },
  canApply: true,
  fingerprint: 'fp-1',
  ...overrides,
})

interface Answers {
  previewAnswer?: (call: RecordedCall) => Response
  importAnswer?: (call: RecordedCall) => Response
  exportAnswer?: (call: RecordedCall) => Response
}

function install(answers: Answers = {}): RecordedCall[] {
  return stubApi((call) => {
    const { method, url } = call
    if (url === '/api/v1/branding') return respond(defaultBrand)
    if (url === '/api/v1/auth/me') {
      return respond({
        id: 'u',
        userName: 'alice',
        displayName: null,
        roles: ['Admin'],
        twoFactorEnabled: true,
        secondFactorVerified: true,
        insecureHttp: false,
      })
    }
    if (url === '/api/v1/agents') return respond([summary('a1', 'web-01'), summary('a2', 'old-web')])
    if (method === 'POST' && url === '/api/v1/configuration/export') {
      return (
        answers.exportAnswer?.(call) ??
        new Response('bhcfg', {
          status: 200,
          headers: { 'Content-Disposition': 'attachment; filename=configuration-20261214-1000.bhcfg' },
        })
      )
    }
    if (method === 'POST' && url === '/api/v1/configuration/import/preview') {
      return answers.previewAnswer?.(call) ?? respond(preview())
    }
    if (method === 'POST' && url === '/api/v1/configuration/import') {
      return answers.importAnswer?.(call) ?? respond(preview())
    }
    return undefined
  })
}

const cardOf = async (title: string) => {
  const card = (await screen.findByRole('heading', { name: title })).closest('article')
  if (card === null) throw new Error(`No card ${title}`)
  return within(card)
}

async function analyse(user: ReturnType<typeof userEvent.setup>) {
  const card = await cardOf('Importer')
  await user.upload(
    card.getByLabelText(/Fichier de configuration/),
    new File(['bhcfg-bytes'], 'configuration.bhcfg', { type: 'application/octet-stream' }),
  )
  await user.type(card.getByLabelText('Phrase de passe'), passphrase)
  await user.click(card.getByRole('button', { name: 'Analyser le fichier' }))
  await screen.findByTestId('import-preview')
}

describe('Administration > Configuration (F45)', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    vi.stubGlobal(
      'URL',
      Object.assign(URL, { createObjectURL: vi.fn(() => 'blob:x'), revokeObjectURL: vi.fn() }),
    )
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined)
  })
  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  it('exports without secrets: no code asked, the file is downloaded, the passphrase cleared', async () => {
    const user = userEvent.setup()
    const calls = install()
    renderApp('/admin/configuration')
    const card = await cardOf('Exporter')
    await user.type(card.getByLabelText('Phrase de passe'), passphrase)
    await user.type(card.getByLabelText('Confirmer la phrase de passe'), passphrase)
    expect(card.queryByLabelText(/Code de l’application/)).toBeNull()
    await user.click(card.getByRole('button', { name: 'Exporter la configuration' }))

    expect(await card.findByText(/configuration-20261214-1000.bhcfg/)).toBeInTheDocument()
    const post = at(
      calls.filter((c) => c.url.endsWith('/export')),
      0,
    )
    expect(post.body).toEqual({ passphrase, includeSecrets: false })
    expect(card.getByLabelText('Phrase de passe')).toHaveValue('')
  })

  it('refuses two different passphrases and a short one before sending', async () => {
    const user = userEvent.setup()
    const calls = install()
    renderApp('/admin/configuration')
    const card = await cardOf('Exporter')
    await user.type(card.getByLabelText('Phrase de passe'), 'court')
    await user.type(card.getByLabelText('Confirmer la phrase de passe'), 'autre')
    await user.click(card.getByRole('button', { name: 'Exporter la configuration' }))
    expect(card.getByText(/12 caractères au moins\.$/)).toBeInTheDocument()
    expect(card.getByText('Les deux phrases de passe diffèrent.')).toBeInTheDocument()
    expect(calls.some((c) => c.url.endsWith('/export'))).toBe(false)
  })

  it('exports with secrets: warns, needs the TOTP code, and forgets a refused code', async () => {
    const user = userEvent.setup()
    const calls = install({
      exportAnswer: () => respond({ title: 'Invalid code.', code: 'invalid_code' }, 400),
    })
    renderApp('/admin/configuration')
    const card = await cardOf('Exporter')
    await user.type(card.getByLabelText('Phrase de passe'), passphrase)
    await user.type(card.getByLabelText('Confirmer la phrase de passe'), passphrase)
    await user.click(card.getByRole('checkbox', { name: 'Inclure les secrets' }))
    expect(card.getByTestId('secrets-warning')).toBeInTheDocument()

    await user.click(card.getByRole('button', { name: 'Exporter la configuration' }))
    expect(calls.some((c) => c.url.endsWith('/export'))).toBe(false)

    await user.type(card.getByLabelText(/Code de l’application/), '123 456')
    await user.click(card.getByRole('button', { name: 'Exporter la configuration' }))
    expect(await card.findByText('Code d’authentification incorrect.')).toBeInTheDocument()
    expect(
      at(
        calls.filter((c) => c.url.endsWith('/export')),
        0,
      ).body,
    ).toEqual({
      passphrase,
      includeSecrets: true,
      code: '123456',
    })
    expect(card.getByLabelText(/Code de l’application/)).toHaveValue('')
  })

  it('imports: preview with counts, items and agent matching, then the confirmation with the code and the fingerprint', async () => {
    const user = userEvent.setup()
    const calls = install()
    renderApp('/admin/configuration')
    await analyse(user)

    const request = at(
      calls.filter((c) => c.url.endsWith('/import/preview')),
      0,
    ).body as Record<string, unknown>
    expect(request).toMatchObject({ passphrase, mode: 'merge', agentMap: {} })
    expect(request['file']).toBe(btoa('bhcfg-bytes'))

    expect(screen.getByTestId('count-added')).toHaveTextContent('1')
    expect(screen.getByTestId('count-skipped')).toHaveTextContent('1')
    const rows = within(screen.getByTestId('import-items')).getAllByRole('row')
    // Header, then Add, Update, Skip: the unchanged channel is hidden until asked.
    expect(rows).toHaveLength(4)
    expect(
      within(screen.getByTestId('import-items')).getByText('secret (valeur non affichée)', { exact: false }),
    ).toBeInTheDocument()
    expect(screen.getByText('agent sans correspondance')).toBeInTheDocument()
    await user.click(screen.getByRole('checkbox', { name: /inchangés/ }))
    expect(within(screen.getByTestId('import-items')).getAllByRole('row')).toHaveLength(5)

    // The unmatched agent gets a target, then the preview is computed again with the map.
    await user.selectOptions(screen.getByLabelText('Agent de cette instance pour old-web'), 'a2')
    await user.click(screen.getByRole('button', { name: 'Recalculer l’aperçu' }))
    await waitFor(() => {
      expect(calls.filter((c) => c.url.endsWith('/import/preview'))).toHaveLength(2)
    })
    expect(
      at(
        calls.filter((c) => c.url.endsWith('/import/preview')),
        1,
      ).body,
    ).toMatchObject({
      agentMap: { 'src-1': 'a2' },
    })

    // The import asks for the code, then sends the preview's fingerprint.
    await user.click(screen.getByRole('button', { name: 'Importer la configuration' }))
    expect(screen.getByText(/Saisissez le code à 6 chiffres/)).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'POST' && c.url === '/api/v1/configuration/import')).toBe(false)
    await user.type(screen.getByLabelText(/Code de l’application/), '654321')
    await user.click(screen.getByRole('button', { name: 'Importer la configuration' }))
    expect(await screen.findByTestId('import-done')).toBeInTheDocument()
    expect(
      at(
        calls.filter((c) => c.method === 'POST' && c.url === '/api/v1/configuration/import'),
        0,
      ).body,
    ).toMatchObject({
      code: '654321',
      fingerprint: 'fp-1',
      mode: 'merge',
      agentMap: { 'src-1': 'a2' },
    })
  })

  it('replace mode warns and needs an explicit confirmation', async () => {
    const user = userEvent.setup()
    const calls = install({
      previewAnswer: () =>
        respond(
          preview({
            mode: 'Replace',
            counts: { added: 0, updated: 0, unchanged: 0, deleted: 2, skipped: 0, conflicts: 0 },
          }),
        ),
    })
    renderApp('/admin/configuration')
    const card = await cardOf('Importer')
    await user.upload(card.getByLabelText(/Fichier de configuration/), new File(['x'], 'c.bhcfg'))
    await user.type(card.getByLabelText('Phrase de passe'), passphrase)
    await user.click(card.getByRole('radio', { name: /Remplacement/ }))
    await user.click(card.getByRole('button', { name: 'Analyser le fichier' }))
    await screen.findByTestId('import-preview')
    expect(screen.getByTestId('replace-warning')).toHaveTextContent('supprime 2 élément(s)')

    await user.type(screen.getByLabelText(/Code de l’application/), '654321')
    await user.click(screen.getByRole('button', { name: 'Importer la configuration' }))
    expect(screen.getByText('Confirmez le remplacement pour continuer.')).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'POST' && c.url === '/api/v1/configuration/import')).toBe(false)
  })

  it('a stale preview is shown again with its message and nothing is reported as imported', async () => {
    const user = userEvent.setup()
    install({
      importAnswer: () =>
        respond(
          {
            title: 'stale',
            code: 'import_preview_stale',
            preview: preview({
              fingerprint: 'fp-2',
              counts: { added: 3, updated: 0, unchanged: 0, deleted: 0, skipped: 0, conflicts: 0 },
            }),
          },
          409,
        ),
    })
    renderApp('/admin/configuration')
    await analyse(user)
    await user.type(screen.getByLabelText(/Code de l’application/), '654321')
    await user.click(screen.getByRole('button', { name: 'Importer la configuration' }))
    expect(await screen.findByText(/La configuration a changé depuis l’aperçu/)).toBeInTheDocument()
    expect(screen.queryByTestId('import-done')).toBeNull()
    expect(screen.getByTestId('count-added')).toHaveTextContent('3')
    // The code is asked again.
    expect(screen.getByLabelText(/Code de l’application/)).toHaveValue('')
  })

  it('conflicts block the import button', async () => {
    const user = userEvent.setup()
    install({
      previewAnswer: () =>
        respond(
          preview({
            canApply: false,
            counts: { added: 0, updated: 0, unchanged: 0, deleted: 0, skipped: 0, conflicts: 1 },
            items: [
              {
                kind: 'repository',
                key: 'web-01 / Drive',
                sourceId: 'r1',
                targetId: 'r9',
                action: 'Conflict',
                fields: ['secret'],
                reason: 'repository_password_differs',
              },
            ],
          }),
        ),
    })
    renderApp('/admin/configuration')
    await analyse(user)
    expect(screen.getByRole('button', { name: 'Importer la configuration' })).toBeDisabled()
    expect(screen.getByText(/1 conflit\(s\) à résoudre/)).toBeInTheDocument()
    expect(screen.getByText('le dépôt existant a un autre mot de passe')).toBeInTheDocument()
  })

  it('a wrong passphrase gives the generic refusal on the first step', async () => {
    const user = userEvent.setup()
    install({
      previewAnswer: () => respond({ title: 'x', code: 'invalid_file_or_passphrase' }, 400),
    })
    renderApp('/admin/configuration')
    const card = await cardOf('Importer')
    await user.upload(card.getByLabelText(/Fichier de configuration/), new File(['x'], 'c.bhcfg'))
    await user.type(card.getByLabelText('Phrase de passe'), passphrase)
    await user.click(card.getByRole('button', { name: 'Analyser le fichier' }))
    expect(await card.findByText('Phrase de passe incorrecte, ou fichier altéré.')).toBeInTheDocument()
  })
})
