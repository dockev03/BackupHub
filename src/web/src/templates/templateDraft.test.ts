import { describe, expect, it } from 'vitest'
import {
  isValid,
  keptParts,
  placeholdersOf,
  toTemplateDraft,
  toTemplateRequest,
  validateTemplate,
} from './templateDraft'
import type { JobTemplate } from './templatesApi'

const template: JobTemplate = {
  id: 't1',
  builtIn: false,
  key: null,
  name: 'Volumes',
  description: null,
  parameters: [{ name: 'root', defaultValue: '/var/lib/docker/volumes' }],
  definition: {
    sources: [
      { type: 'path', path: '{root}' },
      { type: 'compose', project: 'web', includeEnvFiles: false },
      { type: 'database', instanceId: 'i1', databases: [] },
    ],
    excludes: ['*.tmp'],
    schedule: { cron: '0 2 * * *', timeZone: 'Europe/Paris', catchUp: true },
    retention: {
      keepLast: null,
      keepDaily: 7,
      keepWeekly: null,
      keepMonthly: null,
      keepYearly: null,
      pruneMode: null,
    },
    hooks: { preHook: 'stop-db', postHook: null, continueOnPreHookFailure: false },
    bandwidth: { defaultKiBPerSecond: 512, timeZone: 'Europe/Paris', windows: [] },
    dockerConsistency: { project: 'web', maxStopSeconds: 60 },
  },
  createdAt: null,
  updatedAt: null,
}

describe('template draft', () => {
  it('finds the placeholders of paths, projects and exclusions', () => {
    const draft = toTemplateDraft(template)
    draft.excludes = '{root}/cache\n*.{tmp,log}'
    expect(placeholdersOf(draft)).toEqual(['root'])
  })

  it('refuses an undeclared placeholder, a duplicate name, a bad name and no source', () => {
    const draft = toTemplateDraft(template)
    draft.paths = '{missing}/x'
    draft.parameters = [
      { name: 'root', defaultValue: '' },
      { name: 'root', defaultValue: '' },
      { name: '1bad', defaultValue: '' },
    ]
    const { issues, undeclared } = validateTemplate(draft, 1)
    expect(issues).toEqual(expect.arrayContaining(['undeclared', 'parameterDuplicate', 'parameterName']))
    expect(undeclared).toEqual(['missing'])

    const empty = toTemplateDraft()
    expect(validateTemplate(empty).issues).toEqual(expect.arrayContaining(['name', 'sources']))
    expect(isValid(validateTemplate(toTemplateDraft(template), 1))).toBe(true)
  })

  it('keeps what the screen does not edit when saving', () => {
    const draft = toTemplateDraft(template)
    draft.name = '  Volumes 2  '
    draft.paths = '{root}\n/etc'
    const request = toTemplateRequest(draft, template)
    expect(request.name).toBe('Volumes 2')
    expect(request.definition.hooks).toEqual(template.definition.hooks)
    expect(request.definition.bandwidth).toEqual(template.definition.bandwidth)
    expect(request.definition.dockerConsistency).toEqual(template.definition.dockerConsistency)
    expect(request.definition.sources).toEqual([
      { type: 'path', path: '{root}' },
      { type: 'path', path: '/etc' },
      { type: 'compose', project: 'web', includeEnvFiles: false },
      { type: 'database', instanceId: 'i1', databases: [] },
    ])
    expect(request.parameters).toEqual([{ name: 'root', defaultValue: '/var/lib/docker/volumes' }])
    expect(keptParts(template)).toEqual(['hooks', 'bandwidth', 'dockerConsistency', 'databases'])
  })

  it('sends an empty default as a required parameter and a null-count retention as zero', () => {
    const draft = toTemplateDraft(template)
    draft.parameters = [{ name: 'user', defaultValue: '' }]
    draft.paths = 'C:\\Users\\{user}'
    const request = toTemplateRequest(draft, template)
    expect(request.parameters).toEqual([{ name: 'user', defaultValue: null }])
    expect(request.definition.retention).toMatchObject({ keepLast: 0, keepDaily: 7, keepWeekly: 0 })
  })
})
