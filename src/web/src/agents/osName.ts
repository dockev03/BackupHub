import type { TFunction } from 'i18next'

/** The display name of an OS the agent reports; one this front does not know is shown as reported. */
export function osName(os: string, t: TFunction): string {
  switch (os) {
    case 'linux':
      return t('agents.os.linux')
    case 'windows':
      return t('agents.os.windows')
    case 'macos':
      return t('agents.os.macos')
    default:
      return os
  }
}
