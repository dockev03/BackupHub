#!/usr/bin/env node
// License gate for npm dependencies (CLAUDE.md: MIT-compatible licenses only, no GPL/AGPL shipped).
// - Production dependencies (bundled into the UI) must use an allow-listed license.
// - Development dependencies are never shipped; they only fail on strong copyleft (GPL/AGPL).
// Exceptions must be justified in license-exceptions.json ({ "package@version": "reason" }).
import { execFileSync } from 'node:child_process'
import { existsSync, readFileSync } from 'node:fs'
import { join } from 'node:path'

const allowed = new Set([
  'MIT',
  'MIT-0',
  'ISC',
  '0BSD',
  'BSD-2-Clause',
  'BSD-3-Clause',
  'Apache-2.0',
  'MS-PL',
  'CC0-1.0',
  'CC-BY-4.0',
  'Unlicense',
  'BlueOak-1.0.0',
  'Python-2.0',
  'Zlib',
  // Fonts (self-hosted Plus Jakarta Sans and JetBrains Mono): permissive font license.
  'OFL-1.1',
])
const copyleft = /^(A?GPL|GPL)-/i

const root = process.cwd()
const exceptionsFile = join(root, 'license-exceptions.json')
const exceptions = existsSync(exceptionsFile) ? JSON.parse(readFileSync(exceptionsFile, 'utf8')) : {}

/** Flattens `npm ls --all --json` into name@version -> path. */
function collect(omitDev) {
  const args = ['ls', '--all', '--json', '--long']
  if (omitDev) args.push('--omit=dev')
  let output
  try {
    output = execFileSync('npm', args, {
      cwd: root,
      encoding: 'utf8',
      maxBuffer: 64 * 1024 * 1024,
      stdio: ['ignore', 'pipe', 'ignore'],
    })
  } catch (error) {
    output = error.stdout // npm ls exits non-zero on peer warnings; the JSON is still complete
  }
  const found = new Map()
  const walk = (deps) => {
    for (const [name, info] of Object.entries(deps ?? {})) {
      if (!info.version || !info.path) continue
      const id = `${name}@${info.version}`
      if (!found.has(id)) {
        found.set(id, info.path)
        walk(info.dependencies)
      }
    }
  }
  walk(JSON.parse(output).dependencies)
  return found
}

function licenseOf(path) {
  const pkg = JSON.parse(readFileSync(join(path, 'package.json'), 'utf8'))
  if (typeof pkg.license === 'string') return pkg.license
  if (pkg.license?.type) return pkg.license.type
  if (Array.isArray(pkg.licenses)) return pkg.licenses.map((l) => l.type ?? l).join(' OR ')
  return 'UNKNOWN'
}

/** Minimal SPDX evaluation: OR needs one acceptable branch, AND needs all. */
function satisfies(expression, accept) {
  const clean = expression.replace(/[()]/g, ' ').trim()
  if (/\s+OR\s+/i.test(clean)) return clean.split(/\s+OR\s+/i).some((part) => satisfies(part, accept))
  if (/\s+AND\s+/i.test(clean)) return clean.split(/\s+AND\s+/i).every((part) => satisfies(part, accept))
  return accept(clean.replace(/\+$/, '').trim())
}

const production = collect(true)
const all = collect(false)
const failures = []

for (const [id, path] of all) {
  if (id.startsWith('backuphub-web@') || exceptions[id]) continue
  const license = licenseOf(path)
  if (production.has(id)) {
    if (!satisfies(license, (l) => allowed.has(l))) failures.push(`${id} (production): ${license}`)
  } else if (!satisfies(license, (l) => !copyleft.test(l) && l !== 'UNKNOWN')) {
    failures.push(`${id} (development): ${license}`)
  }
}

console.log(`Checked ${all.size} npm packages (${production.size} production).`)
if (failures.length > 0) {
  console.error('License policy violations:')
  for (const failure of failures) console.error(`  - ${failure}`)
  process.exit(1)
}
console.log('License policy: OK')
