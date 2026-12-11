import { useId, useMemo, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { useAgent, useAgents } from '@/agents/agentsApi'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { useDatabaseInstances } from '@/databases/databasesApi'
import { useDestinations } from '@/destinations/destinationsApi'
import { isNotDiscovered, useDockerDiscovery } from '@/docker/dockerApi'
import { cn } from '@/lib/utils'
import { Field, FormMessage, inputClass } from '@/pages/auth/fields'
import { BandwidthEditor } from './BandwidthEditor'
import { HooksEditor } from './HooksEditor'
import { AlertsEditor } from './AlertsEditor'
import { toAlertsDraft, toAlertsRequest, validateAlerts, type AlertsDraft } from './alertsDraft'
import { toDraft, toRequest, validateBandwidth, type BandwidthDraft } from './bandwidth'
import { jobLimits, lines, validateJob } from './jobRules'
import {
  pathSources,
  sourcePaths,
  useCreateJob,
  useUpdateJob,
  type BackupJob,
  type CreatedJob,
  type JobHooks,
  noHooks,
  defaultAlerts,
} from './jobsApi'
import {
  toRetentionDraft,
  toRetentionRequest,
  toScheduleDraft,
  toScheduleRequest,
  validateRetention,
  validateSchedule,
  type RetentionDraft,
  type ScheduleDraft,
} from './schedule'
import { RetentionEditor, ScheduleEditor } from './ScheduleEditor'
import { TypedSourcesEditor } from './TypedSourcesEditor'
import {
  newComposeDraft,
  newDatabaseDraft,
  toComposeDrafts,
  toComposeSources,
  toConsistencyDraft,
  toConsistencyRequest,
  toDatabaseDrafts,
  toDatabaseSources,
  validateTypedSources,
  type ComposeDraft,
  type ConsistencyDraft,
  type DatabaseDraft,
} from './typedSources'

export interface JobPrefill {
  agentId?: string
  sources?: string[]
  /** Ids of database instances of the agent (the Docker tab's "Back up this database"). */
  databases?: string[]
  /** Compose projects of the agent's last discovery. */
  compose?: string[]
}

/** The codes of the API a job write can answer with; any other answer gets the generic text. */
const knownCodes = [
  'name_taken',
  'agent_not_found',
  'agent_revoked',
  'destination_not_found',
  'destination_not_connected',
  'source_outside_roots',
  'hook_unknown',
  'database_instance_unknown',
  'compose_project_unknown',
] as const

const sourceIssues = ['sources', 'sourceRelative', 'tooManySources'] as const
const excludeIssues = ['tooManyExcludes', 'patternLength'] as const

function alertsRecipientsError(error: unknown, message: string): string | undefined {
  if (error instanceof ApiError && error.errors['alerts.recipients'] !== undefined) return message
  return undefined
}

function errorCode(error: unknown): (typeof knownCodes)[number] | 'generic' | null {
  if (error === null || error === undefined) return null
  if (error instanceof ApiError && error.code !== undefined) {
    const code = knownCodes.find((c) => c === error.code)
    if (code !== undefined) return code
  }
  return 'generic'
}

/**
 * Creates a job (agent and destination are chosen once) or edits one (they stay: another target is another job).
 * Sources are absolute paths, one per line, within the agent's allowed roots (shown as a hint); a selection made in
 * the file browser arrives through `prefill`.
 */
export function JobEditor({
  job,
  prefill,
  onClose,
  onCreated,
}: {
  job?: BackupJob
  prefill?: JobPrefill
  onClose: () => void
  onCreated: (created: CreatedJob) => void
}) {
  const { t } = useTranslation()
  const ids = {
    name: useId(),
    agent: useId(),
    destination: useId(),
    sources: useId(),
    excludes: useId(),
    enabled: useId(),
  }
  const agents = useAgents({})
  const destinations = useDestinations()
  const create = useCreateJob()
  const update = useUpdateJob()
  const [name, setName] = useState(job?.name ?? '')
  const [agentId, setAgentId] = useState(job?.agentId ?? prefill?.agentId ?? '')
  const [destinationId, setDestinationId] = useState(job?.destinationId ?? '')
  const [enabled, setEnabled] = useState(job?.enabled ?? true)
  const [sources, setSources] = useState(
    (job === undefined ? (prefill?.sources ?? []) : sourcePaths(job.sources)).join('\n'),
  )
  const [databases, setDatabases] = useState<DatabaseDraft[]>(() =>
    job === undefined ? (prefill?.databases ?? []).map(newDatabaseDraft) : toDatabaseDrafts(job.sources),
  )
  const [compose, setCompose] = useState<ComposeDraft[]>(() =>
    job === undefined ? (prefill?.compose ?? []).map(newComposeDraft) : toComposeDrafts(job.sources),
  )
  const [consistency, setConsistency] = useState<ConsistencyDraft | null>(() =>
    toConsistencyDraft(job?.dockerConsistency),
  )
  const [excludes, setExcludes] = useState((job?.excludes ?? []).join('\n'))
  const [bandwidth, setBandwidth] = useState<BandwidthDraft>(() => toDraft(job?.bandwidth ?? null))
  const [schedule, setSchedule] = useState<ScheduleDraft>(() =>
    toScheduleDraft(job?.schedule ?? null, job === undefined),
  )
  // A new job gets the default policy; an existing one keeps its own.
  const [retention, setRetention] = useState<RetentionDraft>(() =>
    toRetentionDraft(job === undefined ? null : job.retention),
  )
  const [hooks, setHooks] = useState<JobHooks>(job?.hooks ?? noHooks)
  const [alerts, setAlerts] = useState<AlertsDraft>(() => toAlertsDraft(job?.alerts ?? defaultAlerts))
  const [submitted, setSubmitted] = useState(false)
  const agent = useAgent(agentId === '' ? undefined : agentId)
  const allInstances = useDatabaseInstances()
  const discovery = useDockerDiscovery(agentId === '' ? undefined : agentId)
  const instances = useMemo(
    () => (allInstances.data ?? []).filter((i) => i.agentId === agentId),
    [allInstances.data, agentId],
  )

  const sourceList = useMemo(() => lines(sources), [sources])
  const excludeList = useMemo(() => lines(excludes), [excludes])
  const jobIssues = validateJob(name, sourceList, excludeList, databases.length + compose.length)
  const typedIssues = validateTypedSources(
    databases,
    compose,
    consistency,
    (id) => instances.find((i) => i.id === id)?.engine,
  )
  const bandwidthIssues = validateBandwidth(bandwidth)
  const scheduleIssues = validateSchedule(schedule)
  const retentionIssues = validateRetention(retention)
  const alertsIssues = validateAlerts(alerts)
  const missingTarget = job === undefined && (agentId === '' || destinationId === '')
  const invalid =
    jobIssues.length > 0 ||
    typedIssues.length > 0 ||
    bandwidthIssues.length > 0 ||
    scheduleIssues.length > 0 ||
    retentionIssues.length > 0 ||
    alertsIssues.length > 0 ||
    missingTarget
  const mutation = job === undefined ? create : update
  const code = errorCode(mutation.error)
  const pending = mutation.isPending
  const recipientsError = alertsRecipientsError(mutation.error, t('jobs.alerts.recipientsInvalid'))

  const usableAgents = (agents.data ?? []).filter((a) => a.presence !== 'Revoked')
  const connected = (destinations.data ?? []).filter((d) => d.status === 'Connected')

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (invalid) return
    const fields = {
      name: name.trim(),
      enabled,
      sources: [...pathSources(sourceList), ...toDatabaseSources(databases), ...toComposeSources(compose)],
      excludes: excludeList,
      bandwidth: toRequest(bandwidth),
      schedule: toScheduleRequest(schedule),
      retention: toRetentionRequest(retention),
      hooks,
      alerts: toAlertsRequest(alerts),
      dockerConsistency: toConsistencyRequest(consistency),
    }
    if (job === undefined) {
      create.mutate({ ...fields, agentId, destinationId }, { onSuccess: onCreated })
    } else {
      update.mutate({ ...fields, id: job.id }, { onSuccess: onClose })
    }
  }

  const shown = (issue: (typeof jobIssues)[number]) => submitted && jobIssues.includes(issue)
  const roots = agent.data?.allowedRoots ?? []

  return (
    <Dialog
      title={t(job === undefined ? 'jobs.editor.createTitle' : 'jobs.editor.editTitle')}
      onClose={onClose}
      busy={pending}
      className="max-w-[760px]"
    >
      <form onSubmit={onSubmit} className="flex flex-col gap-5" noValidate>
        <div>
          <Field
            id={ids.name}
            label={t('jobs.fields.name')}
            value={name}
            maxLength={jobLimits.name}
            autoComplete="off"
            aria-invalid={shown('name') || code === 'name_taken'}
            onChange={(event) => {
              setName(event.target.value)
            }}
          />
          {shown('name') && (
            <p role="alert" className="text-danger mt-1 text-xs">
              {t('jobs.errors.name')}
            </p>
          )}
        </div>
        <div className="grid gap-4 sm:grid-cols-2">
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.agent} className="text-sm font-medium">
              {t('jobs.fields.agent')}
            </label>
            <select
              id={ids.agent}
              className={inputClass}
              value={agentId}
              disabled={job !== undefined}
              onChange={(event) => {
                setAgentId(event.target.value)
                // Instances and Compose projects belong to an agent.
                setDatabases([])
                setCompose([])
                setConsistency(null)
              }}
            >
              <option value="">{t('jobs.editor.chooseAgent')}</option>
              {(job === undefined ? usableAgents : (agents.data ?? [])).map((a) => (
                <option key={a.id} value={a.id}>
                  {a.name}
                </option>
              ))}
            </select>
          </div>
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.destination} className="text-sm font-medium">
              {t('jobs.fields.destination')}
            </label>
            <select
              id={ids.destination}
              className={inputClass}
              value={destinationId}
              disabled={job !== undefined}
              onChange={(event) => {
                setDestinationId(event.target.value)
              }}
            >
              <option value="">{t('jobs.editor.chooseDestination')}</option>
              {(job === undefined ? connected : (destinations.data ?? [])).map((d) => (
                <option key={d.id} value={d.id}>
                  {d.name}
                </option>
              ))}
            </select>
          </div>
        </div>
        {job !== undefined && (
          <p className="text-muted-foreground -mt-3 text-xs">{t('jobs.editor.targetFixed')}</p>
        )}
        {job === undefined && connected.length === 0 && destinations.isSuccess && (
          <p className="text-muted-foreground -mt-3 text-xs">{t('jobs.editor.noDestination')}</p>
        )}
        <div className="flex flex-col gap-1.5">
          <label htmlFor={ids.sources} className="text-sm font-medium">
            {t('jobs.fields.sources')}
          </label>
          <textarea
            id={ids.sources}
            rows={4}
            spellCheck={false}
            className={cn(inputClass, 'font-mono')}
            value={sources}
            aria-invalid={shown('sources') || shown('sourceRelative')}
            placeholder={t('jobs.editor.sourcesPlaceholder')}
            onChange={(event) => {
              setSources(event.target.value)
            }}
          />
          <p className="text-muted-foreground text-xs">{t('jobs.editor.sourcesHelp')}</p>
          {roots.length > 0 && (
            <p className="text-muted-foreground text-xs">
              {t('jobs.editor.roots')} <span className="font-mono">{roots.join('  ')}</span>
            </p>
          )}
          {sourceIssues.map(
            (issue) =>
              shown(issue) && (
                <p key={issue} role="alert" className="text-danger text-xs">
                  {t(`jobs.errors.${issue}`, { max: jobLimits.sources })}
                </p>
              ),
          )}
        </div>
        <TypedSourcesEditor
          agentId={agentId}
          instances={instances}
          discovery={discovery.data}
          discoveryMissing={isNotDiscovered(discovery.error)}
          databases={databases}
          compose={compose}
          consistency={consistency}
          issues={submitted ? typedIssues : []}
          onDatabases={setDatabases}
          onCompose={setCompose}
          onConsistency={setConsistency}
        />
        <div className="flex flex-col gap-1.5">
          <label htmlFor={ids.excludes} className="text-sm font-medium">
            {t('jobs.fields.excludes')}
          </label>
          <textarea
            id={ids.excludes}
            rows={3}
            spellCheck={false}
            className={cn(inputClass, 'font-mono')}
            value={excludes}
            placeholder={t('jobs.editor.excludesPlaceholder')}
            onChange={(event) => {
              setExcludes(event.target.value)
            }}
          />
          <p className="text-muted-foreground text-xs">{t('jobs.editor.excludesHelp')}</p>
          {excludeIssues.map(
            (issue) =>
              shown(issue) && (
                <p key={issue} role="alert" className="text-danger text-xs">
                  {t(`jobs.errors.${issue}`, {
                    max: issue === 'patternLength' ? jobLimits.pattern : jobLimits.excludes,
                  })}
                </p>
              ),
          )}
        </div>
        <label htmlFor={ids.enabled} className="flex items-center gap-2 text-sm">
          <input
            id={ids.enabled}
            type="checkbox"
            checked={enabled}
            onChange={(event) => {
              setEnabled(event.target.checked)
            }}
          />
          {t('jobs.fields.enabled')}
        </label>
        <ScheduleEditor draft={schedule} issues={submitted ? scheduleIssues : []} onChange={setSchedule} />
        <RetentionEditor
          draft={retention}
          issues={submitted ? retentionIssues : []}
          onChange={setRetention}
        />
        <HooksEditor hooks={hooks} available={agent.data?.availableHooks} onChange={setHooks} />
        <AlertsEditor
          draft={alerts}
          issues={submitted ? alertsIssues : []}
          recipientsError={recipientsError}
          onChange={setAlerts}
        />
        <BandwidthEditor
          draft={bandwidth}
          issues={submitted ? bandwidthIssues : []}
          onChange={setBandwidth}
        />
        {code !== null && (
          <FormMessage tone="error">
            {t(`jobs.errors.api.${code}`)}
            {code === 'source_outside_roots' && roots.length > 0 && (
              <>
                {' '}
                <span className="font-mono">{roots.join('  ')}</span>
              </>
            )}
          </FormMessage>
        )}
        <div className="flex flex-wrap gap-2">
          <button type="submit" className={primaryButtonClass} disabled={pending}>
            {t(job === undefined ? 'jobs.editor.create' : 'jobs.editor.save')}
          </button>
          <button type="button" className={secondaryButtonClass} disabled={pending} onClick={onClose}>
            {t('jobs.cancel')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}
