import { afterEach, describe, expect, it, vi } from 'vitest'
import { ApiError, apiRequest, setUnauthorizedHandler } from './client'

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function initOf(call: readonly unknown[] | undefined): RequestInit {
  return call?.[1] ?? {}
}

function headersOf(call: readonly unknown[] | undefined): Headers {
  return new Headers(initOf(call).headers)
}

afterEach(() => {
  vi.unstubAllGlobals()
  document.cookie = 'XSRF-TOKEN=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/'
})

describe('apiRequest', () => {
  it('reads an accepted answer without a body as undefined', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>(() => Promise.resolve(new Response(null, { status: 202 }))),
    )
    document.cookie = 'XSRF-TOKEN=abc'
    await expect(apiRequest<undefined>('/api/v1/runs/x/cancel', { method: 'POST' })).resolves.toBeUndefined()
  })

  it('reads JSON and sends no anti-forgery header on a GET', async () => {
    const fetchMock = vi.fn<typeof fetch>(() => Promise.resolve(json({ ok: true })))
    vi.stubGlobal('fetch', fetchMock)
    document.cookie = 'XSRF-TOKEN=abc; path=/'

    await expect(apiRequest('/api/v1/x')).resolves.toEqual({ ok: true })

    expect(headersOf(fetchMock.mock.calls[0]).has('X-XSRF-TOKEN')).toBe(false)
  })

  it('echoes the XSRF-TOKEN cookie in the header of a state-changing request', async () => {
    const fetchMock = vi.fn<typeof fetch>(() => Promise.resolve(json({})))
    vi.stubGlobal('fetch', fetchMock)
    document.cookie = `XSRF-TOKEN=${encodeURIComponent('a+b/c=')}; path=/`

    await apiRequest('/api/v1/x', { method: 'PUT', json: { a: 1 } })

    const call = fetchMock.mock.calls[0]
    expect(headersOf(call).get('X-XSRF-TOKEN')).toBe('a+b/c=')
    expect(headersOf(call).get('Content-Type')).toBe('application/json')
    expect(initOf(call).body).toBe('{"a":1}')
  })

  it('asks for a token first when the cookie is absent', async () => {
    const fetchMock = vi.fn<typeof fetch>((url) => {
      if (url === '/api/v1/auth/antiforgery') {
        document.cookie = 'XSRF-TOKEN=fresh; path=/'
        return Promise.resolve(new Response(null, { status: 204 }))
      }
      return Promise.resolve(json({}))
    })
    vi.stubGlobal('fetch', fetchMock)

    await apiRequest('/api/v1/x', { method: 'POST' })

    expect(fetchMock.mock.calls.map((c) => c[0])).toEqual(['/api/v1/auth/antiforgery', '/api/v1/x'])
    expect(headersOf(fetchMock.mock.calls[1]).get('X-XSRF-TOKEN')).toBe('fresh')
  })

  it('sends a file as is', async () => {
    const fetchMock = vi.fn<typeof fetch>(() => Promise.resolve(json({})))
    vi.stubGlobal('fetch', fetchMock)
    document.cookie = 'XSRF-TOKEN=t; path=/'
    const file = new File(['png'], 'logo.png', { type: 'image/png' })

    await apiRequest('/api/v1/x', { method: 'PUT', body: file })

    const init = initOf(fetchMock.mock.calls[0])
    expect(init.body).toBe(file)
    expect(new Headers(init.headers).has('Content-Type')).toBe(false)
  })

  it('throws an ApiError carrying the status and the field errors', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(json({ title: 'Invalid', errors: { accent: ['Must be a color'] } }, 400))),
    )

    const error = await apiRequest('/api/v1/x').catch((e: unknown) => e)

    expect(error).toBeInstanceOf(ApiError)
    expect((error as ApiError).status).toBe(400)
    expect((error as ApiError).errors).toEqual({ accent: ['Must be a color'] })
  })

  it('carries the stable `code` of a problem document, and none when it is absent or not a string', async () => {
    const answers = [
      json({ title: 'Offline', code: 'agent_offline' }, 409),
      json({ title: 'x', code: 4 }, 409),
    ]
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(answers.shift())),
    )

    const first = await apiRequest('/api/v1/x').catch((e: unknown) => e)
    const second = await apiRequest('/api/v1/x').catch((e: unknown) => e)

    expect((first as ApiError).code).toBe('agent_offline')
    expect((second as ApiError).code).toBeUndefined()
  })

  it('tolerates an error answer that is not JSON', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(new Response('<html>', { status: 502 }))),
    )

    const error = await apiRequest('/api/v1/x').catch((e: unknown) => e)

    expect((error as ApiError).status).toBe(502)
  })

  it('returns undefined for 204', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(new Response(null, { status: 204 }))),
    )
    document.cookie = 'XSRF-TOKEN=t; path=/'

    await expect(apiRequest('/api/v1/x', { method: 'DELETE' })).resolves.toBeUndefined()
  })
})

describe('session expiry', () => {
  const answer = (status: number) =>
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(new Response('{}', { status }))),
    )

  it('calls the handler for a 401 on an authenticated call, and still throws', async () => {
    answer(401)
    const handler = vi.fn()
    const remove = setUnauthorizedHandler(handler)

    await expect(apiRequest('/api/v1/audit')).rejects.toMatchObject({ status: 401 })
    expect(handler).toHaveBeenCalledTimes(1)
    remove()
  })

  it.each(['/api/v1/auth/login', '/api/v1/auth/login/2fa', '/api/v1/auth/me', '/api/v1/setup/token'])(
    'does not treat a 401 on %s as an expired session',
    async (path) => {
      answer(401)
      const handler = vi.fn()
      const remove = setUnauthorizedHandler(handler)

      await expect(apiRequest(path)).rejects.toBeInstanceOf(ApiError)
      expect(handler).not.toHaveBeenCalled()
      remove()
    },
  )

  it('ignores other statuses and a removed handler', async () => {
    const handler = vi.fn()
    const remove = setUnauthorizedHandler(handler)
    answer(403)
    await expect(apiRequest('/api/v1/audit')).rejects.toBeInstanceOf(ApiError)
    remove()
    answer(401)
    await expect(apiRequest('/api/v1/audit')).rejects.toBeInstanceOf(ApiError)
    expect(handler).not.toHaveBeenCalled()
  })
})

describe('stale anti-forgery token', () => {
  const problem = (status: number, type?: string) =>
    new Response(JSON.stringify({ title: 'x', ...(type === undefined ? {} : { type }) }), {
      status,
      headers: { 'Content-Type': 'application/problem+json' },
    })

  it('asks for a fresh token and repeats the request once; a live session goes through', async () => {
    document.cookie = 'XSRF-TOKEN=stale; path=/'
    const fetchMock = vi
      .fn()
      .mockResolvedValueOnce(problem(400, 'antiforgery'))
      .mockImplementationOnce(() => {
        document.cookie = 'XSRF-TOKEN=fresh; path=/'
        return Promise.resolve(new Response(null, { status: 204 }))
      })
      .mockResolvedValueOnce(new Response('{"ok":true}', { status: 200 }))
    vi.stubGlobal('fetch', fetchMock)

    await expect(apiRequest('/api/v1/x', { method: 'PUT', json: { a: 1 } })).resolves.toEqual({ ok: true })

    expect(fetchMock).toHaveBeenCalledTimes(3)
    expect(fetchMock.mock.calls[1]?.[0]).toBe('/api/v1/auth/antiforgery')
    const retry = initOf(fetchMock.mock.calls[2])
    expect(new Headers(retry.headers).get('X-XSRF-TOKEN')).toBe('fresh')
    expect(retry.body).toBe('{"a":1}')
  })

  it('reports an expired session when the repeated request is answered with 401', async () => {
    document.cookie = 'XSRF-TOKEN=stale; path=/'
    vi.stubGlobal(
      'fetch',
      vi
        .fn()
        .mockResolvedValueOnce(problem(400, 'antiforgery'))
        .mockResolvedValueOnce(new Response(null, { status: 204 }))
        .mockResolvedValueOnce(problem(401)),
    )
    const handler = vi.fn()
    const remove = setUnauthorizedHandler(handler)

    await expect(apiRequest('/api/v1/admin/branding', { method: 'PUT', json: {} })).rejects.toMatchObject({
      status: 401,
    })

    expect(handler).toHaveBeenCalledTimes(1)
    remove()
  })

  it('does not loop: a second refusal is thrown as is', async () => {
    document.cookie = 'XSRF-TOKEN=stale; path=/'
    const fetchMock = vi
      .fn()
      .mockResolvedValueOnce(problem(400, 'antiforgery'))
      .mockResolvedValueOnce(new Response(null, { status: 204 }))
      .mockResolvedValueOnce(problem(400, 'antiforgery'))
    vi.stubGlobal('fetch', fetchMock)

    await expect(apiRequest('/api/v1/x', { method: 'POST' })).rejects.toMatchObject({ status: 400 })
    expect(fetchMock).toHaveBeenCalledTimes(3)
  })

  it('leaves other 400 answers alone', async () => {
    document.cookie = 'XSRF-TOKEN=t; path=/'
    const fetchMock = vi.fn().mockResolvedValue(problem(400))
    vi.stubGlobal('fetch', fetchMock)

    await expect(apiRequest('/api/v1/x', { method: 'PUT', json: {} })).rejects.toMatchObject({ status: 400 })
    expect(fetchMock).toHaveBeenCalledTimes(1)
  })
})
