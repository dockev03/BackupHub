import { useMutation, useQueryClient } from '@tanstack/react-query'
import { ApiError, apiRequest, type DownloadedFile } from '@/api/client'

const base = '/api/v1/configuration'

/** Bounds of the server (ADR-0017), checked before sending. */
export const configurationLimits = {
  passphraseMin: 12,
  passphraseMax: 1024,
  fileBytes: 16 * 1024 * 1024,
} as const

export type ImportMode = 'merge' | 'replace'

export type ImportAction = 'Add' | 'Update' | 'Unchanged' | 'Delete' | 'Skip' | 'Conflict'
export type AgentMatch = 'SameId' | 'Mapped' | 'Unresolved'

/** One line of the preview. A changed secret is reported as the field `secret`, never by its value. */
export interface ImportItem {
  kind: string
  key: string
  sourceId: string | null
  targetId: string | null
  action: ImportAction
  fields: string[]
  reason: string | null
}

export interface AgentResolution {
  sourceId: string
  name: string
  hostname: string
  targetId: string | null
  match: AgentMatch
  /** Active agents of this instance with the same name or host name. */
  candidates: string[]
}

export interface ImportCounts {
  added: number
  updated: number
  unchanged: number
  deleted: number
  skipped: number
  conflicts: number
}

export interface ImportPreview {
  exportedAt: string
  includesSecrets: boolean
  mode: 'Merge' | 'Replace'
  agents: AgentResolution[]
  items: ImportItem[]
  counts: ImportCounts
  /** False while a conflict remains: the import is refused. */
  canApply: boolean
  /** Names the differences: the import is refused when they changed since the preview. */
  fingerprint: string
}

export interface ExportFields {
  passphrase: string
  includeSecrets: boolean
  /** The current TOTP code, required with the secrets. */
  code?: string
}

export interface ImportFields {
  /** The file in base64. */
  file: string
  passphrase: string
  mode: ImportMode
  /** Agent of the file to agent of this instance. */
  agentMap: Record<string, string>
}

/** Stable codes of a refused export or import, with a text each. */
export const configurationErrorCodes = [
  'invalid_file_or_passphrase',
  'invalid_file',
  'unsupported_version',
  'invalid_code',
  'locked_out',
  'import_conflicts',
  'import_preview_stale',
  'configuration_busy',
  'keys_unreadable',
  'file_too_large',
] as const

export type ConfigurationErrorKey = (typeof configurationErrorCodes)[number] | 'generic'

export function configurationErrorKey(error: unknown): ConfigurationErrorKey {
  if (error instanceof ApiError) {
    const code = configurationErrorCodes.find((c) => c === error.code)
    if (code !== undefined) return code
    if (error.status === 413) return 'file_too_large'
    if (error.status === 429) return 'generic'
  }
  return 'generic'
}

/** The preview carried by a refused import (conflicts, stale preview), to show it again. */
export function previewOf(error: unknown): ImportPreview | null {
  if (!(error instanceof ApiError)) return null
  const body = error.body as { preview?: ImportPreview } | undefined
  return body?.preview ?? null
}

export function useExportConfiguration() {
  return useMutation({
    mutationFn: (fields: ExportFields) =>
      apiRequest<DownloadedFile>(`${base}/export`, { method: 'POST', json: fields, binary: true }),
  })
}

export function usePreviewImport() {
  return useMutation({
    mutationFn: (fields: ImportFields) =>
      apiRequest<ImportPreview>(`${base}/import/preview`, { method: 'POST', json: fields }),
  })
}

/** The import changes agents' jobs, destinations, notifications and the brand: everything is read again. */
export function useImportConfiguration() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (fields: ImportFields & { code: string; fingerprint: string }) =>
      apiRequest<ImportPreview>(`${base}/import`, { method: 'POST', json: fields }),
    onSuccess: () => client.invalidateQueries(),
  })
}

/** The bytes of a file as base64, without the `data:` prefix. */
export function readAsBase64(file: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onerror = () => {
      reject(new Error('read failed'))
    }
    reader.onload = () => {
      const text = typeof reader.result === 'string' ? reader.result : ''
      resolve(text.slice(text.indexOf(',') + 1))
    }
    reader.readAsDataURL(file)
  })
}

/** Hands a downloaded file to the browser. */
export function saveFile(file: DownloadedFile, fallbackName: string): void {
  const url = URL.createObjectURL(file.blob)
  const link = document.createElement('a')
  link.href = url
  link.download = file.filename ?? fallbackName
  document.body.append(link)
  link.click()
  link.remove()
  URL.revokeObjectURL(url)
}
