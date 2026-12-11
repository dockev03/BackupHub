import { Plus, X } from 'lucide-react'
import { Fragment, useId } from 'react'
import { useTranslation } from 'react-i18next'
import { Link } from 'react-router'
import { controlClass, secondaryButtonClass } from '@/agents/controls'
import type { DatabaseInstance } from '@/databases/databasesApi'
import { isSavedWhole } from '@/databases/engines'
import type { DockerDiscovery } from '@/docker/dockerApi'
import { cn } from '@/lib/utils'
import {
  consistencyBounds,
  defaultMaxStopSeconds,
  newComposeDraft,
  newDatabaseDraft,
  type ComposeDraft,
  type ConsistencyDraft,
  type DatabaseDraft,
  type TypedSourceIssue,
} from './typedSources'

const databaseIssues = ['databaseInstance', 'databaseDuplicate', 'databaseName', 'databaseWhole'] as const
const composeIssues = ['composeProject', 'composeDuplicate'] as const
const consistencyIssues = ['consistencyProject', 'consistencySeconds'] as const

const removeButtonClass =
  'rounded-pill hover:bg-surface-2 text-muted-foreground grid size-8 shrink-0 place-items-center transition-colors'

/** The rows of a section share this frame: a bordered, rounded block that stacks on a phone. */
const rowClass = 'bg-surface-2 flex flex-col gap-2 rounded-2xl p-3 sm:flex-row sm:items-start'

/**
 * The typed sources of a job beside its paths (06e, PHASE-06): database instances of the agent, Compose projects of its
 * last Docker discovery, and the Compose project to stop during the backup (F04).
 */
export function TypedSourcesEditor({
  agentId,
  instances,
  discovery,
  discoveryMissing,
  databases,
  compose,
  consistency,
  issues,
  onDatabases,
  onCompose,
  onConsistency,
}: {
  agentId: string
  instances: readonly DatabaseInstance[]
  discovery: DockerDiscovery | undefined
  /** The agent was never asked for a Docker discovery (or it is still loading when false and `discovery` is absent). */
  discoveryMissing: boolean
  databases: readonly DatabaseDraft[]
  compose: readonly ComposeDraft[]
  consistency: ConsistencyDraft | null
  issues: readonly TypedSourceIssue[]
  onDatabases: (drafts: DatabaseDraft[]) => void
  onCompose: (drafts: ComposeDraft[]) => void
  onConsistency: (draft: ConsistencyDraft | null) => void
}) {
  const { t } = useTranslation()
  const ids = { seconds: useId(), project: useId(), enable: useId() }
  const engineOf = new Map(instances.map((i) => [i.id, i.engine]))
  // A project of the job stays selectable when a later discovery no longer lists it.
  const discovered = new Set((discovery?.projects ?? []).map((p) => p.name))
  const projectOptions = (current: string) => [
    ...(discovery?.projects ?? []).map((p) => p.name),
    ...(current !== '' && !discovered.has(current) ? [current] : []),
  ]

  const has = (issue: TypedSourceIssue) => issues.includes(issue)
  const alert = (issue: TypedSourceIssue) =>
    has(issue) && (
      <p role="alert" className="text-danger text-xs">
        {t(`jobs.errors.typed.${issue}`, { min: consistencyBounds.min, max: consistencyBounds.max })}
      </p>
    )

  function patchDatabase(key: string, patch: Partial<DatabaseDraft>) {
    onDatabases(databases.map((d) => (d.key === key ? { ...d, ...patch } : d)))
  }
  function patchCompose(key: string, patch: Partial<ComposeDraft>) {
    onCompose(compose.map((d) => (d.key === key ? { ...d, ...patch } : d)))
  }

  return (
    <div className="flex flex-col gap-5">
      <fieldset className="flex flex-col gap-2" data-testid="database-sources">
        <legend className="mb-1 text-sm font-medium">{t('jobs.typed.databasesTitle')}</legend>
        <p className="text-muted-foreground text-xs">{t('jobs.typed.databasesHelp')}</p>
        {databases.map((draft, index) => {
          const engine = engineOf.get(draft.instanceId)
          const whole = engine !== undefined && isSavedWhole(engine)
          return (
            <div key={draft.key} className={rowClass} data-testid="database-source">
              <div className="flex flex-1 flex-col gap-1.5">
                <select
                  aria-label={t('jobs.typed.instanceN', { n: index + 1 })}
                  className={cn(controlClass, 'w-full')}
                  value={draft.instanceId}
                  onChange={(event) => {
                    patchDatabase(draft.key, { instanceId: event.target.value })
                  }}
                >
                  <option value="">{t('jobs.typed.chooseInstance')}</option>
                  {instances.map((instance) => (
                    <option key={instance.id} value={instance.id}>
                      {instance.name} ({t(`databases.engines.${instance.engine}`)})
                    </option>
                  ))}
                </select>
                {whole ? (
                  <p className="text-muted-foreground text-xs">{t('jobs.typed.wholeInstance')}</p>
                ) : (
                  <input
                    aria-label={t('jobs.typed.databaseNamesN', { n: index + 1 })}
                    className={cn(controlClass, 'w-full font-mono')}
                    value={draft.databasesText}
                    spellCheck={false}
                    autoComplete="off"
                    placeholder={t('jobs.typed.databaseNamesPlaceholder')}
                    onChange={(event) => {
                      patchDatabase(draft.key, { databasesText: event.target.value })
                    }}
                  />
                )}
              </div>
              <button
                type="button"
                className={removeButtonClass}
                aria-label={t('jobs.typed.removeDatabase', { n: index + 1 })}
                onClick={() => {
                  onDatabases(databases.filter((d) => d.key !== draft.key))
                }}
              >
                <X aria-hidden className="size-4" />
              </button>
            </div>
          )
        })}
        {databaseIssues.map((issue) => (
          <Fragment key={issue}>{alert(issue)}</Fragment>
        ))}
        {instances.length === 0 && agentId !== '' && (
          <p className="text-muted-foreground text-xs">
            {t('jobs.typed.noInstances')}{' '}
            <Link to="/databases" className="text-accent font-semibold underline">
              {t('jobs.typed.openDatabases')}
            </Link>
          </p>
        )}
        <div>
          <button
            type="button"
            className={cn(secondaryButtonClass, 'inline-flex items-center gap-1.5 px-3 py-1.5 text-xs')}
            disabled={instances.length === 0}
            onClick={() => {
              onDatabases([...databases, newDatabaseDraft()])
            }}
          >
            <Plus aria-hidden className="size-3.5" />
            {t('jobs.typed.addDatabase')}
          </button>
        </div>
      </fieldset>

      <fieldset className="flex flex-col gap-2" data-testid="compose-sources">
        <legend className="mb-1 text-sm font-medium">{t('jobs.typed.composeTitle')}</legend>
        <p className="text-muted-foreground text-xs">{t('jobs.typed.composeHelp')}</p>
        {compose.map((draft, index) => (
          <div key={draft.key} className={rowClass} data-testid="compose-source">
            <div className="flex flex-1 flex-col gap-2">
              <select
                aria-label={t('jobs.typed.projectN', { n: index + 1 })}
                className={cn(controlClass, 'w-full')}
                value={draft.project}
                onChange={(event) => {
                  patchCompose(draft.key, { project: event.target.value })
                }}
              >
                <option value="">{t('jobs.typed.chooseProject')}</option>
                {projectOptions(draft.project).map((name) => (
                  <option key={name} value={name}>
                    {name}
                  </option>
                ))}
              </select>
              <label className="flex items-center gap-2 text-sm">
                <input
                  type="checkbox"
                  checked={draft.includeEnvFiles}
                  onChange={(event) => {
                    patchCompose(draft.key, { includeEnvFiles: event.target.checked })
                  }}
                />
                {t('jobs.typed.includeEnv', { n: index + 1 })}
              </label>
            </div>
            <button
              type="button"
              className={removeButtonClass}
              aria-label={t('jobs.typed.removeCompose', { n: index + 1 })}
              onClick={() => {
                onCompose(compose.filter((d) => d.key !== draft.key))
              }}
            >
              <X aria-hidden className="size-4" />
            </button>
          </div>
        ))}
        {composeIssues.map((issue) => (
          <Fragment key={issue}>{alert(issue)}</Fragment>
        ))}
        {discoveryMissing && agentId !== '' && (
          <p className="text-muted-foreground text-xs">
            {t('jobs.typed.notDiscovered')}{' '}
            <Link to={`/agents/${agentId}?tab=docker`} className="text-accent font-semibold underline">
              {t('jobs.typed.openDockerTab')}
            </Link>
          </p>
        )}
        <div>
          <button
            type="button"
            className={cn(secondaryButtonClass, 'inline-flex items-center gap-1.5 px-3 py-1.5 text-xs')}
            disabled={(discovery?.projects.length ?? 0) === 0}
            onClick={() => {
              onCompose([...compose, newComposeDraft()])
            }}
          >
            <Plus aria-hidden className="size-3.5" />
            {t('jobs.typed.addCompose')}
          </button>
        </div>
      </fieldset>

      <fieldset className="flex flex-col gap-2" data-testid="docker-consistency">
        <legend className="mb-1 text-sm font-medium">{t('jobs.typed.consistencyTitle')}</legend>
        <label htmlFor={ids.enable} className="flex items-center gap-2 text-sm">
          <input
            id={ids.enable}
            type="checkbox"
            checked={consistency !== null}
            onChange={(event) => {
              onConsistency(
                event.target.checked ? { project: '', maxStopSeconds: String(defaultMaxStopSeconds) } : null,
              )
            }}
          />
          {t('jobs.typed.consistencyEnable')}
        </label>
        <p className="text-muted-foreground text-xs">{t('jobs.typed.consistencyHelp')}</p>
        {consistency !== null && (
          <div className="grid gap-3 sm:grid-cols-2">
            <div className="flex flex-col gap-1.5">
              <label htmlFor={ids.project} className="text-sm font-medium">
                {t('jobs.typed.consistencyProject')}
              </label>
              <select
                id={ids.project}
                className={cn(controlClass, 'w-full')}
                value={consistency.project}
                onChange={(event) => {
                  onConsistency({ ...consistency, project: event.target.value })
                }}
              >
                <option value="">{t('jobs.typed.chooseProject')}</option>
                {projectOptions(consistency.project).map((name) => (
                  <option key={name} value={name}>
                    {name}
                  </option>
                ))}
              </select>
            </div>
            <div className="flex flex-col gap-1.5">
              <label htmlFor={ids.seconds} className="text-sm font-medium">
                {t('jobs.typed.consistencySeconds')}
              </label>
              <input
                id={ids.seconds}
                type="number"
                inputMode="numeric"
                min={consistencyBounds.min}
                max={consistencyBounds.max}
                className={cn(controlClass, 'w-full font-mono')}
                value={consistency.maxStopSeconds}
                onChange={(event) => {
                  onConsistency({ ...consistency, maxStopSeconds: event.target.value })
                }}
              />
              <p className="text-muted-foreground text-xs">
                {t('jobs.typed.consistencySecondsHelp', consistencyBounds)}
              </p>
            </div>
          </div>
        )}
        {consistencyIssues.map((issue) => (
          <Fragment key={issue}>{alert(issue)}</Fragment>
        ))}
      </fieldset>
    </div>
  )
}
