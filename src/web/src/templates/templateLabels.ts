import type { TFunction } from 'i18next'
import { ApiError } from '@/api/client'
import type { JobTemplate } from './templatesApi'

const builtInKeys = ['docker-volumes', 'container-databases', 'windows-user-profile', 'etc-folder'] as const

/** The name of a template: a built-in one is translated from its key (the server stores it in English). */
export function templateName(t: TFunction, template: Pick<JobTemplate, 'builtIn' | 'key' | 'name'>): string {
  const key = builtInKeys.find((k) => k === template.key)
  return template.builtIn && key !== undefined ? t(`templates.builtIn.${key}.name`) : template.name
}

export function templateDescription(
  t: TFunction,
  template: Pick<JobTemplate, 'builtIn' | 'key' | 'description'>,
): string | null {
  const key = builtInKeys.find((k) => k === template.key)
  return template.builtIn && key !== undefined
    ? t(`templates.builtIn.${key}.description`)
    : template.description
}

const templateCodes = ['template_name_taken', 'template_builtin', 'template_limit_reached'] as const

/** The stable code of a refused change of template, or `generic`. */
export function templateErrorKey(error: unknown): (typeof templateCodes)[number] | 'generic' {
  if (error instanceof ApiError) {
    const code = templateCodes.find((c) => c === error.code)
    if (code !== undefined) return code
  }
  return 'generic'
}
