import { describe, expect, it } from 'vitest'

type Json = string | number | boolean | null | Json[] | { [key: string]: Json }

function flatten(value: Json, prefix = ''): string[] {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) {
    return [prefix]
  }
  return Object.entries(value).flatMap(([k, v]) => flatten(v, prefix ? `${prefix}.${k}` : k))
}

/** Plural suffixes differ between languages (e.g. _many); compare the base key. */
const normalize = (key: string) => key.replace(/_(zero|one|two|few|many|other)$/, '')

// Every locales/<locale>/<namespace>.json file, discovered at build time.
const files = import.meta.glob<Json>('../locales/*/*.json', { eager: true, import: 'default' })
const catalog = new Map<string, Map<string, Json>>()
for (const [path, content] of Object.entries(files)) {
  const [, locale = '', ns = ''] = /locales\/([^/]+)\/([^/]+)$/.exec(path) ?? []
  const namespacesOfLocale = catalog.get(locale) ?? new Map<string, Json>()
  namespacesOfLocale.set(ns, content)
  catalog.set(locale, namespacesOfLocale)
}

function load(locale: string, ns: string): Json {
  const content = catalog.get(locale)?.get(ns)
  if (content === undefined) {
    throw new Error(`Missing ${locale}/${ns}`)
  }
  return content
}

const locales = [...catalog.keys()]
const namespaces = [...(catalog.get('fr')?.keys() ?? [])]

describe('translation files', () => {
  it('ships French and English', () => {
    expect(locales.sort()).toEqual(['en', 'fr'])
  })

  for (const locale of locales) {
    it(`${locale} has exactly the same namespaces as fr`, () => {
      expect([...(catalog.get(locale)?.keys() ?? [])].sort()).toEqual([...namespaces].sort())
    })

    for (const ns of namespaces) {
      it(`${locale}/${ns} has the same keys as fr/${ns}`, () => {
        const reference = new Set(flatten(load('fr', ns)).map(normalize))
        const actual = new Set(flatten(load(locale, ns)).map(normalize))
        expect([...actual].sort()).toEqual([...reference].sort())
      })

      it(`${locale}/${ns} has no empty value and never hard-codes the product name`, () => {
        const values = JSON.stringify(load(locale, ns))
        expect(values).not.toMatch(/:\s*""/)
        expect(values).not.toMatch(/BackupHub/i)
      })
    }
  }
})
