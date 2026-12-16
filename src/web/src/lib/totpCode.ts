/** What the TOTP field accepts: six digits, spaces and dashes ignored (the server strips them too). */
export const codeOf = (typed: string) => typed.replaceAll(/[\s-]/g, '')
export const isCodeComplete = (typed: string) => /^\d{6}$/.test(codeOf(typed))

/**
 * The refusal of a critical action because of its code (10c-2): `invalid_code` (wrong code, counted towards the
 * lockout) or `locked_out` (too many wrong codes); null for any other error. Translated by `reauth.errors.*`.
 */
export function reauthFailureOf(error: unknown): 'invalid_code' | 'locked_out' | null {
  if (typeof error !== 'object' || error === null || !('code' in error)) return null
  const code = error.code
  return code === 'invalid_code' || code === 'locked_out' ? code : null
}
