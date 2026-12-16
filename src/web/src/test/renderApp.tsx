/* eslint-disable react-refresh/only-export-components -- test helper, never hot-reloaded */
import { QueryClient } from '@tanstack/react-query'
import { render } from '@testing-library/react'
import { MemoryRouter, useLocation } from 'react-router'
import { vi } from 'vitest'
import { AppProviders, AppRoutes } from '@/App'

export interface RecordedCall {
  method: string
  url: string
  body: unknown
}

export type ApiHandler = (call: RecordedCall) => Response | undefined

export const respond = (body: unknown, status = 200) =>
  new Response(body === undefined ? null : JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })

/** Replaces `fetch` with `handler`; an unhandled call answers 404. Returns the list of calls the screens made. */
export function stubApi(handler: ApiHandler): RecordedCall[] {
  const calls: RecordedCall[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn((url: string, init: RequestInit = {}) => {
      const call = {
        method: init.method ?? 'GET',
        url,
        body: typeof init.body === 'string' ? (JSON.parse(init.body) as unknown) : init.body,
      }
      calls.push(call)
      return Promise.resolve(handler(call) ?? respond({ title: 'not found' }, 404))
    }),
  )
  return calls
}

function Where() {
  const location = useLocation()
  return <div data-testid="where">{location.pathname + location.search}</div>
}

const newClient = () => new QueryClient({ defaultOptions: { queries: { retry: false } } })

/** `client`: given by a test that looks at what the cache holds. */
export function renderApp(path: string, client = newClient()) {
  return render(
    <AppProviders client={client}>
      <MemoryRouter initialEntries={[path]}>
        <AppRoutes />
        <Where />
      </MemoryRouter>
    </AppProviders>,
  )
}
