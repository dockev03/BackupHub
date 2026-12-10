import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, renderHook } from '@testing-library/react'
import type { ReactNode } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { setUnauthorizedHandler } from '@/api/client'
import {
  agentsQueryKey,
  parseAgentEvent,
  parseRunEvent,
  reopenDelayMs,
  serverEventsPath,
  useServerEvents,
} from './serverEvents'

/** Stand-in for the browser's EventSource: records the instances and lets a test emit events or fail them. */
class FakeEventSource {
  static readonly CONNECTING = 0
  static readonly OPEN = 1
  static readonly CLOSED = 2
  static instances: FakeEventSource[] = []

  readonly url: string
  readyState = FakeEventSource.CONNECTING
  onerror: ((event: Event) => void) | null = null
  private readonly listeners = new Map<string, ((event: MessageEvent<string>) => void)[]>()

  constructor(url: string) {
    this.url = url
    FakeEventSource.instances.push(this)
  }

  addEventListener(type: string, listener: (event: MessageEvent<string>) => void) {
    this.listeners.set(type, [...(this.listeners.get(type) ?? []), listener])
  }

  emit(type: string, data: string) {
    for (const listener of this.listeners.get(type) ?? []) {
      listener(new MessageEvent(type, { data }))
    }
  }

  /** The server refused or ended the stream for good (the browser will not retry). */
  fail() {
    this.readyState = FakeEventSource.CLOSED
    this.onerror?.(new Event('error'))
  }

  close() {
    this.readyState = FakeEventSource.CLOSED
  }
}

function setup() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const invalidate = vi.spyOn(client, 'invalidateQueries')
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={client}>{children}</QueryClientProvider>
  )
  const hook = renderHook(
    () => {
      useServerEvents()
    },
    { wrapper },
  )
  return { invalidate, hook }
}

const me = {
  id: 'u1',
  userName: 'admin',
  displayName: null,
  roles: ['Admin'],
  twoFactorEnabled: true,
  secondFactorVerified: true,
  insecureHttp: false,
}

const agentEvent = JSON.stringify({
  agentId: '0193a0e1-0000-7000-8000-000000000001',
  state: 'online',
  at: '2026-12-08T15:00:00Z',
})

describe('parseAgentEvent', () => {
  it('reads a well-formed event', () => {
    expect(parseAgentEvent(agentEvent)).toEqual({
      agentId: '0193a0e1-0000-7000-8000-000000000001',
      state: 'online',
      at: '2026-12-08T15:00:00Z',
    })
  })

  it.each([
    '',
    'not json',
    'null',
    '[]',
    '{"agentId":"a","state":"deleted","at":"x"}',
    '{"agentId":1,"state":"online","at":"x"}',
  ])('ignores %s', (data) => {
    expect(parseAgentEvent(data)).toBeUndefined()
  })
})

describe('useServerEvents', () => {
  beforeEach(() => {
    FakeEventSource.instances = []
    vi.stubGlobal('EventSource', FakeEventSource)
  })

  afterEach(() => {
    vi.useRealTimers()
    vi.unstubAllGlobals()
  })

  it('opens the stream and refreshes the agents on an agent event only', () => {
    const { invalidate } = setup()

    expect(FakeEventSource.instances).toHaveLength(1)
    const source = FakeEventSource.instances[0]
    expect(source?.url).toBe(serverEventsPath)

    source?.emit('ping', '')
    source?.emit('agent', 'not json')
    expect(invalidate).not.toHaveBeenCalled()

    source?.emit('agent', agentEvent)
    expect(invalidate).toHaveBeenCalledWith({ queryKey: agentsQueryKey })
  })

  it('closes the stream when the shell goes away', () => {
    const { hook } = setup()
    const source = FakeEventSource.instances[0]

    hook.unmount()

    expect(source?.readyState).toBe(FakeEventSource.CLOSED)
  })

  it('reports an expired session when the stream is refused and the session is gone', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(new Response('{}', { status: 401 }))),
    )
    const handler = vi.fn()
    const remove = setUnauthorizedHandler(handler)
    setup()

    await act(async () => {
      FakeEventSource.instances[0]?.fail()
      await vi.waitFor(() => {
        expect(handler).toHaveBeenCalledTimes(1)
      })
    })

    expect(FakeEventSource.instances).toHaveLength(1)
    remove()
  })

  it('reopens a refused stream after a delay while the session is valid', async () => {
    vi.useFakeTimers()
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(new Response(JSON.stringify(me), { status: 200 }))),
    )
    setup()

    await act(async () => {
      FakeEventSource.instances[0]?.fail()
      await vi.advanceTimersByTimeAsync(reopenDelayMs.initial - 1)
    })
    expect(FakeEventSource.instances).toHaveLength(1)

    await act(async () => {
      await vi.advanceTimersByTimeAsync(1)
    })
    expect(FakeEventSource.instances).toHaveLength(2)
    expect(FakeEventSource.instances[1]?.url).toBe(serverEventsPath)
  })

  it('leaves a stream the browser is reconnecting alone', () => {
    setup()
    const source = FakeEventSource.instances[0]

    source?.onerror?.(new Event('error'))

    expect(source?.readyState).toBe(FakeEventSource.CONNECTING)
    expect(FakeEventSource.instances).toHaveLength(1)
  })
})

describe('parseRunEvent', () => {
  const base = {
    runId: 'r',
    jobId: 'j',
    agentId: 'a',
    kind: 'progress',
    status: null,
    at: '2026-12-10T10:00:00Z',
  }
  const progress = {
    percentDone: 0.5,
    filesDone: 1,
    totalFiles: 2,
    bytesDone: 3,
    totalBytes: 4,
    errorCount: 0,
    secondsElapsed: 5,
    secondsRemaining: 6,
  }

  it('reads a well-formed event, with or without progress', () => {
    expect(parseRunEvent(JSON.stringify({ ...base, progress }))?.progress).toEqual(progress)
    expect(
      parseRunEvent(JSON.stringify({ ...base, kind: 'finished', status: 'Failed', progress: null })),
    ).toMatchObject({
      kind: 'finished',
      status: 'Failed',
      progress: null,
    })
  })

  it('ignores what is not a run event', () => {
    expect(parseRunEvent('nope')).toBeUndefined()
    expect(parseRunEvent('null')).toBeUndefined()
    expect(parseRunEvent(JSON.stringify({ ...base, kind: 'exploded' }))).toBeUndefined()
    expect(parseRunEvent(JSON.stringify({ ...base, runId: 3 }))).toBeUndefined()
  })

  it('drops a progress that is missing a number', () => {
    expect(
      parseRunEvent(JSON.stringify({ ...base, progress: { ...progress, filesDone: 'many' } }))?.progress,
    ).toBeNull()
  })
})
