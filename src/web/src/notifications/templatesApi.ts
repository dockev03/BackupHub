import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiError, apiRequest } from '@/api/client'
import { notificationsKey } from './notificationsApi'

const base = '/api/v1/notifications'

/** The two kinds of template: an e-mail (subject, HTML, text) and a chat message (text only). */
export const templateKinds = ['email', 'text'] as const
export type TemplateKind = (typeof templateKinds)[number]
export const templateLocales = ['fr', 'en'] as const
export type TemplateLocale = (typeof templateLocales)[number]

export const maxSubject = 500
export const maxHtml = 65_536
export const maxText = 16_384

/** GET /templates: one row per event, language and kind. */
export interface TemplateSummary {
  event: string
  locale: TemplateLocale
  kind: TemplateKind
  customized: boolean
  updatedAt: string | null
}

/** A source: the subject and the HTML for an e-mail only. */
export interface TemplateSource {
  subject: string | null
  html: string | null
  text: string
}

export interface MessageTemplate {
  event: string
  locale: TemplateLocale
  kind: TemplateKind
  customized: boolean
  updatedAt: string | null
  source: TemplateSource
  default: TemplateSource
  variables: string[]
}

export interface TemplatePreview {
  subject: string | null
  html: string | null
  text: string
}

export interface TemplateKey {
  event: string
  locale: TemplateLocale
  kind: TemplateKind
}

const pathOf = (key: TemplateKey) => `${base}/templates/${key.event}/${key.locale}/${key.kind}`

export function useTemplates() {
  return useQuery({
    queryKey: [...notificationsKey, 'templates'],
    queryFn: ({ signal }) => apiRequest<TemplateSummary[]>(`${base}/templates`, { signal }),
  })
}

export function useTemplate(key: TemplateKey) {
  return useQuery({
    queryKey: [...notificationsKey, 'template', key.event, key.locale, key.kind],
    queryFn: ({ signal }) => apiRequest<MessageTemplate>(pathOf(key), { signal }),
  })
}

/** Saving or resetting changes the list (the « customised » mark) and the template itself. */
function useRefresh() {
  const client = useQueryClient()
  return () => client.invalidateQueries({ queryKey: notificationsKey })
}

export function useSaveTemplate(key: TemplateKey) {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: (source: TemplateSource) => {
      const body = key.kind === 'email' ? source : { text: source.text }
      return apiRequest<MessageTemplate>(pathOf(key), { method: 'PUT', json: body })
    },
    onSuccess: refresh,
  })
}

export function useResetTemplate(key: TemplateKey) {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: () => apiRequest<MessageTemplate>(pathOf(key), { method: 'DELETE' }),
    onSuccess: refresh,
  })
}

/** Renders a source that is not saved, on sample data: the answer follows what is typed. */
export function useTemplatePreview(key: TemplateKey, source: TemplateSource) {
  return useQuery({
    queryKey: [...notificationsKey, 'preview', key.event, key.locale, key.kind, source],
    queryFn: ({ signal }) =>
      apiRequest<TemplatePreview>(`${base}/templates/preview`, {
        method: 'POST',
        json: {
          ...key,
          ...(key.kind === 'email' ? { subject: source.subject ?? '', html: source.html ?? '' } : {}),
          text: source.text,
        },
        signal,
      }),
    placeholderData: keepPreviousData,
    retry: false,
    staleTime: Infinity,
  })
}

/** The error of a template, by field (`subject`, `html`, `text`), as the server words it. */
export function templateErrorsOf(error: unknown): Record<string, string> {
  if (!(error instanceof ApiError) || error.status !== 400) return {}
  return Object.fromEntries(
    Object.entries(error.errors).flatMap(([field, messages]) => {
      const first = messages[0]
      return first === undefined ? [] : [[field.toLowerCase(), first] as const]
    }),
  )
}

/* Weekly report and anomaly factor (F33, F35). */

export const reportDays = [
  'monday',
  'tuesday',
  'wednesday',
  'thursday',
  'friday',
  'saturday',
  'sunday',
] as const
export type ReportDay = (typeof reportDays)[number]

export const anomalyFactorRange = { min: 2, max: 20 } as const

export interface NotificationSettings {
  reportDay: ReportDay
  reportHour: number
  reportTimeZone: string
  anomalyFactor: number
  lastReportAt: string | null
  nextReportAt: string
}

export type NotificationSettingsInput = Pick<
  NotificationSettings,
  'reportDay' | 'reportHour' | 'reportTimeZone' | 'anomalyFactor'
>

export function useNotificationSettings() {
  return useQuery({
    queryKey: [...notificationsKey, 'settings'],
    queryFn: ({ signal }) => apiRequest<NotificationSettings>(`${base}/settings`, { signal }),
  })
}

export function useSaveNotificationSettings() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: (input: NotificationSettingsInput) =>
      apiRequest<NotificationSettings>(`${base}/settings`, { method: 'PUT', json: input }),
    onSuccess: refresh,
  })
}

export function useSendReportNow() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: () => apiRequest<{ queued: number }>(`${base}/report/send`, { method: 'POST' }),
    // The report goes through the send log.
    onSuccess: refresh,
  })
}
