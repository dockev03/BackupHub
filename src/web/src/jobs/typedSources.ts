import { databaseNamePattern, isSavedWhole, type DatabaseEngine } from '@/databases/engines'
import type { ComposeSource, DatabaseSource, DockerConsistency, JobSource } from './jobsApi'

/** A database source being edited: the databases are typed as names (commas, spaces or lines); none means all of them. */
export interface DatabaseDraft {
  /** Local key of the row, stable while the user edits. */
  key: string
  instanceId: string
  databasesText: string
}

export interface ComposeDraft {
  key: string
  project: string
  includeEnvFiles: boolean
}

/** The stop of a Compose project during the backup (F04); `null` project = nothing is stopped. */
export interface ConsistencyDraft {
  project: string
  /** Seconds, as typed. */
  maxStopSeconds: string
}

export const defaultMaxStopSeconds = 1800
export const consistencyBounds = { min: 60, max: 21_600 } as const

let counter = 0
const nextKey = () => `row-${String((counter += 1))}`

export const newDatabaseDraft = (instanceId = ''): DatabaseDraft => ({
  key: nextKey(),
  instanceId,
  databasesText: '',
})

export const newComposeDraft = (project = ''): ComposeDraft => ({
  key: nextKey(),
  project,
  includeEnvFiles: true,
})

/** The names typed in a draft, in order, without blanks or duplicates. */
export function databaseNames(text: string): string[] {
  return [...new Set(text.split(/[\s,;]+/).filter((name) => name !== ''))]
}

export function toDatabaseDrafts(sources: readonly JobSource[]): DatabaseDraft[] {
  return sources.flatMap((s) =>
    s.type === 'database'
      ? [{ key: nextKey(), instanceId: s.instanceId, databasesText: s.databases.join(', ') }]
      : [],
  )
}

export function toComposeDrafts(sources: readonly JobSource[]): ComposeDraft[] {
  return sources.flatMap((s) =>
    s.type === 'compose' ? [{ key: nextKey(), project: s.project, includeEnvFiles: s.includeEnvFiles }] : [],
  )
}

export function toConsistencyDraft(
  consistency: DockerConsistency | null | undefined,
): ConsistencyDraft | null {
  return consistency === null || consistency === undefined
    ? null
    : { project: consistency.project, maxStopSeconds: String(consistency.maxStopSeconds) }
}

export function toDatabaseSources(drafts: readonly DatabaseDraft[]): DatabaseSource[] {
  return drafts.map((d) => ({
    type: 'database',
    instanceId: d.instanceId,
    databases: databaseNames(d.databasesText),
  }))
}

export function toComposeSources(drafts: readonly ComposeDraft[]): ComposeSource[] {
  return drafts.map((d) => ({ type: 'compose', project: d.project, includeEnvFiles: d.includeEnvFiles }))
}

export function toConsistencyRequest(draft: ConsistencyDraft | null): DockerConsistency | null {
  return draft === null ? null : { project: draft.project, maxStopSeconds: Number(draft.maxStopSeconds) }
}

export type TypedSourceIssue =
  | 'databaseInstance'
  | 'databaseDuplicate'
  | 'databaseName'
  | 'databaseWhole'
  | 'composeProject'
  | 'composeDuplicate'
  | 'consistencyProject'
  | 'consistencySeconds'

/** What the server refuses with a 400, found before sending. `engineOf` gives the engine of an instance (unknown while it loads). */
export function validateTypedSources(
  databases: readonly DatabaseDraft[],
  compose: readonly ComposeDraft[],
  consistency: ConsistencyDraft | null,
  engineOf: (instanceId: string) => DatabaseEngine | undefined,
): TypedSourceIssue[] {
  const issues = new Set<TypedSourceIssue>()
  const seen = new Set<string>()
  for (const draft of databases) {
    if (draft.instanceId === '') issues.add('databaseInstance')
    else if (seen.has(draft.instanceId)) issues.add('databaseDuplicate')
    seen.add(draft.instanceId)
    const names = databaseNames(draft.databasesText)
    const engine = engineOf(draft.instanceId)
    if (engine !== undefined && isSavedWhole(engine) && names.length > 0) issues.add('databaseWhole')
    if (names.some((name) => !databaseNamePattern.test(name))) issues.add('databaseName')
  }
  const projects = new Set<string>()
  for (const draft of compose) {
    if (draft.project === '') issues.add('composeProject')
    else if (projects.has(draft.project)) issues.add('composeDuplicate')
    projects.add(draft.project)
  }
  if (consistency !== null) {
    if (consistency.project === '') issues.add('consistencyProject')
    const seconds = Number(consistency.maxStopSeconds)
    if (
      consistency.maxStopSeconds.trim() === '' ||
      !Number.isInteger(seconds) ||
      seconds < consistencyBounds.min ||
      seconds > consistencyBounds.max
    ) {
      issues.add('consistencySeconds')
    }
  }
  return [...issues]
}
