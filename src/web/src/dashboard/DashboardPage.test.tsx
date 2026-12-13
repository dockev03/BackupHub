import { screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defaultBrand } from '@/brand/defaultBrand'
import i18n from '@/i18n'
import { at } from '@/test/at'
import { renderApp, respond, stubApi } from '@/test/renderApp'
import type { JobAnomaly } from '@/anomalies/anomaliesApi'
import { anomaly } from '@/test/notificationsServer'
import type { Dashboard } from './dashboardApi'
import { percentChange } from './percentChange'

// The data set of the backend test (DashboardTests): the figures below are the ones it asserts.
const dashboard: Dashboard = {
  generatedAt: '2026-12-11T12:00:00Z',
  kpis: {
    agentsOnline: 1,
    agentsTotal: 2,
    backups24h: 1,
    backups24hPrevious: 2,
    failures24h: 2,
    failures24hPrevious: 0,
    protectedBytes: 10_000,
    protectedBytes7dAgo: 8_000,
  },
  health: {
    succeeded7d: 3,
    failed7d: 2,
    successRate7d: 60,
    platforms: [
      { os: 'linux', total: 1, online: 1 },
      { os: 'windows', total: 1, online: 0 },
    ],
    databases: { total: 3, online: 2 },
    lastFailure: {
      runId: 'r1',
      jobId: 'j1',
      jobName: 'Backups',
      agentName: 'vps-01',
      at: '2026-12-11T09:00:00Z',
      message: null,
    },
  },
  runningRuns: 3,
  attention: [
    {
      kind: 'jobFailed',
      severity: 'danger',
      name: 'Backups',
      jobId: 'j1',
      agentId: null,
      destinationId: null,
      since: null,
      expiresAt: null,
      percent: null,
    },
    {
      kind: 'agentOffline',
      severity: 'warning',
      name: 'pc-02',
      jobId: null,
      agentId: 'a2',
      destinationId: null,
      since: null,
      expiresAt: null,
      percent: null,
    },
    {
      kind: 'quotaWarning',
      severity: 'warning',
      name: 'Drive',
      jobId: null,
      agentId: null,
      destinationId: 'd1',
      since: null,
      expiresAt: null,
      percent: 90,
    },
  ],
  storage: { warningPercent: 85, trendDays: 30, destinations: [] },
  storageByAgent: [{ agentId: 'a1', agentName: 'vps-01', storedBytes: 5_750 }],
  volume: [
    { day: '2026-12-10', dataAddedBytes: 1_000, runs: 1 },
    { day: '2026-12-11', dataAddedBytes: 2_000, runs: 2 },
  ],
  upcoming: {
    days: 7,
    slots: [{ hourStart: '2026-12-12T02:00:00Z', runs: 2, expectedBytes: 11_500 }],
    next: [
      {
        jobId: 'j1',
        jobName: 'Backups',
        agentName: 'vps-01',
        at: '2026-12-12T02:00:00Z',
        expectedBytes: 5_750,
      },
    ],
  },
}

function install(body: Dashboard | 500, anomalies: JobAnomaly[] = []) {
  stubApi(({ method, url }) => {
    if (method !== 'GET') return undefined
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
    if (url === '/api/v1/dashboard') return body === 500 ? respond({ title: 'x' }, 500) : respond(body)
    if (url.startsWith('/api/v1/anomalies')) return respond(anomalies)
    if (url.startsWith('/api/v1/runs')) return respond({ items: [], nextPageToken: null })
    if (url === '/api/v1/jobs' || url === '/api/v1/agents') return respond([])
    return undefined
  })
}

describe('dashboard', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('lists the latest anomalies with their gap, each one leading to the anomalies of its job', async () => {
    install(dashboard, [
      anomaly('a1'),
      anomaly('a2', {
        jobId: 'j2',
        jobName: 'Photos',
        metric: 'duration',
        value: 1_800_000,
        usual: 300_000,
        ratio: 6,
      }),
    ])
    renderApp('/')
    const rows = await screen.findAllByTestId('dashboard-anomaly')
    expect(rows).toHaveLength(2)
    expect(rows[0]).toHaveTextContent('Documents')
    expect(rows[0]).toHaveTextContent('Volume ajouté')
    expect(rows[0]).toHaveTextContent('1,5 Go pour 100 Mo d’ordinaire')
    expect(rows[0]).toHaveTextContent('15 fois l’habitude')
    expect(rows[1]).toHaveTextContent('Durée')
    expect(rows[1]).toHaveTextContent('30 min 00 s pour 5 min 00 s d’ordinaire')
    expect(within(at(rows, 1)).getByRole('link', { name: 'Photos' })).toHaveAttribute(
      'href',
      '/jobs/j2?tab=anomalies',
    )
  })

  it('says there is no recent anomaly when the list is empty', async () => {
    install(dashboard)
    renderApp('/')
    expect(await screen.findByText(/Aucune anomalie récente/)).toBeInTheDocument()
  })

  it('shows the figures of the API exactly', async () => {
    install(dashboard)
    renderApp('/')
    const kpis = await screen.findByRole('region', { name: 'Indicateurs' })
    // The figures count up: wait for the end of the animation.
    await vi.waitFor(() => {
      expect(within(kpis).getByText('Sauvegardes 24 h').parentElement).toHaveTextContent('1-50 %')
      expect(within(kpis).getByText('Échecs 24 h').parentElement).toHaveTextContent('2+2')
      expect(within(kpis).getByText('Agents en ligne').parentElement).toHaveTextContent('1/2')
    })
    expect(within(kpis).getByText('Volume protégé').parentElement).toHaveTextContent('+25 %')
    expect(await screen.findByText('60,0 %')).toBeInTheDocument()
    expect(screen.getByText('sur 5 exécutions')).toBeInTheDocument()
    expect(screen.getByLabelText('Windows : 0 en ligne sur 1')).toBeInTheDocument()
    // The databases chip (06e) counts the instances and leads to their page.
    const databases = screen.getByLabelText('Bases : 2 en ligne sur 3')
    expect(databases).toHaveTextContent('3')
    expect(screen.getByTestId('databases-chip')).toHaveAttribute('href', '/databases')
    expect(screen.getByLabelText('Linux : 1 en ligne sur 1')).toBeInTheDocument()
  })

  it('lists what needs attention, the most serious first', async () => {
    install(dashboard)
    renderApp('/')
    expect(await screen.findByText('Échec du job Backups')).toBeInTheDocument()
    expect(screen.getByText('Agent pc-02 hors ligne')).toBeInTheDocument()
    expect(screen.getByText('Drive : 90 % de l’espace utilisé')).toBeInTheDocument()
    expect(screen.getByText('3 points')).toBeInTheDocument()
  })

  it('says so when nothing needs attention and reports a failed load', async () => {
    install({ ...dashboard, attention: [] })
    renderApp('/')
    expect(await screen.findByText('Rien à signaler.')).toBeInTheDocument()
  })

  it('reports a failed load', async () => {
    install(500)
    renderApp('/')
    expect(await screen.findByText('Impossible de charger le tableau de bord.')).toBeInTheDocument()
  })

  it('computes a percent change only against a non-zero reference', () => {
    expect(percentChange(1, 2)).toBe(-50)
    expect(percentChange(10_000, 8_000)).toBe(25)
    expect(percentChange(3, 0)).toBeNull()
  })
})
