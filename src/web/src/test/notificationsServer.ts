import type { JobAnomaly } from '@/anomalies/anomaliesApi'
import type {
  ChannelInput,
  NotificationChannel,
  NotificationDelivery,
  NotificationRule,
  RuleInput,
} from '@/notifications/notificationsApi'
import type {
  MessageTemplate,
  NotificationSettings,
  NotificationSettingsInput,
  TemplateSource,
} from '@/notifications/templatesApi'
import { respond } from './renderApp'

interface Problem {
  status: number
  code: string
  /** The `message` of the problem: for a send failure, the precise code (`http_503`). */
  message?: string
}

/** The notification endpoints of the fake server (08a-4). */
export interface FakeNotificationsState {
  channels: NotificationChannel[]
  rules: NotificationRule[]
  deliveries: NotificationDelivery[]
  /** Problem answered by the next POST /channels/{id}/test (nothing: the test is sent). */
  testFailure: Problem | null
  /** Problem answered by the next write (create, update, delete). */
  notificationFailure: Problem | null
  templates: MessageTemplate[]
  settings: NotificationSettings
  anomalies: JobAnomaly[]
  /** Number of enabled weekly report rules: none makes « send now » answer 409 no_report_rule. */
  reportRules: number
}

export const emptyNotificationsState = (): FakeNotificationsState => ({
  channels: [],
  rules: [],
  deliveries: [],
  testFailure: null,
  notificationFailure: null,
  templates: [],
  settings: notificationSettings(),
  anomalies: [],
  reportRules: 1,
})

export function notificationSettings(overrides: Partial<NotificationSettings> = {}): NotificationSettings {
  return {
    reportDay: 'monday',
    reportHour: 8,
    reportTimeZone: 'Europe/Paris',
    anomalyFactor: 5,
    lastReportAt: null,
    nextReportAt: '2026-12-14T07:00:00Z',
    ...overrides,
  }
}

export function template(
  event: string,
  overrides: Partial<MessageTemplate> & { locale?: 'fr' | 'en'; kind?: 'email' | 'text' } = {},
): MessageTemplate {
  const kind = overrides.kind ?? 'email'
  const source: TemplateSource =
    kind === 'email'
      ? { subject: '{{ subject }}', html: '<p>{{ title }}</p>', text: '{{ title }}' }
      : { subject: null, html: null, text: '{{ title }}' }
  return {
    event,
    locale: 'fr',
    kind,
    customized: false,
    updatedAt: null,
    source,
    default: source,
    variables: ['productName', 'title', 'subject', 'items'],
    ...overrides,
  }
}

export function anomaly(id: string, overrides: Partial<JobAnomaly> = {}): JobAnomaly {
  return {
    id,
    jobId: 'j1',
    jobName: 'Documents',
    runId: `run-${id}`,
    agentId: 'a1',
    metric: 'dataAdded',
    value: 1_610_612_736,
    usual: 104_857_600,
    ratio: 15.4,
    detectedAt: '2026-12-13T10:00:00Z',
    ...overrides,
  }
}

export function channel(id: string, overrides: Partial<NotificationChannel> = {}): NotificationChannel {
  return {
    id,
    type: 'webhook',
    name: `Canal ${id}`,
    enabled: true,
    isDefault: false,
    recipients: [],
    chatId: null,
    hasUrl: true,
    urlHost: 'hooks.example.org',
    hasToken: false,
    ruleCount: 0,
    createdAt: '2026-12-13T10:00:00Z',
    updatedAt: '2026-12-13T10:00:00Z',
    ...overrides,
  }
}

export function rule(
  id: string,
  channelId: string,
  overrides: Partial<NotificationRule> = {},
): NotificationRule {
  return {
    id,
    name: `Règle ${id}`,
    event: 'runFailed',
    channelId,
    enabled: true,
    filter: { agentIds: [], groupIds: [], jobIds: [] },
    recipients: [],
    threshold: null,
    cooldownMinutes: 30,
    groupSeconds: 0,
    notifyRecovery: true,
    ownerJobId: null,
    createdAt: '2026-12-13T10:00:00Z',
    updatedAt: '2026-12-13T10:00:00Z',
    ...overrides,
  }
}

export function delivery(id: string, overrides: Partial<NotificationDelivery> = {}): NotificationDelivery {
  return {
    id,
    channelId: 'c1',
    channelType: 'webhook',
    channelName: 'Canal c1',
    ruleId: null,
    event: 'runFailed',
    subjects: ['Documents'],
    recipients: [],
    status: 'sent',
    attempts: 1,
    lastError: null,
    createdAt: '2026-12-13T10:00:00Z',
    sentAt: '2026-12-13T10:00:02Z',
    nextAttemptAt: '2026-12-13T10:00:00Z',
    ...overrides,
  }
}

const problem = (p: Problem) =>
  respond(
    { title: p.code, code: p.code, ...(p.message === undefined ? {} : { message: p.message }) },
    p.status,
  )

export function handleNotifications(
  state: FakeNotificationsState,
  method: string,
  path: string,
  params: URLSearchParams,
  body: unknown,
): Response | undefined {
  if (path === '/api/v1/anomalies' && method === 'GET') {
    const jobId = params.get('jobId')
    const found = state.anomalies.filter((a) => jobId === null || a.jobId === jobId)
    return respond(found.slice(0, Number(params.get('limit') ?? '50')))
  }
  if (!path.startsWith('/api/v1/notifications/')) return undefined
  const route = path.slice('/api/v1/notifications/'.length)

  if (route === 'deliveries' && method === 'GET') {
    return respond(state.deliveries.slice(0, Number(params.get('limit') ?? '50')))
  }
  if (route === 'channels' && method === 'GET') return respond(state.channels)
  if (route === 'rules' && method === 'GET') return respond(state.rules)
  if (route === 'settings' && method === 'GET') return respond(state.settings)
  if (route === 'settings' && method === 'PUT') {
    if (state.notificationFailure !== null) return problem(state.notificationFailure)
    Object.assign(state.settings, body as NotificationSettingsInput)
    return respond(state.settings)
  }
  if (route === 'report/send' && method === 'POST') {
    return state.reportRules === 0
      ? problem({ status: 409, code: 'no_report_rule' })
      : respond({ queued: state.reportRules })
  }
  if (route === 'templates' && method === 'GET') {
    return respond(
      state.templates.map(({ event, locale, kind, customized, updatedAt }) => ({
        event,
        locale,
        kind,
        customized,
        updatedAt,
      })),
    )
  }
  if (route === 'templates/preview' && method === 'POST') {
    const input = body as { subject?: string; html?: string; text: string }
    if (input.text.includes('{% bad')) {
      return respond({ title: 'invalid', errors: { text: ['Unknown tag "bad" (line 1, column 4).'] } }, 400)
    }
    return respond({ subject: input.subject ?? null, html: input.html ?? null, text: input.text })
  }
  const templateMatch = /^templates\/([^/]+)\/([^/]+)\/([^/]+)$/.exec(route)
  if (templateMatch !== null) {
    const found = state.templates.find(
      (item) =>
        item.event === templateMatch[1] && item.locale === templateMatch[2] && item.kind === templateMatch[3],
    )
    if (found === undefined) return respond({ title: 'Not Found' }, 404)
    if (method === 'PUT') {
      const input = body as { subject?: string; html?: string; text: string }
      if (input.text.includes('{% bad')) {
        return respond({ title: 'invalid', errors: { text: ['Unknown tag "bad" (line 1, column 4).'] } }, 400)
      }
      Object.assign(found, {
        customized: true,
        updatedAt: '2026-12-13T12:00:00Z',
        source: { subject: input.subject ?? null, html: input.html ?? null, text: input.text },
      })
      return respond(found)
    }
    if (method === 'DELETE') {
      Object.assign(found, { customized: false, updatedAt: null, source: found.default })
      return respond(found)
    }
    return respond(found)
  }

  const writing = method === 'POST' || method === 'PUT' || method === 'DELETE'
  const test = /^channels\/([^/]+)\/test$/.exec(route)
  if (test !== null && method === 'POST') {
    if (state.testFailure !== null) return problem(state.testFailure)
    return respond({ sent: true })
  }
  if (writing && state.notificationFailure !== null) return problem(state.notificationFailure)

  if (route === 'channels' && method === 'POST') {
    const input = body as ChannelInput
    const created = channel(`c-new-${String(state.channels.length + 1)}`, {
      type: input.type,
      name: input.name,
      enabled: input.enabled,
      recipients: input.recipients ?? [],
      chatId: input.chatId ?? null,
      hasUrl: input.url !== undefined,
      urlHost: input.url === undefined ? null : new URL(input.url).host,
      hasToken: input.token !== undefined,
    })
    state.channels.push(created)
    return respond(created, 201)
  }
  const channelMatch = /^channels\/([^/]+)$/.exec(route)
  if (channelMatch !== null) {
    const found = state.channels.find((c) => c.id === channelMatch[1])
    if (found === undefined) return respond({ title: 'Not Found' }, 404)
    if (method === 'PUT') {
      const input = body as ChannelInput
      Object.assign(found, {
        name: input.name,
        enabled: input.enabled,
        recipients: input.recipients ?? found.recipients,
        chatId: input.chatId ?? found.chatId,
        hasUrl: found.hasUrl || input.url !== undefined,
        hasToken: input.clearToken === true ? false : found.hasToken || input.token !== undefined,
      })
      return respond(found)
    }
    if (method === 'DELETE') {
      if (found.isDefault) return problem({ status: 409, code: 'channel_default' })
      if (state.rules.some((r) => r.channelId === found.id))
        return problem({ status: 409, code: 'channel_in_use' })
      state.channels = state.channels.filter((c) => c.id !== found.id)
      return respond(undefined, 204)
    }
  }

  if (route === 'rules' && method === 'POST') {
    const input = body as RuleInput
    const created = rule(`r-new-${String(state.rules.length + 1)}`, input.channelId, {
      name: input.name,
      event: input.event,
      enabled: input.enabled,
      filter: input.filter,
      recipients: input.recipients ?? [],
      threshold: input.threshold ?? null,
      cooldownMinutes: input.cooldownMinutes,
      groupSeconds: input.groupSeconds,
      notifyRecovery: input.notifyRecovery,
    })
    state.rules.push(created)
    return respond(created, 201)
  }
  const ruleMatch = /^rules\/([^/]+)$/.exec(route)
  if (ruleMatch !== null) {
    const found = state.rules.find((r) => r.id === ruleMatch[1])
    if (found === undefined) return respond({ title: 'Not Found' }, 404)
    if (found.ownerJobId !== null && writing) return problem({ status: 409, code: 'rule_owned_by_job' })
    if (method === 'PUT') {
      const input = body as RuleInput
      Object.assign(found, {
        ...input,
        threshold: input.threshold ?? null,
        recipients: input.recipients ?? [],
      })
      return respond(found)
    }
    if (method === 'DELETE') {
      state.rules = state.rules.filter((r) => r.id !== found.id)
      return respond(undefined, 204)
    }
  }
  return undefined
}
