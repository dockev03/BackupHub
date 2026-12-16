import { keepPreviousData, useQuery } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'

/**
 * Audited actions of the server (`AuditAction` in the domain). Each one needs an `audit.actions.<name>` label in both
 * languages; `auditApi.test.ts` compares this list with the server enum so a new action cannot be forgotten.
 */
export const auditActions = [
  'LoginSucceeded',
  'LoginFailed',
  'LoginLockedOut',
  'Logout',
  'TwoFactorEnabled',
  'RecoveryCodesRegenerated',
  'SetupTokenRejected',
  'SetupCompleted',
  'InsecureHttpStartup',
  'BrandUpdated',
  'BrandAssetUploaded',
  'BrandAssetRejected',
  'BrandAssetRemoved',
  'BrandReset',
  'EnrollmentTokenCreated',
  'AgentEnrolled',
  'AgentEnrollmentRefused',
  'AgentCertificateRenewed',
  'AgentRevoked',
  'AgentRenamed',
  'AgentLabelCreated',
  'AgentLabelUpdated',
  'AgentLabelDeleted',
  'AgentLabelsAssigned',
  'AgentDirectoryBrowsed',
  'DestinationCreated',
  'DestinationUpdated',
  'DestinationDeleted',
  'DestinationAuthorized',
  'DestinationAuthorizationFailed',
  'DestinationTested',
  'DestinationSecretsIssued',
  'JobCreated',
  'JobUpdated',
  'JobDeleted',
  'RepositoryCreated',
  'RepositoryPasswordRevealed',
  'JobSecretsIssued',
  'RunStarted',
  'LocalRunStarted',
  'RunCancelRequested',
  'RepositoryStatsRequested',
  'EmailSettingsUpdated',
  'EmailTestSent',
  'AlertThresholdsUpdated',
  'DockerDiscoveryRequested',
  'DatabaseInstanceCreated',
  'DatabaseInstanceUpdated',
  'DatabaseInstanceDeleted',
  'DatabaseRestoreRequested',
  'DatabaseRestoreFinished',
  'RestoreSecretsIssued',
  'DatabaseRestoreCancelRequested',
  'SnapshotBrowsed',
  'SnapshotsCompared',
  'FileRestoreRequested',
  'FileRestoreFinished',
  'FileRestoreCancelRequested',
  'IntegrityCheckRequested',
  'IntegrityCheckFinished',
  'IntegritySettingsChanged',
  'RestoreTestRequested',
  'RestoreTestFinished',
  'RestoreTestSettingsChanged',
  'MaintenanceCancelRequested',
  'SnapshotDeletionRequested',
  'SnapshotDeletionCancelled',
  'SnapshotDeletionSent',
  'SnapshotDeletionFinished',
  'ProtectionSettingsChanged',
  'NotificationChannelCreated',
  'NotificationChannelUpdated',
  'NotificationChannelDeleted',
  'NotificationChannelTested',
  'NotificationRuleCreated',
  'NotificationRuleUpdated',
  'NotificationRuleDeleted',
  'NotificationTemplateUpdated',
  'NotificationTemplateReset',
  'NotificationSettingsUpdated',
  'WeeklyReportRequested',
  'JobTemplateCreated',
  'JobTemplateUpdated',
  'JobTemplateDeleted',
  'JobTemplateApplied',
  'ConfigurationExported',
  'ConfigurationImportPreviewed',
  'ConfigurationImported',
  'AgentUpdatePackageUploaded',
  'AgentUpdatePackageDeleted',
  'AgentUpdateRequested',
  'AgentUpdateFinished',
  'AgentUpdateRolloutRequested',
  'AgentUpdateRolloutFinished',
  'AgentUpdateRolloutCancelled',
  'PasskeyAdded',
  'PasskeyRemoved',
  'UserInvited',
  'UserActivated',
  'UserActivationRenewed',
  'UserRoleChanged',
  'UserDisabled',
  'UserEnabled',
  'UserTwoFactorReset',
] as const

export type AuditActionName = (typeof auditActions)[number]

/** One entry of GET /api/v1/audit. `action` may be a name this front does not know yet (newer server). */
export interface AuditEntry {
  id: string
  timestamp: string
  userId: string | null
  userName: string | null
  agentId: string | null
  action: string
  target: string | null
  sourceIp: string | null
  success: boolean
  details: Record<string, string>
}

export interface AuditPage {
  items: AuditEntry[]
  page: number
  pageSize: number
  totalCount: number
}

/** Filters the API supports. `from` is inclusive and `to` exclusive, both ISO 8601 instants. */
export interface AuditFilters {
  page: number
  pageSize: number
  action?: string | undefined
  success?: boolean | undefined
  from?: string | undefined
  to?: string | undefined
}

export function auditQueryString(filters: AuditFilters): string {
  const params = new URLSearchParams({ page: String(filters.page), pageSize: String(filters.pageSize) })
  if (filters.action !== undefined) params.set('action', filters.action)
  if (filters.success !== undefined) params.set('success', String(filters.success))
  if (filters.from !== undefined) params.set('from', filters.from)
  if (filters.to !== undefined) params.set('to', filters.to)
  return params.toString()
}

export function useAuditList(filters: AuditFilters) {
  return useQuery({
    queryKey: ['audit', filters],
    queryFn: ({ signal }) => apiRequest<AuditPage>(`/api/v1/audit?${auditQueryString(filters)}`, { signal }),
    placeholderData: keepPreviousData,
    retry: false,
  })
}
