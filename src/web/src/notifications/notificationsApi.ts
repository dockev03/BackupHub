import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiError, apiRequest } from '@/api/client'

/** The channel types of the server (docs/NOTIFICATIONS.md). */
export const channelTypes = [
  'email',
  'webhook',
  'discord',
  'slack',
  'telegram',
  'ntfy',
  'uptimeKuma',
  'healthchecks',
] as const
export type ChannelType = (typeof channelTypes)[number]

/** Uptime Kuma and Healthchecks are monitors: one job, a ping per run, no anti-burst. */
export const isMonitorType = (type: ChannelType) => type === 'uptimeKuma' || type === 'healthchecks'

export const ruleEvents = [
  'runFailed',
  'runSucceeded',
  'jobLate',
  'agentOffline',
  'certificateExpiring',
  'quotaNearlyFull',
  'integrityFailed',
  'restoreTestFailed',
  'deletionRequested',
  'anomaly',
  'weeklyReport',
] as const
export type RuleEvent = (typeof ruleEvents)[number]

/** A monitor takes a run's outcome only. */
export const monitorEvents: readonly RuleEvent[] = ['runSucceeded', 'runFailed']

/** The events a rule may announce the return to normal of. */
export const recoveryEvents: readonly RuleEvent[] = ['runFailed', 'jobLate', 'agentOffline']

export interface ThresholdSpec {
  min: number
  max: number
  /** Empty means the default of the server (the tenant's quota threshold for the quota). */
  defaultValue: number | null
  unit: 'minutes' | 'days' | 'percent'
}

export type ThresholdEvent = 'agentOffline' | 'certificateExpiring' | 'quotaNearlyFull'

export const thresholdSpecs: Record<ThresholdEvent, ThresholdSpec> = {
  agentOffline: { min: 5, max: 10_080, defaultValue: 15, unit: 'minutes' },
  certificateExpiring: { min: 1, max: 60, defaultValue: 14, unit: 'days' },
  quotaNearlyFull: { min: 50, max: 99, defaultValue: null, unit: 'percent' },
}

export const isThresholdEvent = (event: RuleEvent): event is ThresholdEvent => event in thresholdSpecs

/** What the send log may name beyond the events of a rule. */
export const deliveryEvents = [...ruleEvents, 'agentOnline', 'recovered', 'test'] as const
export type DeliveryEvent = (typeof deliveryEvents)[number]
export const deliveryEventOf = (event: string) => deliveryEvents.find((e) => e === event)
export const channelTypeOf = (type: string) => channelTypes.find((c) => c === type)

/** The addresses typed in the box: separated by commas, semicolons, spaces or lines. */
export const parseRecipients = (text: string) =>
  text
    .split(/[\s,;]+/)
    .map((s) => s.trim())
    .filter((s) => s !== '')

export const maxCooldownMinutes = 1440
export const maxGroupSeconds = 3600
export const maxRecipients = 10
export const maxFilterItems = 50
export const defaultCooldownMinutes = 30

/** GET /api/v1/notifications/channels: never the URL nor the token, only whether there is one and the URL's host. */
export interface NotificationChannel {
  id: string
  type: ChannelType
  name: string
  enabled: boolean
  isDefault: boolean
  recipients: string[]
  chatId: string | null
  hasUrl: boolean
  urlHost: string | null
  hasToken: boolean
  ruleCount: number
  createdAt: string
  updatedAt: string
}

export interface ChannelInput {
  type: ChannelType
  name: string
  enabled: boolean
  recipients?: string[]
  chatId?: string
  /** Absent on an update: the current URL is kept. */
  url?: string
  /** Absent on an update: the current token is kept. */
  token?: string
  clearToken?: boolean
}

export interface RuleFilter {
  agentIds: string[]
  groupIds: string[]
  jobIds: string[]
}

export interface NotificationRule {
  id: string
  name: string
  event: RuleEvent
  channelId: string
  enabled: boolean
  filter: RuleFilter
  recipients: string[]
  threshold: number | null
  cooldownMinutes: number
  groupSeconds: number
  notifyRecovery: boolean
  /** Set for the rules of a job's e-mail alerts (F36): they change with the job only. */
  ownerJobId: string | null
  createdAt: string
  updatedAt: string
}

export interface RuleInput {
  name: string
  event: RuleEvent
  channelId: string
  enabled: boolean
  filter: RuleFilter
  recipients?: string[]
  threshold?: number | null
  cooldownMinutes: number
  groupSeconds: number
  notifyRecovery: boolean
}

export type DeliveryStatus = 'pending' | 'sent' | 'failed'

export interface NotificationDelivery {
  id: string
  channelId: string | null
  channelType: string
  channelName: string
  ruleId: string | null
  event: string
  subjects: string[]
  recipients: string[]
  status: DeliveryStatus
  attempts: number
  lastError: string | null
  createdAt: string
  sentAt: string | null
  nextAttemptAt: string
}

export const notificationsKey = ['notifications'] as const
const base = '/api/v1/notifications'
export const deliveriesPageSize = 50

export function useChannels() {
  return useQuery({
    queryKey: [...notificationsKey, 'channels'],
    queryFn: ({ signal }) => apiRequest<NotificationChannel[]>(`${base}/channels`, { signal }),
  })
}

export function useRules() {
  return useQuery({
    queryKey: [...notificationsKey, 'rules'],
    queryFn: ({ signal }) => apiRequest<NotificationRule[]>(`${base}/rules`, { signal }),
  })
}

export function useDeliveries(limit: number) {
  return useQuery({
    queryKey: [...notificationsKey, 'deliveries', limit],
    queryFn: ({ signal }) =>
      apiRequest<NotificationDelivery[]>(`${base}/deliveries?limit=${limit}`, { signal }),
  })
}

/** Channels, rules and the send log change together (a rule count, a deleted channel's pending messages). */
function useRefresh() {
  const client = useQueryClient()
  return () => client.invalidateQueries({ queryKey: notificationsKey })
}

/** Creates a channel, or updates it when `id` is given. */
export function useSaveChannel() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: ({ id, input }: { id: string | null; input: ChannelInput }) =>
      id === null
        ? apiRequest<NotificationChannel>(`${base}/channels`, { method: 'POST', json: input })
        : apiRequest<NotificationChannel>(`${base}/channels/${id}`, { method: 'PUT', json: input }),
    onSuccess: refresh,
  })
}

export function useDeleteChannel() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: (id: string) => apiRequest<undefined>(`${base}/channels/${id}`, { method: 'DELETE' }),
    onSuccess: refresh,
  })
}

export function useTestChannel() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: (id: string) =>
      apiRequest<{ sent: boolean }>(`${base}/channels/${id}/test`, { method: 'POST' }),
    // A test goes through the send log too.
    onSettled: refresh,
  })
}

/** Creates a rule, or updates it when `id` is given. */
export function useSaveRule() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: ({ id, input }: { id: string | null; input: RuleInput }) =>
      id === null
        ? apiRequest<NotificationRule>(`${base}/rules`, { method: 'POST', json: input })
        : apiRequest<NotificationRule>(`${base}/rules/${id}`, { method: 'PUT', json: input }),
    onSuccess: refresh,
  })
}

export function useDeleteRule() {
  const refresh = useRefresh()
  return useMutation({
    mutationFn: (id: string) => apiRequest<undefined>(`${base}/rules/${id}`, { method: 'DELETE' }),
    onSuccess: refresh,
  })
}

const refusedCodes = ['channel_in_use', 'channel_default', 'rule_owned_by_job'] as const
export type NotificationFailure =
  (typeof refusedCodes)[number] | 'invalid' | 'notFound' | 'forbidden' | 'generic'

/** What a failed call of the notification API means, from the `code` of the problem details. */
export function notificationFailureOf(error: unknown): NotificationFailure | null {
  if (error === null || error === undefined) return null
  if (error instanceof ApiError) {
    const code = refusedCodes.find((c) => c === error.code)
    if (code !== undefined) return code
    if (error.status === 400) return 'invalid'
    if (error.status === 403) return 'forbidden'
    if (error.status === 404) return 'notFound'
  }
  return 'generic'
}

/** The messages of a validation problem (the server's own words, short, never a secret). */
export function validationMessagesOf(error: unknown): string[] {
  if (!(error instanceof ApiError) || error.status !== 400) return []
  return Object.values(error.errors).flat()
}

const testCodes = [
  'no_recipient',
  'smtp_not_configured',
  'private_network_blocked',
  'connection_failed',
  'timeout',
  'invalid_url',
] as const

export type TestFailure =
  { kind: (typeof testCodes)[number] | 'redirect' | 'generic' } | { kind: 'http'; status: string }

/**
 * Why « Send a test » did not send. A refusal that needs no attempt (no recipient, SMTP not set up, private network)
 * answers with its own `code`; any other failure answers `send_failed`, the precise code (`http_503`, `timeout`,
 * `redirect_refused_302`...) being the `message` of the problem.
 */
export function testFailureOf(error: unknown): TestFailure {
  if (error instanceof ApiError) {
    const code = error.code === 'send_failed' ? error.detail : error.code
    if (code !== undefined) {
      const http = /^http_(\d{3})$/.exec(code)
      if (http?.[1] !== undefined) return { kind: 'http', status: http[1] }
      if (code.startsWith('redirect_refused')) return { kind: 'redirect' }
      const known = testCodes.find((c) => c === code)
      if (known !== undefined) return { kind: known }
    }
  }
  return { kind: 'generic' }
}
