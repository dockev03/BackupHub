import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'

export type SmtpSecurity = 'none' | 'startTls' | 'sslOnConnect'

/** GET /api/v1/admin/email: the SMTP server; the password is never returned, only whether there is one. */
export interface EmailSettings {
  configured: boolean
  host: string
  port: number
  security: SmtpSecurity
  username: string | null
  hasPassword: boolean
  fromAddress: string
  fromName: string | null
}

export interface EmailSettingsInput {
  host: string
  port: number
  security: SmtpSecurity
  username: string | null
  /** Absent: the current password is kept. */
  password?: string
  clearPassword?: boolean
  fromAddress: string
  fromName: string | null
}

export type MailStatus = 'pending' | 'sent' | 'failed'

export interface MailMessage {
  id: string
  kind: string
  status: MailStatus
  recipients: string[]
  jobName: string | null
  attempts: number
  lastError: string | null
  createdAt: string
  sentAt: string | null
  nextAttemptAt: string
}

export interface AlertThresholds {
  quotaWarningPercent: number
  lateFactor: number
  defaultQuotaWarningPercent: number
  defaultLateFactor: number
}

export const emailKey = ['admin', 'email'] as const
export const outboxKey = ['admin', 'email', 'outbox'] as const
export const thresholdsKey = ['settings', 'alerts'] as const

export function useEmailSettings() {
  return useQuery({
    queryKey: emailKey,
    queryFn: ({ signal }) => apiRequest<EmailSettings>('/api/v1/admin/email', { signal }),
  })
}

export function useSaveEmailSettings() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (input: EmailSettingsInput) =>
      apiRequest<EmailSettings>('/api/v1/admin/email', { method: 'PUT', json: input }),
    onSuccess: (settings) => {
      client.setQueryData(emailKey, settings)
    },
  })
}

export function useSendTestEmail() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (recipient: string) =>
      apiRequest<{ sent: boolean }>('/api/v1/admin/email/test', { method: 'POST', json: { recipient } }),
    onSettled: () => client.invalidateQueries({ queryKey: outboxKey }),
  })
}

export function useOutbox() {
  return useQuery({
    queryKey: outboxKey,
    queryFn: ({ signal }) => apiRequest<MailMessage[]>('/api/v1/admin/email/outbox?limit=50', { signal }),
    refetchInterval: 15_000,
  })
}

export function useAlertThresholds() {
  return useQuery({
    queryKey: thresholdsKey,
    queryFn: ({ signal }) => apiRequest<AlertThresholds>('/api/v1/settings/alerts', { signal }),
  })
}

export function useSaveAlertThresholds() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (input: { quotaWarningPercent: number | null; lateFactor: number | null }) =>
      apiRequest<AlertThresholds>('/api/v1/settings/alerts', { method: 'PUT', json: input }),
    onSuccess: (thresholds) => {
      client.setQueryData(thresholdsKey, thresholds)
      // The dashboard's quota warnings follow the threshold.
      void client.invalidateQueries({ queryKey: ['dashboard'] })
    },
  })
}
