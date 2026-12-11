import type { DatabaseInstance, DatabaseInstanceFields } from './databasesApi'
import {
  databaseLimits,
  filePathPattern,
  hostPattern,
  usernamePattern,
  type AccessMode,
  type DatabaseEngine,
} from './engines'

/** An instance being created or edited, as typed. */
export interface InstanceDraft {
  name: string
  engine: DatabaseEngine
  mode: AccessMode
  containerId: string
  composeProject: string
  host: string
  port: string
  username: string
  credentialsFromContainer: boolean
  password: string
  /** Edit only: drop the password that is stored. */
  removePassword: boolean
  filePath: string
}

export const emptyInstanceDraft: InstanceDraft = {
  name: '',
  engine: 'postgresql',
  mode: 'local',
  containerId: '',
  composeProject: '',
  host: '',
  port: '',
  username: '',
  credentialsFromContainer: false,
  password: '',
  removePassword: false,
  filePath: '',
}

export function toInstanceDraft(instance: DatabaseInstance): InstanceDraft {
  return {
    name: instance.name,
    engine: instance.engine,
    mode: instance.mode,
    containerId: instance.containerId ?? '',
    composeProject: instance.composeProject ?? '',
    host: instance.host ?? '',
    port: instance.port === null ? '' : String(instance.port),
    username: instance.username ?? '',
    credentialsFromContainer: instance.credentialsFromContainer,
    password: '',
    removePassword: false,
    filePath: instance.filePath ?? '',
  }
}

export type InstanceIssue =
  'name' | 'container' | 'host' | 'port' | 'username' | 'usernameRequired' | 'password' | 'filePath'

/** The same rules as the server (DatabaseInstance.TryCreate); it checks them again and shows its own codes. */
export function validateInstance(draft: InstanceDraft, hadPassword: boolean): InstanceIssue[] {
  const issues: InstanceIssue[] = []
  const name = draft.name.trim()
  if (name === '' || name.length > databaseLimits.name) issues.push('name')
  if (draft.mode === 'dockerContainer' && !/^[0-9a-f]{64}$/.test(draft.containerId)) issues.push('container')
  if (draft.mode === 'remote' && !hostPattern.test(draft.host.trim())) issues.push('host')
  const port = draft.port.trim()
  if (port !== '' && !(/^\d{1,5}$/.test(port) && Number(port) >= 1 && Number(port) <= 65535))
    issues.push('port')
  const username = draft.username.trim()
  if (username !== '' && !usernamePattern.test(username)) issues.push('username')
  if (draft.password.length > databaseLimits.password || draft.password.includes('\0'))
    issues.push('password')
  const keeps = hadPassword && !draft.removePassword && !draft.credentialsFromContainer
  const willHavePassword = draft.password !== '' || keeps
  if (willHavePassword && username === '' && draft.engine !== 'redis' && draft.engine !== 'sqlite') {
    issues.push('usernameRequired')
  }
  if (draft.engine === 'sqlite') {
    if (
      !filePathPattern.test(draft.filePath.trim()) ||
      draft.filePath.trim().length > databaseLimits.filePath
    ) {
      issues.push('filePath')
    }
  }
  return issues
}

const orNull = (value: string) => (value.trim() === '' ? null : value.trim())

/** The request: every field is sent, the unused ones as null (an update replaces them all). A password only when typed. */
export function toInstanceFields(draft: InstanceDraft): DatabaseInstanceFields {
  const sqlite = draft.engine === 'sqlite'
  const docker = draft.mode === 'dockerContainer'
  const fields: DatabaseInstanceFields = {
    name: draft.name.trim(),
    engine: draft.engine,
    mode: sqlite ? 'local' : draft.mode,
    containerId: docker && !sqlite ? draft.containerId : null,
    composeProject: docker && !sqlite ? orNull(draft.composeProject) : null,
    host: draft.mode === 'remote' && !sqlite ? draft.host.trim() : null,
    port: sqlite || draft.port.trim() === '' ? null : Number(draft.port),
    username: sqlite ? null : orNull(draft.username),
    credentialsFromContainer: docker && !sqlite && draft.credentialsFromContainer,
    filePath: sqlite ? draft.filePath.trim() : null,
  }
  if (!sqlite && !draft.credentialsFromContainer && draft.password !== '') fields.password = draft.password
  if (draft.removePassword && draft.password === '') fields.removePassword = true
  return fields
}
