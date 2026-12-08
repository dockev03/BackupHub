export type InstallPlatform = 'linux' | 'windows'

export interface InstallInput {
  platform: InstallPlatform
  /** The clear enrollment token, shown once. */
  token: string
  /** Name or IP the agent reaches the server by. */
  host: string
  port: number
  /** Upper-case hex pairs separated by colons. */
  caFingerprint: string
  allowedRoots: readonly string[]
}

const hostPattern = /^(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?)$/
const fingerprintPattern = /^[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){31}$/
const tokenPattern = /^[A-Za-z0-9_-]{16,128}$/
// eslint-disable-next-line no-control-regex -- control characters are what this refuses
const controlCharacters = /[\u0000-\u001f\u007f]/

export function isValidHost(host: string): boolean {
  return host.length <= 253 && hostPattern.test(host)
}

export function isValidRoot(root: string): boolean {
  return root.length > 0 && root.length <= 4096 && !controlCharacters.test(root)
}

/** One root per line, blanks dropped. */
export function parseRoots(text: string): string[] {
  return text
    .split('\n')
    .map((line) => line.trim())
    .filter((line) => line !== '')
}

const posixQuote = (value: string) => `'${value.replaceAll("'", "'\\''")}'`
const powershellQuote = (value: string) => `'${value.replaceAll("'", "''")}'`

/**
 * The installation commands, from the archive of the platform. The token never goes in an argument (a process
 * argument is readable by every user of the machine): Linux sends it on the standard input of `install.sh`
 * (`printf` is a shell builtin, so it is not in the process list either), Windows sets it in the environment of the
 * PowerShell session. Returns `undefined` when an input is not safe to put in a command, so a malformed value can
 * never be turned into a command.
 *
 * `<archive>` stands for the name of the archive file without its extension (it depends on the agent's brand and
 * version): the archive holds one folder of the same name.
 */
export function buildInstallCommand(input: InstallInput): string | undefined {
  if (
    !isValidHost(input.host) ||
    !tokenPattern.test(input.token) ||
    !fingerprintPattern.test(input.caFingerprint) ||
    !Number.isInteger(input.port) ||
    input.port < 1 ||
    input.port > 65_535 ||
    !input.allowedRoots.every(isValidRoot)
  ) {
    return undefined
  }
  const server = `https://${input.host}:${String(input.port)}`
  if (input.platform === 'linux') {
    const line = [
      `printf '%s' ${posixQuote(input.token)} | sudo ./install.sh`,
      `--server ${server}`,
      `--ca-fingerprint ${input.caFingerprint}`,
      ...input.allowedRoots.map((root) => `--allowed-root ${posixQuote(root)}`),
      '--token-stdin',
    ].join(' ')
    return ['tar xzf <archive>.tar.gz', 'cd <archive>', line].join('\n')
  }
  const roots = input.allowedRoots.map(powershellQuote).join(',')
  const line = [
    '.\\install.ps1',
    `-Server ${server}`,
    `-CaFingerprint ${input.caFingerprint}`,
    ...(roots === '' ? [] : [`-AllowedRoot ${roots}`]),
  ].join(' ')
  return [
    'Expand-Archive .\\<archive>.zip -DestinationPath .',
    'cd .\\<archive>',
    'Unblock-File .\\install.ps1',
    `$env:AGENT_ENROLL_TOKEN = ${powershellQuote(input.token)}`,
    line,
  ].join('\n')
}
