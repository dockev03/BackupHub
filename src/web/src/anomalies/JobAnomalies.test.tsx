import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import { at } from '@/test/at'
import { detail, installAgentsApi, job, newServer, summary, type FakeAgentsServer } from '@/test/agentsServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { anomaly } from '@/test/notificationsServer'
import { renderApp, type RecordedCall } from '@/test/renderApp'

describe('Anomalies tab of a job (F35)', () => {
  let server: FakeAgentsServer
  let calls: RecordedCall[]

  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    vi.stubGlobal('EventSource', FakeEventSource)
    server = newServer({
      agents: [detail(summary('a1', 'web-01'))],
      jobs: [job('j1', 'Documents'), job('j2', 'Photos')],
      anomalies: [
        anomaly('a1'),
        anomaly('a2', { metric: 'duration', value: 1_800_000, usual: 300_000, ratio: 6 }),
        anomaly('a3', { jobId: 'j2', jobName: 'Photos' }),
      ],
    })
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    window.localStorage.removeItem('bh-locale')
  })

  function open(path: string) {
    calls = installAgentsApi(server)
    const user = userEvent.setup()
    renderApp(path)
    return user
  }

  it('lists the anomalies of that job only, with the value, the usual and the gap', async () => {
    open('/jobs/j1?tab=anomalies')
    const rows = await screen.findAllByTestId('anomaly')
    expect(rows).toHaveLength(2)
    expect(calls.some((c) => c.url === '/api/v1/anomalies?limit=50&jobId=j1')).toBe(true)
    expect(rows[0]).toHaveTextContent('Volume ajouté')
    expect(rows[0]).toHaveTextContent('1,5 Go')
    expect(rows[0]).toHaveTextContent('100 Mo')
    expect(rows[0]).toHaveTextContent('15 fois l’habitude')
    expect(rows[1]).toHaveTextContent('Durée')
    expect(rows[1]).toHaveTextContent('6,0 fois l’habitude')
    expect(screen.queryByText('Photos')).not.toBeInTheDocument()
  })

  it('is reached from the tabs of the job, and says so when the job has no anomaly', async () => {
    server.anomalies = []
    const user = open('/jobs/j1')
    await user.click(await screen.findByRole('tab', { name: 'Anomalies' }))
    expect(await screen.findByText('Aucune anomalie sur ce job.')).toBeInTheDocument()
    expect(screen.getByTestId('where')).toHaveTextContent('/jobs/j1?tab=anomalies')
  })

  it('is readable by a viewer (the API opens it to readers)', async () => {
    server.role = 'Viewer'
    open('/jobs/j1?tab=anomalies')
    expect(await screen.findAllByTestId('anomaly')).toHaveLength(2)
    expect(within(at(screen.getAllByTestId('anomaly'), 0)).getByText('Volume ajouté')).toBeInTheDocument()
  })
})
