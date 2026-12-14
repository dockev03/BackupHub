import { describe, expect, it } from 'vitest'
import {
  buildInstallCommand,
  isValidHost,
  isValidRoot,
  parseRoots,
  type InstallInput,
} from './installCommands'

const token = 'abcdefghijklmnopqrstuvwxyz0123456789-_ABCDEFG'
const fingerprint = Array.from({ length: 32 }, (_, i) => i.toString(16).padStart(2, '0').toUpperCase()).join(
  ':',
)

const linux: InstallInput = {
  platform: 'linux',
  token,
  host: '192.168.1.10',
  port: 9443,
  caFingerprint: fingerprint,
  allowedRoots: ['/srv', '/home'],
}

describe('buildInstallCommand', () => {
  it('extracts the archive, then sends the token on the standard input of install.sh', () => {
    const command = buildInstallCommand(linux)
    expect(command?.split('\n')).toEqual([
      'tar xzf <archive>.tar.gz',
      'cd <archive>',
      `printf '%s' '${token}' | sudo ./install.sh --server https://192.168.1.10:9443 --ca-fingerprint ${fingerprint} --allowed-root '/srv' --allowed-root '/home' --token-stdin`,
    ])
  })

  it('never puts the token in an argument of the installer', () => {
    const command = buildInstallCommand(linux) ?? ''
    expect(command).not.toMatch(/--token(?!-stdin)/)
    // The only place of the token is the first word of the pipe, a shell builtin.
    expect(command.split(token)).toHaveLength(2)
    expect(command).toContain("printf '%s' '" + token + "' |")
  })

  it('quotes the roots so that no value can end the command', () => {
    const hostile =
      buildInstallCommand({ ...linux, allowedRoots: ["/data'; rm -rf / #", '/with space'] }) ?? ''
    expect(hostile).toContain("--allowed-root '/data'\\''; rm -rf / #'")
    expect(hostile).toContain("--allowed-root '/with space'")
  })

  it('builds the silent msiexec command of the Windows MSI', () => {
    const command = buildInstallCommand({
      ...linux,
      platform: 'windows',
      host: 'backup.example.org',
      allowedRoots: ['D:\\Data', "C:\\Users\\O'Neil\\My Documents"],
    })
    expect(command).toBe(
      `msiexec /i "<package>.msi" /qn SERVER_URL=https://backup.example.org:9443 CA_FINGERPRINT=${fingerprint} ` +
        `ALLOWED_ROOTS="D:\\Data|C:\\Users\\O'Neil\\My Documents" ENROLL_TOKEN=${token} /l*v install.log`,
    )
    // The token is the hidden ENROLL_TOKEN property, once, and never an environment variable of a script.
    expect(command?.split(token)).toHaveLength(2)
    expect(command).not.toContain('AGENT_ENROLL_TOKEN')
    expect(command).not.toContain('install.ps1')
  })

  it('leaves out the roots when there are none', () => {
    expect(buildInstallCommand({ ...linux, allowedRoots: [] })).not.toContain('--allowed-root')
    expect(buildInstallCommand({ ...linux, platform: 'windows', allowedRoots: [] })).not.toContain(
      'ALLOWED_ROOTS',
    )
  })

  it.each([
    ['a quote', 'D:\\Data" ENROLL_TOKEN=x'],
    ['the separator of the roots', 'D:\\a|b'],
    ['a variable of the command prompt', 'D:\\%PATH%'],
  ])('refuses a Windows root with %s', (_name, root) => {
    expect(buildInstallCommand({ ...linux, platform: 'windows', allowedRoots: [root] })).toBeUndefined()
    expect(buildInstallCommand({ ...linux, allowedRoots: [root.replaceAll('\\', '/')] })).toBeDefined()
  })

  it.each([
    ['a host with a scheme', { host: 'https://x.test' }],
    ['a host with a port', { host: 'x.test:9443' }],
    ['a host with a space', { host: 'x test' }],
    ['a host that injects a command', { host: 'x.test;reboot' }],
    ['a token with a quote', { token: "abcdefghijklmnop'; reboot" }],
    ['a token that is too short', { token: 'abc' }],
    ['a malformed fingerprint', { caFingerprint: 'AA:BB' }],
    ['a port out of range', { port: 70_000 }],
    ['a root with a newline', { allowedRoots: ['/srv\nreboot'] }],
    ['an empty root', { allowedRoots: [''] }],
  ] as [string, Partial<InstallInput>][])('refuses %s', (_name, change) => {
    expect(buildInstallCommand({ ...linux, ...change })).toBeUndefined()
  })

  it('accepts an IPv6 address in brackets and a name', () => {
    expect(isValidHost('[2001:db8::1]')).toBe(true)
    expect(isValidHost('backup-01.example.org')).toBe(true)
    expect(isValidHost('')).toBe(false)
    expect(isValidHost('-bad')).toBe(false)
  })
})

describe('roots', () => {
  it('reads one path per line and drops blank lines', () => {
    expect(parseRoots(' /srv \n\n/home\n  \n')).toEqual(['/srv', '/home'])
  })

  it('refuses control characters and paths that are too long', () => {
    expect(isValidRoot('/ok')).toBe(true)
    expect(isValidRoot('/a\u0007b')).toBe(false)
    expect(isValidRoot('/'.repeat(4097))).toBe(false)
  })
})
