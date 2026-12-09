import { execFileSync, spawn, spawnSync, type ChildProcess } from 'node:child_process'
import {
  chmodSync,
  chownSync,
  closeSync,
  mkdirSync,
  mkdtempSync,
  openSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from 'node:fs'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'

const repoRoot = resolve(import.meta.dirname, '..', '..', '..')
const agentProject = join(repoRoot, 'src', 'BackupHub.Agent')
const agentDll = join(agentProject, 'bin', 'Release', 'net10.0', 'backuphub-agent.dll')

/** Where the real agent of a scenario lives: its files, its folders to browse and the process serving them. */
export interface RunningAgent {
  /** Folder the agent is allowed to browse (its only root). */
  root: string
  stop: () => void
  /** What the agent process wrote (its logs), for the report of a failed scenario. */
  log: () => string
  /** Removes everything the agent and the fixtures left on disk. */
  cleanup: () => void
}

/**
 * An unprivileged user is needed for the "unreadable file" case: root reads everything. Under root (a container),
 * the agent drops to `nobody`; elsewhere it simply runs as the current user.
 */
const dropTo = process.getuid?.() === 0 ? 65534 : undefined

export function agentRunsAsRoot(): boolean {
  return dropTo === undefined && process.getuid?.() === 0
}

/** Fixtures: a folder of `bigCount` files, a small one, and one file nobody can read. */
export function createFixtures(bigCount: number): string {
  const root = mkdtempSync(join(tmpdir(), 'e2e-root-'))
  const big = join(root, 'big')
  mkdirSync(big)
  for (let i = 0; i < bigCount; i++) {
    writeFileSync(join(big, `file-${String(i).padStart(5, '0')}.txt`), '')
  }
  const small = join(root, 'small')
  mkdirSync(small)
  writeFileSync(join(small, 'readme.txt'), 'hello')
  writeFileSync(join(small, 'private.key'), 'secret')
  chmodSync(join(small, 'private.key'), 0o000)
  // The agent may run as another user: it must be able to walk the tree (not to read the private file).
  chmodSync(root, 0o755)
  chmodSync(big, 0o755)
  chmodSync(small, 0o755)
  return root
}

function asAgentUser(path: string) {
  if (dropTo !== undefined) chownSync(path, dropTo, dropTo)
}

function command(args: string[]): { file: string; args: string[] } {
  return dropTo === undefined
    ? { file: 'dotnet', args }
    : {
        file: 'setpriv',
        args: [`--reuid=${String(dropTo)}`, `--regid=${String(dropTo)}`, '--clear-groups', 'dotnet', ...args],
      }
}

/** Builds the agent once, enrolls it with the token, then starts `run`. Resolves when the process is up. */
export function startAgent(options: {
  serverUrl: string
  caFingerprint: string
  token: string
  root: string
}): RunningAgent {
  if (process.env.E2E_NO_BUILD !== '1') {
    execFileSync('dotnet', ['build', agentProject, '--configuration', 'Release', '--nologo', '-v', 'q'], {
      stdio: 'inherit',
    })
  }
  const home = mkdtempSync(join(tmpdir(), 'e2e-agent-'))
  const dataDirectory = join(home, 'data')
  mkdirSync(dataDirectory)
  const config = join(home, 'agent.json')
  writeFileSync(
    config,
    JSON.stringify({
      serverUrl: options.serverUrl,
      caFingerprint: options.caFingerprint,
      dataDirectory,
      allowedRoots: [options.root],
    }),
  )
  chmodSync(home, 0o755)
  for (const path of [home, dataDirectory, config]) asAgentUser(path)
  const env = { ...process.env, HOME: home, DOTNET_CLI_HOME: home, DOTNET_NOLOGO: '1' }

  const enroll = command([agentDll, 'enroll', '--config', config, '--token-stdin'])
  const enrolled = spawnSync(enroll.file, enroll.args, { input: options.token, env, encoding: 'utf8' })
  if (enrolled.status !== 0) {
    throw new Error(
      `Agent enrollment failed (${String(enrolled.status)}): ${enrolled.stderr}${enrolled.stdout}`,
    )
  }

  const run = command([agentDll, 'run', '--config', config])
  const logPath = join(home, 'agent.log')
  const logFile = openSync(logPath, 'w')
  chmodSync(logPath, 0o666)
  const child: ChildProcess = spawn(run.file, run.args, { env, stdio: ['ignore', logFile, logFile] })
  closeSync(logFile)
  return {
    root: options.root,
    stop: () => {
      child.kill('SIGTERM')
    },
    log: () => readFileSync(logPath, 'utf8'),
    cleanup: () => {
      child.kill('SIGKILL')
      rmSync(home, { recursive: true, force: true })
      rmSync(options.root, { recursive: true, force: true })
    },
  }
}
