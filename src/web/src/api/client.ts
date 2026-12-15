const xsrfCookieName = 'XSRF-TOKEN'
const xsrfHeaderName = 'X-XSRF-TOKEN'
const antiforgeryPath = '/api/v1/auth/antiforgery'

/** An API answer that is not a success. `errors` holds the field errors of a validation problem. */
export class ApiError extends Error {
  readonly status: number
  readonly errors: Readonly<Record<string, readonly string[]>>
  /** The `type` of the problem document, when the server gave one (for example `antiforgery`). */
  readonly problemType: string | undefined
  /** The stable `code` extension of the problem document (for example `agent_offline`), when the server gave one. */
  readonly code: string | undefined
  /** The `message` extension of the problem document (the text of an agent, as for `agent_error`), when there is one. */
  readonly detail: string | undefined
  /** The whole problem document, for answers that carry more than a code (agents refusing a template, a stale preview). */
  readonly body: unknown

  constructor(
    status: number,
    message: string,
    errors: Record<string, readonly string[]> = {},
    problemType?: string,
    code?: string,
    detail?: string,
    body?: unknown,
  ) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.errors = errors
    this.problemType = problemType
    this.code = code
    this.detail = detail
    this.body = body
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

/**
 * Reports a session found expired outside `apiRequest` (an event stream refused by the server), as a 401 would.
 */
export function reportUnauthorized(): void {
  unauthorizedHandler?.()
}

export interface ApiRequest {
  method?: 'GET' | 'PUT' | 'POST' | 'PATCH' | 'DELETE'
  /** Sent as JSON. */
  json?: unknown
  /** Sent as is (a file). */
  body?: Blob
  signal?: AbortSignal | undefined
  /** The answer is a file: resolves to a `DownloadedFile` instead of JSON. */
  binary?: boolean
  /** More request headers (the signature of an uploaded agent package). */
  headers?: Record<string, string>
}

/** A file answered by the API (the export of the configuration), with the name the server proposed. */
export interface DownloadedFile {
  blob: Blob
  filename: string | null
}

function filenameOf(response: Response): string | null {
  const header = response.headers.get('Content-Disposition') ?? ''
  const match = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(header)
  return match?.[1] === undefined ? null : decodeURIComponent(match[1])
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
async function xsrfToken(signal?: AbortSignal, fresh = false): Promise<string | undefined> {
  const existing = readXsrfToken()
  if (existing !== undefined && !fresh) {
    return existing
  }
  await fetch(antiforgeryPath, { signal: signal ?? null, credentials: 'same-origin' })
  return readXsrfToken()
}

async function toError(response: Response): Promise<ApiError> {
  let message = response.statusText
  let errors: Record<string, readonly string[]> = {}
  let problemType: string | undefined
  let code: string | undefined
  let detail: string | undefined
  let body: unknown
  try {
    const problem = (await response.json()) as {
      title?: unknown
      errors?: unknown
      type?: unknown
      code?: unknown
      message?: unknown
    }
    body = problem
    if (typeof problem.title === 'string') {
      message = problem.title
    }
    if (typeof problem.type === 'string') {
      problemType = problem.type
    }
    if (typeof problem.code === 'string') {
      code = problem.code
    }
    if (typeof problem.message === 'string') {
      detail = problem.message
    }
    if (typeof problem.errors === 'object' && problem.errors !== null) {
      errors = problem.errors as Record<string, readonly string[]>
    }
  } catch {
    // Not a JSON problem document: the status is enough.
  }
  return new ApiError(response.status, message, errors, problemType, code, detail, body)
}

/** Calls the API (same origin, session cookie). Throws an ApiError for a non-success status. */
export async function apiRequest<T>(path: string, request: ApiRequest = {}): Promise<T> {
  const method = request.method ?? 'GET'
  let body: BodyInit | null = null
  if (request.json !== undefined) {
    body = JSON.stringify(request.json)
  } else if (request.body !== undefined) {
    body = request.body
  }

  const send = async (freshToken: boolean): Promise<Response> => {
    const headers: Record<string, string> = {
      Accept: request.binary === true ? '*/*' : 'application/json',
      ...request.headers,
    }
    if (method !== 'GET') {
      const token = await xsrfToken(request.signal, freshToken)
      if (token !== undefined) {
        headers[xsrfHeaderName] = token
      }
    }
    if (request.json !== undefined) {
      headers['Content-Type'] = 'application/json'
    }
    return fetch(path, { method, headers, body, signal: request.signal ?? null, credentials: 'same-origin' })
  }

  let response = await send(false)
  let failure: ApiError | undefined
  if (!response.ok) {
    failure = await toError(response)
    // The anti-forgery token is bound to the identity: after a session ended (or changed elsewhere) the token held by
    // the page is refused with a 400 before anything runs. Asking for a fresh token and sending the request once more
    // settles it: with a live session it goes through; without one the server answers 401, the real reason. Nothing
    // was executed by the first attempt, so repeating it cannot do an action twice.
    if (failure.status === 400 && failure.problemType === 'antiforgery' && method !== 'GET') {
      response = await send(true)
      failure = response.ok ? undefined : await toError(response)
    }
  }
  if (failure !== undefined) {
    if (failure.status === 401 && !unauthorizedIsExpected.some((prefix) => path.startsWith(prefix))) {
      unauthorizedHandler?.()
    }
    throw failure
  }
  if (request.binary === true) {
    return { blob: await response.blob(), filename: filenameOf(response) } as T
  }
  if (response.status === 204) {
    return undefined as T
  }
  // A 202 may carry no body (cancelling a run): an empty answer is `undefined`, not a parse error.
  const text = await response.text()
  return (text === '' ? undefined : JSON.parse(text)) as T
}
