import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { AuditEntry } from '@/audit/auditApi'
import { defaultBrand } from '@/brand/defaultBrand'
import i18n, { changeLocale } from '@/i18n'
import { renderApp, respond, stubApi, type RecordedCall } from '@/test/renderApp'

function entry(index: number, overrides: Partial<AuditEntry> = {}): AuditEntry {
  return {
    id: `id-${index}`,
    timestamp: '2026-03-04T10:20:30Z',
    userId: null,
    userName: 'alice',
    agentId: null,
    action: 'LoginSucceeded',
    target: 'alice',
    sourceIp: '203.0.113.7',
    success: true,
    details: { method: 'totp' },
    ...overrides,
  }
}

interface Fake {
  items: AuditEntry[]
  totalCount: number
  status: number
}

function install(fake: Fake): RecordedCall[] {
  return stubApi(({ method, url }) => {
    if (method === 'GET' && url === '/api/v1/branding') return respond(defaultBrand)
    if (method === 'GET' && url === '/api/v1/auth/me') {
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
    if (method === 'GET' && url.startsWith('/api/v1/audit?')) {
      const params = new URL(url, 'https://x.test').searchParams
      return fake.status === 200
        ? respond({
            items: fake.items,
            page: Number(params.get('page')),
            pageSize: Number(params.get('pageSize')),
            totalCount: fake.totalCount,
          })
        : respond({ title: 'x' }, fake.status)
    }
    return undefined
  })
}

const auditCalls = (calls: RecordedCall[]) =>
  calls
    .filter((c) => c.url.startsWith('/api/v1/audit?'))
    .map((c) => new URL(c.url, 'https://x.test').searchParams)

describe('Audit page', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('lists entries with translated events, outcome, user, address and details', async () => {
    install({
      status: 200,
      totalCount: 3,
      items: [
        entry(1),
        entry(2, {
          action: 'LoginFailed',
          success: false,
          userName: null,
          target: 'bob',
          details: { stage: 'password' },
        }),
        entry(3, { action: 'BrandReset', details: {} }),
      ],
    })
    renderApp('/audit')

    const table = await screen.findByRole('table')
    const rows = within(table).getAllByRole('row').slice(1)
    expect(rows).toHaveLength(3)
    const inRow = (index: number) => {
      const row = rows[index]
      if (row === undefined) throw new Error(`no row ${String(index)}`)
      return within(row)
    }
    expect(inRow(0).getByText('Connexion réussie')).toBeInTheDocument()
    expect(inRow(0).getByText('Réussi')).toBeInTheDocument()
    expect(inRow(0).getByText('203.0.113.7')).toBeInTheDocument()
    expect(inRow(0).getByText('method: totp')).toBeInTheDocument()
    expect(inRow(1).getByText('Échec de connexion')).toBeInTheDocument()
    expect(inRow(1).getByText('Échec')).toBeInTheDocument()
    // No user name: the target (the account that was tried) is shown.
    expect(inRow(1).getByText('bob')).toBeInTheDocument()
    expect(inRow(2).getByText('Marque réinitialisée')).toBeInTheDocument()
    expect(screen.getByTestId('audit-total')).toHaveTextContent('3 événements')
  })

  it('shows the raw name of an action this front does not know yet', async () => {
    install({ status: 200, totalCount: 1, items: [entry(1, { action: 'FutureAction' })] })
    renderApp('/audit')
    expect(await screen.findByText('FutureAction')).toBeInTheDocument()
  })

  it('translates the labels in English too', async () => {
    // Saved like the language switch does, so the brand's default language does not override it.
    changeLocale('en')
    install({
      status: 200,
      totalCount: 1,
      items: [entry(1, { action: 'BrandAssetRejected', success: false })],
    })
    renderApp('/audit')
    const table = await screen.findByRole('table')
    expect(within(table).getByText('Brand image rejected')).toBeInTheDocument()
    expect(within(table).getByText('Failed')).toBeInTheDocument()
  })

  it('asks for the first page by default', async () => {
    const calls = install({ status: 200, totalCount: 0, items: [] })
    renderApp('/audit')
    expect(await screen.findByText('Aucun événement pour ces filtres.')).toBeInTheDocument()
    expect(auditCalls(calls)[0]?.toString()).toBe('page=1&pageSize=25')
  })

  it('filters by event and outcome, going back to page 1', async () => {
    const calls = install({ status: 200, totalCount: 60, items: [entry(1)] })
    const user = userEvent.setup()
    renderApp('/audit?page=2')
    await screen.findByRole('table')

    await user.selectOptions(screen.getByLabelText('Événement'), 'BrandUpdated')
    await user.selectOptions(screen.getByLabelText('Résultat'), 'false')

    await waitFor(() => {
      const last = auditCalls(calls).at(-1)
      expect(last?.get('action')).toBe('BrandUpdated')
      expect(last?.get('success')).toBe('false')
      expect(last?.get('page')).toBe('1')
    })
  })

  it('sends the period as instants: the "to" day counts whole, so the bound is the next day', async () => {
    const calls = install({ status: 200, totalCount: 1, items: [entry(1)] })
    renderApp('/audit?from=2026-03-04&to=2026-03-04')
    await screen.findByRole('table')

    const params = auditCalls(calls)[0]
    const from = new Date(params?.get('from') ?? '')
    const to = new Date(params?.get('to') ?? '')
    expect(from.getHours()).toBe(0)
    expect(to.getTime() - from.getTime()).toBeGreaterThanOrEqual(23 * 3600_000)
    expect(to.getTime() - from.getTime()).toBeLessThanOrEqual(25 * 3600_000)
  })

  it('paginates', async () => {
    const calls = install({ status: 200, totalCount: 60, items: [entry(1)] })
    const user = userEvent.setup()
    renderApp('/audit')
    expect(await screen.findByText('Page 1 sur 3')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Précédent' })).toBeDisabled()

    await user.click(screen.getByRole('button', { name: 'Suivant' }))
    expect(await screen.findByText('Page 2 sur 3')).toBeInTheDocument()
    expect(auditCalls(calls).at(-1)?.get('page')).toBe('2')
  })

  it('ignores a filter value it does not know instead of sending it', async () => {
    const calls = install({ status: 200, totalCount: 0, items: [] })
    renderApp('/audit?action=Nope&page=-4')
    await screen.findByText('Aucun événement pour ces filtres.')
    expect(auditCalls(calls)[0]?.toString()).toBe('page=1&pageSize=25')
  })

  it.each([
    [403, 'pas accès'],
    [500, 'Impossible de charger'],
  ])('explains a %i answer', async (status, text) => {
    install({ status, totalCount: 0, items: [] })
    renderApp('/audit')
    expect(await screen.findByRole('alert')).toHaveTextContent(text)
  })
})
