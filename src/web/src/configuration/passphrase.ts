import { configurationLimits } from './configurationApi'

/** The passphrase is 12 to 1024 characters, without control character (the server checks the same). */
export function passphraseIssue(passphrase: string): 'short' | 'long' | 'control' | null {
  if (passphrase.length < configurationLimits.passphraseMin) return 'short'
  if (passphrase.length > configurationLimits.passphraseMax) return 'long'
  // eslint-disable-next-line no-control-regex -- the point is to refuse them
  return /[\u0000-\u001f\u007f-\u009f]/.test(passphrase) ? 'control' : null
}
