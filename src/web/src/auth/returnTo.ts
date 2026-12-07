/** Where to go after signing in. Only an in-app path is accepted: anything else would be an open redirect. */
export const defaultReturnTo = '/'

const authPaths = ['/login', '/enroll', '/setup']

function hasControlCharacter(value: string): boolean {
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i)
    if (code < 0x20 || code === 0x7f) {
      return true
    }
  }
  return false
}

export function safeReturnTo(raw: string | null | undefined): string {
  if (raw === null || raw === undefined || raw.length === 0 || raw.length > 2048) {
    return defaultReturnTo
  }
  // A single leading slash, no scheme-relative ("//host") or backslash forms, no control characters.
  if (!raw.startsWith('/') || raw.startsWith('//') || raw.includes('\\') || hasControlCharacter(raw)) {
    return defaultReturnTo
  }
  const path = raw.split(/[?#]/)[0] ?? raw
  if (authPaths.some((authPath) => path === authPath || path.startsWith(`${authPath}/`))) {
    return defaultReturnTo
  }
  return raw
}
