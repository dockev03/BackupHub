/** How an agent writes its paths: `/` on Linux and macOS, `\` on Windows (comparison ignores case there). */
export type PathStyle = 'posix' | 'windows'

export function pathStyle(os: string): PathStyle {
  return os === 'windows' ? 'windows' : 'posix'
}

const separatorOf = (style: PathStyle) => (style === 'windows' ? '\\' : '/')
const fold = (path: string, style: PathStyle) => (style === 'windows' ? path.toLowerCase() : path)

/** Drops trailing separators, except on a root (`/` or `C:\`). */
function trimEnd(path: string, style: PathStyle): string {
  const separator = separatorOf(style)
  let end = path.length
  while (end > 1 && path[end - 1] === separator) end--
  const trimmed = path.slice(0, end)
  return style === 'windows' && /^[A-Za-z]:$/.test(trimmed) ? trimmed + separator : trimmed
}

/** The path of `name` inside `parent`; an empty parent is the list of roots, where names are already absolute. */
export function joinPath(parent: string, name: string, style: PathStyle): string {
  if (parent === '') return name
  const separator = separatorOf(style)
  return parent.endsWith(separator) ? parent + name : parent + separator + name
}

/** True when `path` is `ancestor` or lies below it (on a segment boundary: `/data2` is not under `/data`). */
export function isWithin(path: string, ancestor: string, style: PathStyle): boolean {
  const base = fold(trimEnd(ancestor, style), style)
  const target = fold(trimEnd(path, style), style)
  if (target === base) return true
  const separator = separatorOf(style)
  return target.startsWith(base.endsWith(separator) ? base : base + separator)
}

export function samePath(a: string, b: string, style: PathStyle): boolean {
  return fold(trimEnd(a, style), style) === fold(trimEnd(b, style), style)
}

/** The deepest root that contains `path`. */
export function rootOf(path: string, roots: readonly string[], style: PathStyle): string | undefined {
  let found: string | undefined
  for (const root of roots) {
    if (isWithin(path, root, style) && (found === undefined || root.length > found.length)) found = root
  }
  return found
}

/** The folder above `path`; `''` (the list of roots) for a root, an empty path or a path under no root. */
export function parentPath(path: string, roots: readonly string[], style: PathStyle): string {
  if (path === '' || roots.some((root) => samePath(root, path, style))) return ''
  if (rootOf(path, roots, style) === undefined) return ''
  const separator = separatorOf(style)
  const trimmed = trimEnd(path, style)
  const cut = trimmed.lastIndexOf(separator)
  if (cut < 0) return ''
  if (cut === 0) return separator
  const parent = trimmed.slice(0, cut)
  return style === 'windows' && /^[A-Za-z]:$/.test(parent) ? parent + separator : parent
}

export interface Crumb {
  label: string
  path: string
}

/** The trail from the root that contains `path` down to it (the root itself is shown as written). */
export function breadcrumb(path: string, roots: readonly string[], style: PathStyle): Crumb[] {
  if (path === '') return []
  const root = rootOf(path, roots, style)
  if (root === undefined) return [{ label: path, path }]
  const crumbs: Crumb[] = [{ label: root, path: root }]
  const rest = trimEnd(path, style).slice(trimEnd(root, style).length)
  let current = root
  for (const segment of rest.split(separatorOf(style)).filter((part) => part !== '')) {
    current = joinPath(current, segment, style)
    crumbs.push({ label: segment, path: current })
  }
  return crumbs
}
