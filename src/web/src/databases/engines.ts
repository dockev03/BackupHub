/** Engines of the API (docs/DATABASES.md). */
export const databaseEngines = ['mariadb', 'mysql', 'postgresql', 'mongodb', 'redis', 'sqlite'] as const
export type DatabaseEngine = (typeof databaseEngines)[number]

export const accessModes = ['dockerContainer', 'local', 'remote'] as const
export type AccessMode = (typeof accessModes)[number]

/** Redis and SQLite are saved whole, as one snapshot: a job source lists no database for them. */
export function isSavedWhole(engine: DatabaseEngine): boolean {
  return engine === 'redis' || engine === 'sqlite'
}

/** Redis and SQLite are restored by hand (the API answers 409 `restore_not_supported`). */
export function canRestore(engine: DatabaseEngine): boolean {
  return !isSavedWhole(engine)
}

/** The port an engine listens on by default, shown as a hint when none is typed. */
export const defaultPorts: Record<Exclude<DatabaseEngine, 'sqlite'>, number> = {
  mariadb: 3306,
  mysql: 3306,
  postgresql: 5432,
  mongodb: 27017,
  redis: 6379,
}

/** The name of a database: what the server and the agent accept (letters, digits, `_`, `$`, `-`; not `-` or `_` first). */
export const databaseNamePattern = /^[A-Za-z0-9$][A-Za-z0-9_$-]{0,63}$/

export const usernamePattern = /^[A-Za-z0-9_][A-Za-z0-9_.@-]{0,62}$/

/** Host name or address: the server checks the exact form; this only keeps obvious mistakes from being sent. */
export const hostPattern = /^[A-Za-z0-9:.-]{1,253}$/

/** Absolute path of a file on the agent's host, Unix or Windows. */
export const filePathPattern = /^(\/|[A-Za-z]:[\\/])\S.*$/

export const databaseLimits = { name: 64, password: 1024, filePath: 4096 } as const

/** The default name of a restored database, as the server works it out: `<base>_restore_<AAAAMMJJ>` (UTC), within 64 characters. */
export function defaultRestoreName(database: string, now: Date = new Date()): string {
  const day = now.toISOString().slice(0, 10).replaceAll('-', '')
  const suffix = `_restore_${day}`
  return `${database.slice(0, databaseLimits.name - suffix.length)}${suffix}`
}
