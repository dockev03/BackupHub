import { useMemo, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Link } from 'react-router'
import { useAgentLabels, useAgents } from '@/agents/agentsApi'
import { dangerButtonClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { useJobs } from '@/jobs/jobsApi'
import { NotificationError } from './NotificationError'
import { RuleDialog } from './RuleDialog'
import {
  isMonitorType,
  isThresholdEvent,
  thresholdSpecs,
  useChannels,
  useDeleteRule,
  useRules,
  type NotificationRule,
} from './notificationsApi'

/** What to send, for which events and what (F30, F36): the rules, those of a job's alerts being read-only here. */
export function RulesTab() {
  const { t } = useTranslation()
  const rules = useRules()
  const channels = useChannels()
  const agents = useAgents({})
  const groups = useAgentLabels('group')
  const jobs = useJobs()
  const [editing, setEditing] = useState<NotificationRule | 'new' | null>(null)
  const [deleting, setDeleting] = useState<NotificationRule | null>(null)

  const names = useMemo(
    () => ({
      channel: new Map((channels.data ?? []).map((c) => [c.id, c])),
      agent: new Map((agents.data ?? []).map((a) => [a.id, a.name])),
      group: new Map((groups.data ?? []).map((g) => [g.id, g.name])),
      job: new Map((jobs.data ?? []).map((j) => [j.id, j.name])),
    }),
    [channels.data, agents.data, groups.data, jobs.data],
  )

  function filterText(rule: NotificationRule) {
    const { agentIds, groupIds, jobIds } = rule.filter
    const parts = [
      ...agentIds.map((id) => names.agent.get(id) ?? t('notifications.rule.unknown')),
      ...groupIds.map((id) => names.group.get(id) ?? t('notifications.rule.unknown')),
      ...jobIds.map((id) => names.job.get(id) ?? t('notifications.rule.unknown')),
    ]
    return parts.length === 0 ? t('notifications.rule.filterAll') : parts.join(', ')
  }

  function detailText(rule: NotificationRule) {
    const parts: string[] = []
    if (isThresholdEvent(rule.event)) {
      const spec = thresholdSpecs[rule.event]
      parts.push(
        rule.threshold === null
          ? t('notifications.rule.thresholdTenantShort')
          : t(`notifications.rule.thresholdValue.${spec.unit}`, { value: rule.threshold }),
      )
    }
    const channel = names.channel.get(rule.channelId)
    if (channel === undefined || !isMonitorType(channel.type)) {
      parts.push(t('notifications.rule.cooldownValue', { count: rule.cooldownMinutes }))
      if (rule.groupSeconds > 0) parts.push(t('notifications.rule.groupValue', { count: rule.groupSeconds }))
    }
    return parts.join(' · ')
  }

  let body
  if (rules.isPending || channels.isPending) {
    body = <p role="status">{t('notifications.loading')}</p>
  } else if (rules.isError || channels.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('notifications.loadError')}
      </p>
    )
  } else if (rules.data.length === 0) {
    body = <p className="text-muted-foreground text-sm">{t('notifications.rule.empty')}</p>
  } else {
    body = (
      <ul className="flex flex-col gap-3">
        {rules.data.map((rule) => {
          const channel = names.channel.get(rule.channelId)
          const ownerJob = rule.ownerJobId === null ? null : (names.job.get(rule.ownerJobId) ?? null)
          return (
            <li
              key={rule.id}
              data-testid="rule"
              className="bg-card rounded-card shadow-card flex flex-wrap items-start justify-between gap-3 p-[22px]"
            >
              <div className="min-w-0">
                <h3 className="flex flex-wrap items-center gap-2 text-base font-semibold">
                  <span className="break-words">{rule.name}</span>
                  {!rule.enabled && (
                    <span className="bg-surface-2 text-muted-foreground rounded-pill px-2.5 py-0.5 text-xs font-semibold">
                      {t('notifications.rule.disabled')}
                    </span>
                  )}
                  {rule.ownerJobId !== null && (
                    <span className="bg-accent-soft text-accent rounded-pill px-2.5 py-0.5 text-xs font-semibold">
                      {t('notifications.rule.ownedByJob')}
                    </span>
                  )}
                </h3>
                <p className="mt-1 text-sm">
                  {t(`notifications.events.${rule.event}`)}
                  <span className="text-muted-foreground">
                    {' → '}
                    {channel?.name ?? t('notifications.rule.unknown')}
                  </span>
                </p>
                <p className="text-muted-foreground mt-0.5 text-xs break-words">
                  {t('notifications.rule.watching', { filter: filterText(rule) })}
                </p>
                {detailText(rule) !== '' && (
                  <p className="text-muted-foreground mt-0.5 text-xs">{detailText(rule)}</p>
                )}
              </div>
              {rule.ownerJobId === null ? (
                <div className="flex flex-wrap gap-2">
                  <button
                    type="button"
                    className={secondaryButtonClass}
                    onClick={() => {
                      setEditing(rule)
                    }}
                  >
                    {t('notifications.edit')}
                  </button>
                  <button
                    type="button"
                    className={secondaryButtonClass}
                    onClick={() => {
                      setDeleting(rule)
                    }}
                  >
                    {t('notifications.delete')}
                  </button>
                </div>
              ) : (
                <Link to={`/jobs/${rule.ownerJobId}`} className={secondaryButtonClass}>
                  {t('notifications.rule.openJob', { name: ownerJob ?? t('notifications.rule.unknown') })}
                </Link>
              )}
            </li>
          )
        })}
      </ul>
    )
  }

  const noChannel = channels.data?.length === 0
  return (
    <section className="flex flex-col gap-4" aria-label={t('notifications.tabs.rules')}>
      <div className="flex flex-wrap items-center justify-between gap-3">
        <p className="text-muted-foreground max-w-2xl text-sm">{t('notifications.rulesIntro')}</p>
        <button
          type="button"
          className={primaryButtonClass}
          disabled={channels.data === undefined || noChannel}
          onClick={() => {
            setEditing('new')
          }}
        >
          {t('notifications.rule.add')}
        </button>
      </div>
      {body}
      {editing !== null && channels.data !== undefined && (
        <RuleDialog
          rule={editing === 'new' ? null : editing}
          channels={channels.data}
          onClose={() => {
            setEditing(null)
          }}
        />
      )}
      {deleting !== null && (
        <DeleteRuleDialog
          rule={deleting}
          onClose={() => {
            setDeleting(null)
          }}
        />
      )}
    </section>
  )
}

function DeleteRuleDialog({ rule, onClose }: { rule: NotificationRule; onClose: () => void }) {
  const { t } = useTranslation()
  const remove = useDeleteRule()
  return (
    <Dialog
      title={t('notifications.rule.deleteTitle')}
      onClose={onClose}
      busy={remove.isPending}
      className="max-w-[480px]"
    >
      <div className="flex flex-col gap-4">
        <p className="text-sm">{t('notifications.rule.deleteBody', { name: rule.name })}</p>
        <NotificationError error={remove.error} />
        <div className="flex flex-wrap gap-2">
          <button
            type="button"
            className={dangerButtonClass}
            disabled={remove.isPending}
            onClick={() => {
              remove.mutate(rule.id, { onSuccess: onClose })
            }}
          >
            {t('notifications.delete')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={remove.isPending}
            onClick={onClose}
          >
            {t('notifications.cancel')}
          </button>
        </div>
      </div>
    </Dialog>
  )
}
