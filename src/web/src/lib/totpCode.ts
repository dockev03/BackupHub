/** What the TOTP field accepts: six digits, spaces and dashes ignored (the server strips them too). */
export const codeOf = (typed: string) => typed.replaceAll(/[\s-]/g, '')
export const isCodeComplete = (typed: string) => /^\d{6}$/.test(codeOf(typed))
