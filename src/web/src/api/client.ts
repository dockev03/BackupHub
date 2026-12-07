const xsrfCookieName = 'XSRF-TOKEN'
const xsrfHeaderName = 'X-XSRF-TOKEN'
const antiforgeryPath = '/api/v1/auth/antiforgery'

/** An API answer that is not a success. `errors` holds the field errors of a validation problem. */
export class ApiError extends Error {
  readonly status: number
  readonly errors: Readonly<Record<string, readonly string[]>>

  constructor(status: number, message: string, errors: Record<string, readonly string[]> = {}) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.errors = errors
  }
}

/**
 * Paths where a 401 is an answer, not an expired session: wrong credentials or code, the "am I signed in?" probe, and
 * the sign-in, setup and sign-out calls themselves.
 */
const unauthorizedIsExpected = [
  '/api/v1/auth/login',
  '/api/v1/auth/me',
  '/api/v1/auth/logout',
  '/api/v1/auth/antiforgery',
  '/api/v1/setup',
]

let unauthorizedHandler: (() => void) | undefined

/**
 * Registers what to do when an authenticated call is answered with 401 (the session expired or was closed elsewhere).
 * Returns the function that removes the handler. The error is still thrown to the caller.
 */
export function setUnauthorizedHandler(handler: () => void): () => void {
  unauthorizedHandler = handler
  return () => {
    if (unauthorizedHandler === handler) {
      unauthorizedHandler = undefined
    }
  }
}

export interface ApiRequest {
  method?: 'GET' | 'PUT' | 'POST' | 'DELETE'
  /** Sent as JSON. */
  json?: unknown
  /** Sent as is (a file). */
  body?: Blob
  signal?: AbortSignal | undefined
}

function readXsrfToken(): string | undefined {
  for (const part of document.cookie.split('; ')) {
    const separator = part.indexOf('=')
    if (separator > 0 && part.slice(0, separator) === xsrfCookieName) {
      return decodeURIComponent(part.slice(separator + 1))
    }
  }
  return undefined
}

/**
 * The server wants the readable XSRF-TOKEN cookie echoed in a header on every state-changing request. The cookie is
 * read again for each request, so a token reissued by a sign-in or sign-out response is picked up automatically.
 */
async function xsrfToken(signal?: AbortSignal): Promise<string | undefined> {
  const existing = readXsrfToken()
  if (existing !== undefined) {
    return existing
  }
  await fetch(antiforgeryPath, { signal: signal ?? null, credentials: 'same-origin' })
  return readXsrfToken()
}

async function toError(response: Response): Promise<ApiError> {
  let message = response.statusText
  let errors: Record<string, readonly string[]> = {}
  try {
    const problem = (await response.json()) as { title?: unknown; errors?: unknown }
    if (typeof problem.title === 'string') {
      message = problem.title
    }
    if (typeof problem.errors === 'object' && problem.errors !== null) {
      errors = problem.errors as Record<string, readonly string[]>
    }
  } catch {
    // Not a JSON problem document: the status is enough.
  }
  return new ApiError(response.status, message, errors)
}

/** Calls the API (same origin, session cookie). Throws an ApiError for a non-success status. */
export async function apiRequest<T>(path: string, request: ApiRequest = {}): Promise<T> {
  const method = request.method ?? 'GET'
  const headers: Record<string, string> = { Accept: 'application/json' }
  if (method !== 'GET') {
    const token = await xsrfToken(request.signal)
    if (token !== undefined) {
      headers[xsrfHeaderName] = token
    }
  }

  let body: BodyInit | null = null
  if (request.json !== undefined) {
    headers['Content-Type'] = 'application/json'
    body = JSON.stringify(request.json)
  } else if (request.body !== undefined) {
    body = request.body
  }

  const response = await fetch(path, {
    method,
    headers,
    body,
    signal: request.signal ?? null,
    credentials: 'same-origin',
  })
  if (!response.ok) {
    if (response.status === 401 && !unauthorizedIsExpected.some((prefix) => path.startsWith(prefix))) {
      unauthorizedHandler?.()
    }
    throw await toError(response)
  }
  return response.status === 204 ? (undefined as T) : ((await response.json()) as T)
}
