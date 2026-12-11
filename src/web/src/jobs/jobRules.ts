/** Bounds the server enforces (docs/phases/PHASE-04, notes 4b); the editor checks the same ones and shows its own texts. */
export const jobLimits = { name: 64, sources: 64, excludes: 128, pattern: 1024 } as const

/** One entry per non-empty line, trimmed. */
export function lines(text: string): string[] {
  return text
    .split('\n')
    .map((line) => line.trim())
    .filter((line) => line !== '')
}

export type JobIssue =
  'name' | 'sources' | 'tooManySources' | 'tooManyExcludes' | 'patternLength' | 'sourceRelative'

/** Absolute POSIX path or drive path; the agent and the server check the rest (roots, canonical form). */
const absolutePath = /^(\/|[A-Za-z]:[\\/])/

/** @param otherSources Sources of another kind next to the paths (databases, Compose projects): they count in the limits. */
export function validateJob(
  name: string,
  sources: string[],
  excludes: string[],
  otherSources = 0,
): JobIssue[] {
  const issues: JobIssue[] = []
  const trimmed = name.trim()
  if (trimmed === '' || trimmed.length > jobLimits.name) issues.push('name')
  if (sources.length + otherSources === 0) issues.push('sources')
  if (sources.length + otherSources > jobLimits.sources) issues.push('tooManySources')
  if (sources.some((source) => !absolutePath.test(source))) issues.push('sourceRelative')
  if (excludes.length > jobLimits.excludes) issues.push('tooManyExcludes')
  if (excludes.some((pattern) => pattern.length > jobLimits.pattern)) issues.push('patternLength')
  return issues
}
