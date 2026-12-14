import {
  toAlertsDraft,
  toAlertsRequest,
  validateAlerts,
  type AlertsDraft,
  type AlertsIssue,
} from '@/jobs/alertsDraft'
import { defaultAlerts, type ComposeSource, type JobSource, type PathSource } from '@/jobs/jobsApi'
import { jobLimits, lines } from '@/jobs/jobRules'
import {
  toRetentionDraft,
  toRetentionRequest,
  toScheduleDraft,
  toScheduleRequest,
  validateRetention,
  validateSchedule,
  type PruneMode,
  type Retention,
  type RetentionDraft,
  type RetentionIssue,
  type ScheduleDraft,
  type ScheduleIssue,
} from '@/jobs/schedule'
import type {
  JobTemplate,
  JobTemplateFields,
  TemplateDefinition,
  TemplateParameter,
  TemplateRetention,
} from './templatesApi'

/** Bounds of the server (`JobTemplate`): the editor checks the same ones before sending. */
export const templateLimits = {
  name: 64,
  description: 500,
  parameters: 10,
  parameterName: 32,
  value: 512,
} as const

const parameterNamePattern = /^[A-Za-z][A-Za-z0-9]*$/
const placeholderPattern = /\{([A-Za-z][A-Za-z0-9]{0,31})\}/g

export interface ParameterDraft {
  name: string
  /** Empty = the value is required when the template is applied. */
  defaultValue: string
}

export interface TemplateDraft {
  name: string
  description: string
  parameters: ParameterDraft[]
  /** One path per line, `{parameters}` allowed. */
  paths: string
  /** One Compose project per line, `{parameters}` allowed. */
  projects: string
  excludes: string
  schedule: ScheduleDraft
  retention: RetentionDraft
  alerts: AlertsDraft
}

export type TemplateIssue =
  | 'name'
  | 'description'
  | 'tooManyParameters'
  | 'parameterName'
  | 'parameterDuplicate'
  | 'parameterValue'
  | 'sources'
  | 'tooManySources'
  | 'tooManyExcludes'
  | 'patternLength'
  | 'undeclared'

export interface TemplateValidation {
  issues: TemplateIssue[]
  /** Placeholders used in a path, project or exclusion without a declared parameter. */
  undeclared: string[]
  schedule: ScheduleIssue[]
  retention: RetentionIssue[]
  alerts: AlertsIssue[]
}

const emptyRetention: Retention = {
  keepLast: 0,
  keepDaily: 0,
  keepWeekly: 0,
  keepMonthly: 0,
  keepYearly: 0,
  pruneMode: 'weekly',
}

export function retentionOf(stored: TemplateRetention | null | undefined): Retention | null {
  if (stored === null || stored === undefined) return null
  return {
    keepLast: stored.keepLast ?? emptyRetention.keepLast,
    keepDaily: stored.keepDaily ?? emptyRetention.keepDaily,
    keepWeekly: stored.keepWeekly ?? emptyRetention.keepWeekly,
    keepMonthly: stored.keepMonthly ?? emptyRetention.keepMonthly,
    keepYearly: stored.keepYearly ?? emptyRetention.keepYearly,
    pruneMode: stored.pruneMode === 'eachRun' ? ('eachRun' satisfies PruneMode) : 'weekly',
  }
}

/** The editor's state for a template, or for a new one (`template` undefined). */
export function toTemplateDraft(template?: JobTemplate, copyName?: string): TemplateDraft {
  const definition = template?.definition
  const sources = definition?.sources ?? []
  return {
    name: copyName ?? template?.name ?? '',
    description: template?.description ?? '',
    parameters: (template?.parameters ?? []).map((p) => ({
      name: p.name,
      defaultValue: p.defaultValue ?? '',
    })),
    paths: sources.flatMap((s) => (s.type === 'path' ? [s.path] : [])).join('\n'),
    projects: sources.flatMap((s) => (s.type === 'compose' ? [s.project] : [])).join('\n'),
    excludes: (definition?.excludes ?? []).join('\n'),
    schedule: toScheduleDraft(definition?.schedule ?? null, template === undefined),
    retention: toRetentionDraft(retentionOf(definition?.retention)),
    alerts: toAlertsDraft(definition?.alerts ?? defaultAlerts),
  }
}

/** The placeholders (`{name}`) of the paths, projects and exclusions, without duplicates. */
export function placeholdersOf(draft: Pick<TemplateDraft, 'paths' | 'projects' | 'excludes'>): string[] {
  const found = new Set<string>()
  for (const text of [draft.paths, draft.projects, draft.excludes]) {
    for (const match of text.matchAll(placeholderPattern)) {
      if (match[1] !== undefined) found.add(match[1])
    }
  }
  return [...found]
}

export function validateTemplate(draft: TemplateDraft, keptSources = 0): TemplateValidation {
  const issues: TemplateIssue[] = []
  const name = draft.name.trim()
  if (name === '' || name.length > templateLimits.name) issues.push('name')
  if (draft.description.trim().length > templateLimits.description) issues.push('description')

  if (draft.parameters.length > templateLimits.parameters) issues.push('tooManyParameters')
  const names = draft.parameters.map((p) => p.name.trim())
  if (names.some((n) => n.length > templateLimits.parameterName || !parameterNamePattern.test(n))) {
    issues.push('parameterName')
  }
  if (new Set(names).size !== names.length) issues.push('parameterDuplicate')
  if (draft.parameters.some((p) => p.defaultValue.length > templateLimits.value))
    issues.push('parameterValue')

  const sourceCount = lines(draft.paths).length + lines(draft.projects).length + keptSources
  if (sourceCount === 0) issues.push('sources')
  if (sourceCount > jobLimits.sources) issues.push('tooManySources')
  const excludes = lines(draft.excludes)
  if (excludes.length > jobLimits.excludes) issues.push('tooManyExcludes')
  if (excludes.some((e) => e.length > jobLimits.pattern)) issues.push('patternLength')

  const undeclared = placeholdersOf(draft).filter((p) => !names.includes(p))
  if (undeclared.length > 0) issues.push('undeclared')

  return {
    issues,
    undeclared,
    schedule: validateSchedule(draft.schedule),
    retention: validateRetention(draft.retention),
    alerts: validateAlerts(draft.alerts),
  }
}

export const isValid = (validation: TemplateValidation) =>
  validation.issues.length === 0 &&
  validation.schedule.length === 0 &&
  validation.retention.length === 0 &&
  validation.alerts.length === 0

/**
 * The API request. What the screen does not edit (hooks, upload limit, Docker consistency, database sources) comes from
 * `original` unchanged (decision D1): editing a template never drops it.
 */
export function toTemplateRequest(draft: TemplateDraft, original?: JobTemplate): JobTemplateFields {
  const kept: JobSource[] = (original?.definition.sources ?? []).filter((s) => s.type === 'database')
  const projectsBefore = new Map(
    (original?.definition.sources ?? [])
      .filter((s): s is ComposeSource => s.type === 'compose')
      .map((s) => [s.project, s.includeEnvFiles]),
  )
  const sources: JobSource[] = [
    ...lines(draft.paths).map((path): PathSource => ({ type: 'path', path })),
    ...lines(draft.projects).map((project): ComposeSource => ({
      type: 'compose',
      project,
      includeEnvFiles: projectsBefore.get(project) ?? true,
    })),
    ...kept,
  ]
  const description = draft.description.trim()
  const definition: TemplateDefinition = {
    sources,
    excludes: lines(draft.excludes),
    schedule: toScheduleRequest(draft.schedule),
    retention: toRetentionRequest(draft.retention),
    alerts: toAlertsRequest(draft.alerts),
    bandwidth: original?.definition.bandwidth ?? null,
    hooks: original?.definition.hooks ?? null,
    dockerConsistency: original?.definition.dockerConsistency ?? null,
  }
  return {
    name: draft.name.trim(),
    description: description === '' ? null : description,
    parameters: draft.parameters.map((p): TemplateParameter => ({
      name: p.name.trim(),
      defaultValue: p.defaultValue === '' ? null : p.defaultValue,
    })),
    definition,
  }
}

/** The parts of a template the screen cannot edit and keeps as they are, for the dialog's reminder. */
export function keptParts(
  template: JobTemplate | undefined,
): ('hooks' | 'bandwidth' | 'dockerConsistency' | 'databases')[] {
  const definition = template?.definition
  if (definition === undefined) return []
  const parts: ('hooks' | 'bandwidth' | 'dockerConsistency' | 'databases')[] = []
  const hooks = definition.hooks
  if (hooks !== null && hooks !== undefined && (hooks.preHook !== null || hooks.postHook !== null))
    parts.push('hooks')
  if (definition.bandwidth !== null && definition.bandwidth !== undefined) parts.push('bandwidth')
  if (definition.dockerConsistency !== null && definition.dockerConsistency !== undefined)
    parts.push('dockerConsistency')
  if (definition.sources.some((s) => s.type === 'database')) parts.push('databases')
  return parts
}

/** The number of database sources a template keeps (they count in the limit of sources). */
export const keptSourceCount = (template: JobTemplate | undefined) =>
  template?.definition.sources.filter((s) => s.type === 'database').length ?? 0
