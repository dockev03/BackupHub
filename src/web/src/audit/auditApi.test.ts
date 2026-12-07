/// <reference types="node" />
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it } from 'vitest'
import i18n from '@/i18n'
import { auditActions, auditQueryString } from './auditApi'

describe('audit actions', () => {
  it('lists exactly the actions of the server enum, so a new one cannot be forgotten', () => {
    // `npm test` runs from src/web: the domain project is its sibling.
    const source = readFileSync(
      resolve(process.cwd(), '..', 'BackupHub.Domain', 'Audit', 'AuditAction.cs'),
      'utf8',
    )
    const body = source.slice(source.indexOf('enum AuditAction'))
    // Enum members: a bare identifier followed by a comma, outside the doc comments.
    const members = [...body.matchAll(/^\s{4}([A-Z][A-Za-z]+),\s*$/gm)].map((match) => match[1])

    expect([...auditActions].sort()).toEqual([...members].sort())
  })

  it.each(['fr', 'en'])('has a label in %s for every action, including the brand ones', (lng) => {
    const t = i18n.getFixedT(lng)
    for (const action of auditActions) {
      const label = t(`audit.actions.${action}`, { defaultValue: '' })
      expect(label, `${lng}: ${action}`).not.toBe('')
      expect(label).not.toBe(action)
    }
  })
})

describe('auditQueryString', () => {
  it('sends only the filters that are set', () => {
    expect(auditQueryString({ page: 1, pageSize: 25 })).toBe('page=1&pageSize=25')
    expect(
      auditQueryString({
        page: 2,
        pageSize: 25,
        action: 'BrandUpdated',
        success: false,
        from: '2026-01-01T00:00:00.000Z',
        to: '2026-01-02T00:00:00.000Z',
      }),
    ).toBe(
      'page=2&pageSize=25&action=BrandUpdated&success=false&from=2026-01-01T00%3A00%3A00.000Z&to=2026-01-02T00%3A00%3A00.000Z',
    )
  })
})
