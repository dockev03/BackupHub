import { useId, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { useAgentLabels, useAgents } from '@/agents/agentsApi'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { useJobs } from '@/jobs/jobsApi'
import { Field } from '@/pages/auth/fields'
import { NotificationError } from './NotificationError'
import {
  defaultCooldownMinutes,
  isMonitorType,
  maxCooldownMinutes,
  maxFilterItems,
  maxGroupSeconds,
  isThresholdEvent,
  maxRecipients,
  monitorEvents,
  parseRecipients,
  recoveryEvents,
  ruleEvents,
  thresholdSpecs,
  useSaveRule,
  type NotificationChannel,
  type NotificationRule,
  type RuleEvent,
  type RuleInput,
} from './notificationsApi'

const emailPattern = /^[^\s@]+@[^\s@]+\.[^\s@]+$/
const maxName = 100

const inRange = (value: string, min: number, max: number) => {
  const n = Number(value)
  return value.trim() !== '' && Number.isInteger(n) && n >= min && n <= max
}

interface Choice {
  id: string
  name: string
}

/**
 * Creates or edits a rule: an event, a channel, what it watches and the anti-burst settings. A monitor channel
 * (Uptime Kuma, Healthchecks) takes a run's outcome for exactly one job, without delay, grouping or recovery.
 */
export function RuleDialog({
  rule,
  channels,
  onClose,
}: {
  rule: NotificationRule | null
  channels: NotificationChannel[]
  onClose: () => void
}) {
  const { t } = useTranslation()
  const save = useSaveRule()
  const agents = useAgents({})
  const groups = useAgentLabels('group')
  const jobs = useJobs()
  const ids = {
    name: useId(),
    channel: useId(),
    event: useId(),
    enabled: useId(),
    job: useId(),
    recipients: useId(),
    threshold: useId(),
    cooldown: useId(),
    group: useId(),
    recovery: useId(),
  }

  const firstChannel = channels.find((c) => c.enabled) ?? channels[0]
  const [name, setName] = useState(rule?.name ?? '')
  const [channelId, setChannelId] = useState(rule?.channelId ?? firstChannel?.id ?? '')
  const [event, setEvent] = useState<RuleEvent>(rule?.event ?? 'runFailed')
  const [enabled, setEnabled] = useState(rule?.enabled ?? true)
  const [agentIds, setAgentIds] = useState<string[]>(rule?.filter.agentIds ?? [])
  const [groupIds, setGroupIds] = useState<string[]>(rule?.filter.groupIds ?? [])
  const [jobIds, setJobIds] = useState<string[]>(rule?.filter.jobIds ?? [])
  const [recipients, setRecipients] = useState((rule?.recipients ?? []).join('\n'))
  const [threshold, setThreshold] = useState(
    rule?.threshold === null || rule === null ? '' : String(rule.threshold),
  )
  const [cooldown, setCooldown] = useState(String(rule?.cooldownMinutes ?? defaultCooldownMinutes))
  const [groupSeconds, setGroupSeconds] = useState(String(rule?.groupSeconds ?? 0))
  const [notifyRecovery, setNotifyRecovery] = useState(rule?.notifyRecovery ?? true)
  const [submitted, setSubmitted] = useState(false)

  const channel = channels.find((c) => c.id === channelId)
  const monitor = channel !== undefined && isMonitorType(channel.type)
  const isEmail = channel?.type === 'email'
  const thresholdEvent = isThresholdEvent(event) ? event : null
  const spec = thresholdEvent === null ? undefined : thresholdSpecs[thresholdEvent]
  const addresses = parseRecipients(recipients)
  const events = monitor ? monitorEvents : ruleEvents
  /** The weekly report covers the whole tenant: no filter. */
  const wholeTenant = event === 'weeklyReport'

  function changeChannel(id: string) {
    setChannelId(id)
    const next = channels.find((c) => c.id === id)
    if (next !== undefined && isMonitorType(next.type)) {
      if (!monitorEvents.includes(event)) setEvent('runFailed')
      setJobIds((current) => current.slice(0, 1))
      setAgentIds([])
      setGroupIds([])
    }
  }

  function changeEvent(value: RuleEvent) {
    setEvent(value)
    setThreshold('')
  }

  const issues = {
    name: name.trim() === '' || name.trim().length > maxName,
    channel: channel === undefined,
    job: monitor && jobIds.length !== 1,
    filter:
      agentIds.length > maxFilterItems || groupIds.length > maxFilterItems || jobIds.length > maxFilterItems,
    recipients: isEmail && (addresses.length > maxRecipients || addresses.some((a) => !emailPattern.test(a))),
    threshold: spec !== undefined && threshold.trim() !== '' && !inRange(threshold, spec.min, spec.max),
    cooldown: !monitor && !inRange(cooldown, 0, maxCooldownMinutes),
    group: !monitor && !inRange(groupSeconds, 0, maxGroupSeconds),
  }

  function onSubmit(submit: SyntheticEvent) {
    submit.preventDefault()
    setSubmitted(true)
    if (Object.values(issues).some(Boolean)) return
    const input: RuleInput = {
      name: name.trim(),
      event,
      channelId,
      enabled,
      filter: monitor
        ? { agentIds: [], groupIds: [], jobIds }
        : wholeTenant
          ? { agentIds: [], groupIds: [], jobIds: [] }
          : { agentIds, groupIds, jobIds },
      cooldownMinutes: monitor ? 0 : Number(cooldown),
      groupSeconds: monitor ? 0 : Number(groupSeconds),
      notifyRecovery: !monitor && recoveryEvents.includes(event) && notifyRecovery,
    }
    if (isEmail) input.recipients = addresses
    if (spec !== undefined) input.threshold = threshold.trim() === '' ? null : Number(threshold)
    save.mutate({ id: rule?.id ?? null, input }, { onSuccess: onClose })
  }

  const invalid = (key: keyof typeof issues) => submitted && issues[key]
  const agentChoices: Choice[] = (agents.data ?? []).map((a) => ({ id: a.id, name: a.name }))
  const groupChoices: Choice[] = (groups.data ?? []).map((g) => ({ id: g.id, name: g.name }))
  const jobChoices: Choice[] = (jobs.data ?? []).map((j) => ({ id: j.id, name: j.name }))
  const selectClass =
    'bg-surface text-foreground focus-visible:ring-ring rounded-xl border px-3 py-2.5 text-base outline-none focus-visible:ring-2 sm:text-sm'

  return (
    <Dialog
      title={rule === null ? t('notifications.rule.createTitle') : t('notifications.rule.editTitle')}
      onClose={onClose}
      busy={save.isPending}
      className="max-w-[640px]"
    >
      <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
        <div>
          <Field
            id={ids.name}
            label={t('notifications.rule.name')}
            value={name}
            maxLength={maxName}
            aria-invalid={invalid('name')}
            onChange={(e) => {
              setName(e.target.value)
            }}
          />
          {invalid('name') && <FieldError>{t('notifications.rule.nameInvalid')}</FieldError>}
        </div>

        <div className="flex flex-col gap-1.5">
          <label htmlFor={ids.channel} className="text-sm font-medium">
            {t('notifications.rule.channel')}
          </label>
          <select
            id={ids.channel}
            value={channelId}
            className={selectClass}
            aria-invalid={invalid('channel')}
            onChange={(e) => {
              changeChannel(e.target.value)
            }}
          >
            {channels.map((c) => (
              <option key={c.id} value={c.id}>
                {c.name} ({t(`notifications.types.${c.type}`)})
              </option>
            ))}
          </select>
          {monitor && <p className="text-muted-foreground text-xs">{t('notifications.rule.monitorHelp')}</p>}
        </div>

        <div className="flex flex-col gap-1.5">
          <label htmlFor={ids.event} className="text-sm font-medium">
            {t('notifications.rule.event')}
          </label>
          <select
            id={ids.event}
            value={event}
            className={selectClass}
            onChange={(e) => {
              changeEvent(e.target.value as RuleEvent)
            }}
          >
            {events.map((value) => (
              <option key={value} value={value}>
                {t(`notifications.events.${value}`)}
              </option>
            ))}
          </select>
        </div>

        {thresholdEvent !== null && spec !== undefined && (
          <div>
            <Field
              id={ids.threshold}
              label={t(`notifications.rule.threshold.${thresholdEvent}`)}
              type="number"
              min={spec.min}
              max={spec.max}
              value={threshold}
              placeholder={
                spec.defaultValue === null
                  ? t('notifications.rule.thresholdTenant')
                  : t('notifications.rule.thresholdDefault', { value: spec.defaultValue })
              }
              aria-invalid={invalid('threshold')}
              onChange={(e) => {
                setThreshold(e.target.value)
              }}
            />
            <p className="text-muted-foreground mt-1 text-xs">
              {t(`notifications.rule.thresholdHelp.${spec.unit}`, { min: spec.min, max: spec.max })}
            </p>
            {invalid('threshold') && (
              <FieldError>
                {t('notifications.rule.thresholdInvalid', { min: spec.min, max: spec.max })}
              </FieldError>
            )}
          </div>
        )}

        {monitor ? (
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.job} className="text-sm font-medium">
              {t('notifications.rule.job')}
            </label>
            <select
              id={ids.job}
              value={jobIds[0] ?? ''}
              className={selectClass}
              aria-invalid={invalid('job')}
              onChange={(e) => {
                setJobIds(e.target.value === '' ? [] : [e.target.value])
              }}
            >
              <option value="">{t('notifications.rule.jobChoose')}</option>
              {jobChoices.map((j) => (
                <option key={j.id} value={j.id}>
                  {j.name}
                </option>
              ))}
            </select>
            {invalid('job') && <FieldError>{t('notifications.rule.jobInvalid')}</FieldError>}
          </div>
        ) : wholeTenant ? (
          <p className="text-muted-foreground text-xs">{t('notifications.rule.wholeTenant')}</p>
        ) : (
          <fieldset className="flex flex-col gap-3 rounded-xl border p-3">
            <legend className="px-1 text-sm font-medium">{t('notifications.rule.filter')}</legend>
            <p className="text-muted-foreground text-xs">{t('notifications.rule.filterHelp')}</p>
            <Choices
              label={t('notifications.rule.filterAgents')}
              choices={agentChoices}
              selected={agentIds}
              onChange={setAgentIds}
            />
            <Choices
              label={t('notifications.rule.filterGroups')}
              choices={groupChoices}
              selected={groupIds}
              onChange={setGroupIds}
            />
            <Choices
              label={t('notifications.rule.filterJobs')}
              choices={jobChoices}
              selected={jobIds}
              onChange={setJobIds}
            />
            {invalid('filter') && (
              <FieldError>{t('notifications.rule.filterInvalid', { max: maxFilterItems })}</FieldError>
            )}
          </fieldset>
        )}

        {isEmail && (
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.recipients} className="text-sm font-medium">
              {t('notifications.rule.recipients')}
            </label>
            <textarea
              id={ids.recipients}
              rows={2}
              value={recipients}
              aria-invalid={invalid('recipients')}
              className="bg-surface text-foreground focus-visible:ring-ring w-full rounded-xl border px-3 py-2.5 font-mono text-base outline-none focus-visible:ring-2 sm:text-sm"
              onChange={(e) => {
                setRecipients(e.target.value)
              }}
            />
            <p className="text-muted-foreground text-xs">{t('notifications.rule.recipientsHelp')}</p>
            {invalid('recipients') && (
              <FieldError>{t('notifications.channel.recipientsInvalid', { max: maxRecipients })}</FieldError>
            )}
          </div>
        )}

        {!monitor && (
          <fieldset className="flex flex-col gap-3 rounded-xl border p-3">
            <legend className="px-1 text-sm font-medium">{t('notifications.rule.antiBurst')}</legend>
            <div>
              <Field
                id={ids.cooldown}
                label={t('notifications.rule.cooldown')}
                type="number"
                min={0}
                max={maxCooldownMinutes}
                value={cooldown}
                aria-invalid={invalid('cooldown')}
                onChange={(e) => {
                  setCooldown(e.target.value)
                }}
              />
              <p className="text-muted-foreground mt-1 text-xs">{t('notifications.rule.cooldownHelp')}</p>
              {invalid('cooldown') && (
                <FieldError>
                  {t('notifications.rule.cooldownInvalid', { max: maxCooldownMinutes })}
                </FieldError>
              )}
            </div>
            <div>
              <Field
                id={ids.group}
                label={t('notifications.rule.groupSeconds')}
                type="number"
                min={0}
                max={maxGroupSeconds}
                value={groupSeconds}
                aria-invalid={invalid('group')}
                onChange={(e) => {
                  setGroupSeconds(e.target.value)
                }}
              />
              <p className="text-muted-foreground mt-1 text-xs">{t('notifications.rule.groupHelp')}</p>
              {invalid('group') && (
                <FieldError>{t('notifications.rule.groupInvalid', { max: maxGroupSeconds })}</FieldError>
              )}
            </div>
            {recoveryEvents.includes(event) && (
              <label htmlFor={ids.recovery} className="flex items-start gap-2 text-sm">
                <input
                  id={ids.recovery}
                  type="checkbox"
                  className="mt-0.5"
                  checked={notifyRecovery}
                  onChange={(e) => {
                    setNotifyRecovery(e.target.checked)
                  }}
                />
                <span>
                  {t('notifications.rule.recovery')}
                  <span className="text-muted-foreground block text-xs">
                    {t('notifications.rule.recoveryHelp')}
                  </span>
                </span>
              </label>
            )}
          </fieldset>
        )}

        <label htmlFor={ids.enabled} className="flex items-center gap-2 text-sm">
          <input
            id={ids.enabled}
            type="checkbox"
            checked={enabled}
            onChange={(e) => {
              setEnabled(e.target.checked)
            }}
          />
          {t('notifications.rule.enabled')}
        </label>

        <NotificationError error={save.error} />
        <div className="flex flex-wrap gap-2">
          <button type="submit" className={primaryButtonClass} disabled={save.isPending}>
            {t('notifications.rule.save')}
          </button>
          <button type="button" className={secondaryButtonClass} disabled={save.isPending} onClick={onClose}>
            {t('notifications.cancel')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}

function Choices({
  label,
  choices,
  selected,
  onChange,
}: {
  label: string
  choices: Choice[]
  selected: string[]
  onChange: (next: string[]) => void
}) {
  const { t } = useTranslation()
  return (
    <fieldset className="flex flex-col gap-1.5">
      <legend className="text-muted-foreground text-xs font-semibold">{label}</legend>
      {choices.length === 0 ? (
        <p className="text-muted-foreground text-xs">{t('notifications.rule.noChoice')}</p>
      ) : (
        <div className="flex max-h-32 flex-col gap-1 overflow-y-auto">
          {choices.map((choice) => (
            <label key={choice.id} className="flex items-center gap-2 text-sm">
              <input
                type="checkbox"
                checked={selected.includes(choice.id)}
                onChange={(e) => {
                  onChange(
                    e.target.checked ? [...selected, choice.id] : selected.filter((id) => id !== choice.id),
                  )
                }}
              />
              <span className="break-words">{choice.name}</span>
            </label>
          ))}
        </div>
      )}
    </fieldset>
  )
}

function FieldError({ children }: { children: string }) {
  return (
    <p role="alert" className="text-danger mt-1 text-xs">
      {children}
    </p>
  )
}
