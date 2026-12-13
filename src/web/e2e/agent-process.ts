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
  /** The agent's restoreDirectory (07a-3): each file restore writes a new dated folder in it. */
  restoreDirectory: string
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
  /** Absolute paths of restic and rclone (the stand-ins of `createFakeTools`), else the agent finds none. */
  tools?: { restic: string; rclone: string }
  /** The stand-in of `createFakeDocker`: turns the Docker integration on (discovery, exec, stop and start). */
  docker?: { path: string }
}): RunningAgent {
  if (process.env.E2E_NO_BUILD !== '1') {
    execFileSync('dotnet', ['build', agentProject, '--configuration', 'Release', '--nologo', '-v', 'q'], {
      stdio: 'inherit',
    })
  }
  const home = mkdtempSync(join(tmpdir(), 'e2e-agent-'))
  const dataDirectory = join(home, 'data')
  mkdirSync(dataDirectory)
  const restoreDirectory = join(home, 'restore')
  const config = join(home, 'agent.json')
  writeFileSync(
    config,
    JSON.stringify({
      serverUrl: options.serverUrl,
      caFingerprint: options.caFingerprint,
      dataDirectory,
      allowedRoots: [options.root],
      restoreDirectory,
      ...(options.tools === undefined
        ? {}
        : { resticPath: options.tools.restic, rclonePath: options.tools.rclone }),
      ...(options.docker === undefined
        ? {}
        : {
            docker: { enabled: true, path: options.docker.path, allowExec: true, allowStopContainers: true },
          }),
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
    restoreDirectory,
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

/** The two snapshots the stand-in for restic holds, older first (see `e2e/fake-restic.sh`). */
export const fakeSnapshots = { old: '1'.repeat(64), new: '2'.repeat(64) } as const

/**
 * Stand-ins for restic and rclone (no network, no Drive). restic is `e2e/fake-restic.sh`: `backup` prints restic's
 * JSON progress for the number of seconds written in the `duration` file next to it, then a summary (SIGINT ends it
 * as the real one does); `snapshots`, `ls` and `diff` answer two fixed snapshots of a small tree under `/data`; and
 * `restore` writes that tree into `--target`, waiting first while `holdRestore(true)` is on.
 */
export function createFakeTools(): {
  restic: string
  rclone: string
  setDuration: (seconds: number) => void
  holdRestore: (on: boolean) => void
  /** The repository does not exist until the agent runs `init` (a first run, which marks it initialized). */
  missingRepository: (on: boolean) => void
  /** `check` finds errors and a broken pack while on. */
  corruptRepository: (on: boolean) => void
  /** Two more snapshots, one old enough to be deleted and one that never is. */
  extraSnapshots: (on: boolean) => void
  /** The volume a `backup` adds to the repository, in bytes (20 MiB by default). */
  setDataAdded: (bytes: number) => void
} {
  const dir = mkdtempSync(join(tmpdir(), 'e2e-tools-'))
  const restic = join(dir, 'restic')
  const rclone = join(dir, 'rclone')
  const durationFile = join(dir, 'duration')
  const holdFile = join(dir, 'restore-hold')
  const jobTagFile = join(dir, 'job-tag')
  const corruptFile = join(dir, 'corrupt')
  const extraFile = join(dir, 'extra')
  const missingFile = join(dir, 'no-repository')
  const addedFile = join(dir, 'added')
  writeFileSync(missingFile, '0\n')
  writeFileSync(corruptFile, '0\n')
  writeFileSync(extraFile, '0\n')
  writeFileSync(durationFile, '2\n')
  writeFileSync(addedFile, '20971520\n')
  writeFileSync(holdFile, '0\n')
  writeFileSync(jobTagFile, 'bh-job:unknown\n')
  writeFileSync(restic, readFileSync(join(import.meta.dirname, 'fake-restic.sh'), 'utf8'))
  writeFileSync(rclone, '#!/bin/sh\necho "rclone v1.70.0"\nexit 0\n')
  for (const path of [restic, rclone]) chmodSync(path, 0o755)
  chmodSync(dir, 0o755)
  for (const path of [durationFile, holdFile, jobTagFile, corruptFile, extraFile, missingFile, addedFile])
    chmodSync(path, 0o666)
  return {
    restic,
    rclone,
    setDuration: (seconds) => {
      writeFileSync(durationFile, `${String(seconds)}\n`)
    },
    holdRestore: (on) => {
      writeFileSync(holdFile, on ? '1\n' : '0\n')
    },
    missingRepository: (on) => {
      writeFileSync(missingFile, on ? '1\n' : '0\n')
    },
    corruptRepository: (on) => {
      writeFileSync(corruptFile, on ? '1\n' : '0\n')
    },
    extraSnapshots: (on) => {
      writeFileSync(extraFile, on ? '1\n' : '0\n')
    },
    setDataAdded: (bytes) => {
      writeFileSync(addedFile, `${String(bytes)}\n`)
    },
  }
}

/** The id of the only container of `createFakeDocker`. */
export const fakeContainerId = 'a'.repeat(64)

/**
 * A stand-in for the `docker` CLI: one MariaDB container, `shop-db`, of the Compose project `shop` (whose folder is
 * `composeDir`), with a root password in its environment (its value only ever printed for the credentials template,
 * as the real daemon does). `exec` answers the fixed queries of a restore; while `hold(true)` is on, the import of a
 * dump waits, so a test can cancel it. Every call is appended to a log the test reads back. Shell builtins and
 * absolute paths only: the agent starts it with an empty environment.
 */
export function createFakeDocker(composeDir: string): {
  path: string
  calls: () => string[]
  hold: (on: boolean) => void
} {
  const dir = mkdtempSync(join(tmpdir(), 'e2e-docker-'))
  const docker = join(dir, 'docker')
  const log = join(dir, 'calls.log')
  const holdFile = join(dir, 'hold')
  writeFileSync(log, '')
  writeFileSync(
    docker,
    `#!/bin/sh
echo "$*" >> "\${0%/*}/calls.log"
case "$1" in
  version) echo "29.0.1"; exit 0 ;;
  ps) echo "${fakeContainerId}"; exit 0 ;;
  stop|start) exit 0 ;;
  inspect)
    case "$*" in
      *'[{{json .Id}}'*)
        printf '["%s","/shop-db","mariadb:11.4","shop","%s",{"3306/tcp":{}},["MARIADB_ROOT_PASSWORD"]]\\n' "${fakeContainerId}" "${composeDir}"
        exit 0 ;;
      *) printf '"MARIADB_ROOT_PASSWORD=e2e-root-pw"\\n'; exit 0 ;;
    esac ;;
  exec)
    case "$*" in
      *'SHOW DATABASES'*) echo shop; exit 0 ;;
      *'CREATE DATABASE'*) exit 0 ;;
      *'--binary-mode'*)
        /bin/cat > /dev/null
        [ -e "\${0%/*}/hold" ] && /bin/sleep 120
        exit 0 ;;
    esac
    exit 0 ;;
esac
exit 0
`,
  )
  chmodSync(docker, 0o755)
  chmodSync(log, 0o666)
  chmodSync(dir, 0o755)
  return {
    path: docker,
    calls: () =>
      readFileSync(log, 'utf8')
        .split('\n')
        .filter((line) => line !== ''),
    hold: (on) => {
      if (on) writeFileSync(holdFile, '')
      else rmSync(holdFile, { force: true })
    },
  }
}
