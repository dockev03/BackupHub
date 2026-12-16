import { execFileSync, spawn, type ChildProcess } from 'node:child_process'
import { appendFileSync, existsSync, mkdtempSync, rmSync } from 'node:fs'
import { request } from 'node:https'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { createInterface } from 'node:readline'

const repoRoot = resolve(import.meta.dirname, '..', '..', '..')
const distDirectory = resolve(import.meta.dirname, '..', 'dist')

const httpsPort = process.env.E2E_HTTPS_PORT ?? '18443'
const httpPort = process.env.E2E_HTTP_PORT ?? '18080'
const databasePort = process.env.E2E_DB_PORT ?? '15432'

function docker(...args: string[]): string {
  return execFileSync('docker', args, { encoding: 'utf8' }).trim()
}

function waitFor<T>(what: string, attempt: () => Promise<T | undefined>, timeoutMs: number): Promise<T> {
  const deadline = Date.now() + timeoutMs
  const loop = async (): Promise<T> => {
    const result = await attempt().catch(() => undefined)
    if (result !== undefined) {
      return result
    }
    if (Date.now() > deadline) {
      throw new Error(`Timed out waiting for ${what}`)
    }
    await new Promise((resolveDelay) => setTimeout(resolveDelay, 500))
    return loop()
  }
  return loop()
}

/** GET /health/ready over the self-signed HTTPS endpoint. */
function serverIsReady(): Promise<true | undefined> {
  return new Promise((resolveReady) => {
    const req = request(
      { host: '127.0.0.1', port: Number(httpsPort), path: '/health/ready', rejectUnauthorized: false },
      (response) => {
        response.resume()
        resolveReady(response.statusCode === 200 ? true : undefined)
      },
    )
    req.on('error', () => {
      resolveReady(undefined)
    })
    req.end()
  })
}

/**
 * Starts PostgreSQL (Docker) and the real server serving the built front, then hands the setup token (logged once at
 * startup) to the tests through `E2E_SETUP_TOKEN`. Returns the teardown. Needs: Docker, the .NET SDK, `npm run build`.
 */
export default async function globalSetup(): Promise<() => void> {
  if (!existsSync(join(distDirectory, 'index.html'))) {
    throw new Error('The front is not built: run "npm run build" first.')
  }

  const containerName = `e2e-db-${String(process.pid)}`
  const dataDirectory = mkdtempSync(join(tmpdir(), 'e2e-data-'))
  let server: ChildProcess | undefined

  const teardown = () => {
    server?.kill('SIGTERM')
    try {
      docker('rm', '--force', containerName)
    } catch {
      // Already gone.
    }
    rmSync(dataDirectory, { recursive: true, force: true })
  }

  try {
    docker(
      'run',
      '--detach',
      '--name',
      containerName,
      '--publish',
      `127.0.0.1:${databasePort}:5432`,
      '--env',
      'POSTGRES_PASSWORD=e2e',
      '--env',
      'POSTGRES_DB=backuphub',
      'postgres:18-alpine',
    )
    await waitFor(
      'PostgreSQL',
      () => {
        try {
          docker('exec', containerName, 'pg_isready', '-U', 'postgres', '-d', 'backuphub')
          return Promise.resolve(true as const)
        } catch {
          return Promise.resolve(undefined)
        }
      },
      60_000,
    )

    // Key ring certificate (S5): the server refuses to start without one.
    const certificate = join(dataDirectory, 'dataprotection.pfx')
    const certificatePassword = 'e2e-key-ring'
    const keyPem = join(dataDirectory, 'dataprotection-key.pem')
    const certPem = join(dataDirectory, 'dataprotection-cert.pem')
    execFileSync(
      'openssl',
      [
        'req',
        '-x509',
        '-newkey',
        'rsa:2048',
        '-sha256',
        '-days',
        '30',
        '-nodes',
        '-subj',
        '/CN=e2e key ring',
        '-keyout',
        keyPem,
        '-out',
        certPem,
      ],
      { stdio: 'ignore' },
    )
    execFileSync('openssl', [
      'pkcs12',
      '-export',
      '-inkey',
      keyPem,
      '-in',
      certPem,
      '-passout',
      `pass:${certificatePassword}`,
      '-out',
      certificate,
    ])

    const args = [
      'run',
      '--project',
      join(repoRoot, 'src', 'BackupHub.Server'),
      '--configuration',
      'Release',
      '--no-launch-profile',
    ]
    if (process.env.E2E_NO_BUILD === '1') {
      args.push('--no-build')
    }
    server = spawn('dotnet', args, {
      env: {
        ...process.env,
        ConnectionStrings__Default: `Host=127.0.0.1;Port=${databasePort};Database=backuphub;Username=postgres;Password=e2e`,
        BackupHub__DataDirectory: dataDirectory,
        BackupHub__Ui__HttpsPort: httpsPort,
        BackupHub__Ui__HttpPort: httpPort,
        // Many sign-ins in a short time: the rate limit is covered by the server's own tests.
        BackupHub__Auth__RateLimitPermitLimit: '1000',
        BackupHub__DataProtection__CertificatePath: certificate,
        BackupHub__DataProtection__CertificatePassword: certificatePassword,
        ASPNETCORE_WEBROOT: distDirectory,
      },
      stdio: ['ignore', 'pipe', 'inherit'],
    })

    // The token is logged once, at startup, while no account exists.
    const token = await new Promise<string>((resolveToken, reject) => {
      const lines = createInterface({ input: server?.stdout ?? process.stdin })
      const timer = setTimeout(() => {
        reject(new Error('The server did not log a setup token in time.'))
      }, 180_000)
      lines.on('line', (line) => {
        // E2E_SERVER_LOG=<file>: keeps the server's logs, to understand a failed scenario.
        if (process.env.E2E_SERVER_LOG) appendFileSync(process.env.E2E_SERVER_LOG, `${line}\n`)
        const match =
          /valid until the first administrator is created\): (\S+?)"?[,}]/.exec(line) ??
          /administrator is created\): (\S+)/.exec(line)
        if (match?.[1] !== undefined) {
          clearTimeout(timer)
          resolveToken(match[1].replace(/"$/, ''))
        }
      })
      server?.on('exit', (code) => {
        clearTimeout(timer)
        reject(new Error(`The server stopped early (exit code ${String(code)}).`))
      })
    })
    process.env.E2E_SETUP_TOKEN = token

    await waitFor('the server to be ready', serverIsReady, 60_000)
  } catch (error) {
    teardown()
    throw error
  }

  return teardown
}
