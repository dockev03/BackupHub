import { useId, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { useAgents } from '@/agents/agentsApi'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { useDockerDiscovery } from '@/docker/dockerApi'
import { Field, FormMessage, inputClass } from '@/pages/auth/fields'
import { useCreateDatabaseInstance, useUpdateDatabaseInstance, type DatabaseInstance } from './databasesApi'
import { defaultPorts, databaseEngines, accessModes, databaseLimits, type DatabaseEngine } from './engines'
import {
  emptyInstanceDraft,
  toInstanceDraft,
  toInstanceFields,
  validateInstance,
  type InstanceDraft,
} from './instanceDraft'

const knownCodes = [
  'name_taken',
  'agent_not_found',
  'agent_revoked',
  'container_not_discovered',
  'engine_not_supported',
] as const

function errorKey(error: unknown): (typeof knownCodes)[number] | 'invalid' | 'generic' | null {
  if (error === null || error === undefined) return null
  if (error instanceof ApiError) {
    const code = knownCodes.find((c) => c === error.code)
    if (code !== undefined) return code
    if (error.status === 400) return 'invalid'
  }
  return 'generic'
}

/**
 * Creates or edits a database instance (F01): how an agent reaches an engine. The agent is fixed after creation. The
 * password is write-only: an edit shows only whether one is stored, and sends a new one or its removal.
 */
export function InstanceDialog({
  instance,
  onClose,
}: {
  instance?: DatabaseInstance
  onClose: (saved?: DatabaseInstance) => void
}) {
  const { t } = useTranslation()
  const ids = {
    agent: useId(),
    name: useId(),
    engine: useId(),
    mode: useId(),
    container: useId(),
    host: useId(),
    port: useId(),
    username: useId(),
    password: useId(),
    filePath: useId(),
  }
  const agents = useAgents({})
  const create = useCreateDatabaseInstance()
  const update = useUpdateDatabaseInstance()
  const [agentId, setAgentId] = useState(instance?.agentId ?? '')
  const [draft, setDraft] = useState<InstanceDraft>(() =>
    instance === undefined ? emptyInstanceDraft : toInstanceDraft(instance),
  )
  const [submitted, setSubmitted] = useState(false)
  const discovery = useDockerDiscovery(agentId === '' ? undefined : agentId, draft.mode === 'dockerContainer')

  const editing = instance !== undefined
  const issues = validateInstance(draft, instance?.hasStoredPassword ?? false)
  const missingAgent = !editing && agentId === ''
  const mutation = editing ? update : create
  const code = errorKey(mutation.error)
  const pending = mutation.isPending
  const sqlite = draft.engine === 'sqlite'
  const docker = draft.mode === 'dockerContainer' && !sqlite
  const shown = (issue: (typeof issues)[number]) => submitted && issues.includes(issue)
  const containers = (discovery.data?.containers ?? []).filter((c) => c.engine === draft.engine)
  const usableAgents = (agents.data ?? []).filter((a) => a.presence !== 'Revoked')

  function change(patch: Partial<InstanceDraft>) {
    setDraft((current) => ({ ...current, ...patch }))
  }

  function chooseEngine(engine: DatabaseEngine) {
    change({
      engine,
      ...(engine === 'sqlite' ? { mode: 'local' as const } : {}),
      // A container runs one engine.
      containerId: '',
      composeProject: '',
      credentialsFromContainer: false,
    })
  }

  function chooseContainer(containerId: string) {
    const found = containers.find((c) => c.containerId === containerId)
    change({
      containerId,
      composeProject: found?.composeProject ?? '',
      credentialsFromContainer: found?.hasCredentials ?? false,
    })
  }

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (issues.length > 0 || missingAgent) return
    const fields = toInstanceFields(draft)
    if (instance === undefined) {
      create.mutate(
        { ...fields, agentId },
        {
          onSuccess: (saved) => {
            onClose(saved)
          },
        },
      )
    } else {
      update.mutate(
        { ...fields, id: instance.id },
        {
          onSuccess: (saved) => {
            onClose(saved)
          },
        },
      )
    }
  }

  const error = (issue: (typeof issues)[number]) =>
    shown(issue) && (
      <p role="alert" className="text-danger mt-1 text-xs">
        {t(`databases.errors.${issue}`, { max: databaseLimits.name })}
      </p>
    )

  return (
    <Dialog
      title={t(editing ? 'databases.dialog.editTitle' : 'databases.dialog.createTitle')}
      onClose={() => {
        onClose()
      }}
      busy={pending}
      className="max-w-[640px]"
    >
      <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
        <div className="grid gap-4 sm:grid-cols-2">
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.agent} className="text-sm font-medium">
              {t('databases.fields.agent')}
            </label>
            <select
              id={ids.agent}
              className={inputClass}
              value={agentId}
              disabled={editing}
              onChange={(event) => {
                setAgentId(event.target.value)
                change({ containerId: '', composeProject: '', credentialsFromContainer: false })
              }}
            >
              <option value="">{t('databases.dialog.chooseAgent')}</option>
              {(editing ? (agents.data ?? []) : usableAgents).map((a) => (
                <option key={a.id} value={a.id}>
                  {a.name}
                </option>
              ))}
            </select>
            {submitted && missingAgent && (
              <p role="alert" className="text-danger text-xs">
                {t('databases.errors.agent')}
              </p>
            )}
          </div>
          <div>
            <Field
              id={ids.name}
              label={t('databases.fields.name')}
              value={draft.name}
              maxLength={databaseLimits.name}
              autoComplete="off"
              aria-invalid={shown('name') || code === 'name_taken'}
              onChange={(event) => {
                change({ name: event.target.value })
              }}
            />
            {error('name')}
          </div>
        </div>
        <div className="grid gap-4 sm:grid-cols-2">
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.engine} className="text-sm font-medium">
              {t('databases.fields.engine')}
            </label>
            <select
              id={ids.engine}
              className={inputClass}
              value={draft.engine}
              onChange={(event) => {
                chooseEngine(event.target.value as DatabaseEngine)
              }}
            >
              {databaseEngines.map((engine) => (
                <option key={engine} value={engine}>
                  {t(`databases.engines.${engine}`)}
                </option>
              ))}
            </select>
          </div>
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.mode} className="text-sm font-medium">
              {t('databases.fields.mode')}
            </label>
            <select
              id={ids.mode}
              className={inputClass}
              value={sqlite ? 'local' : draft.mode}
              disabled={sqlite}
              onChange={(event) => {
                change({
                  mode: event.target.value as InstanceDraft['mode'],
                  containerId: '',
                  composeProject: '',
                  credentialsFromContainer: false,
                })
              }}
            >
              {accessModes.map((mode) => (
                <option key={mode} value={mode}>
                  {t(`databases.modes.${mode}`)}
                </option>
              ))}
            </select>
          </div>
        </div>
        <p className="text-muted-foreground -mt-2 text-xs">
          {t(`databases.modeHelp.${sqlite ? 'sqlite' : draft.mode}`)}
        </p>

        {docker && (
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.container} className="text-sm font-medium">
              {t('databases.fields.container')}
            </label>
            <select
              id={ids.container}
              className={inputClass}
              value={draft.containerId}
              aria-invalid={shown('container')}
              disabled={editing}
              onChange={(event) => {
                chooseContainer(event.target.value)
              }}
            >
              <option value="">{t('databases.dialog.chooseContainer')}</option>
              {containers.map((c) => (
                <option key={c.containerId} value={c.containerId}>
                  {c.name} ({c.image})
                </option>
              ))}
              {editing &&
                draft.containerId !== '' &&
                !containers.some((c) => c.containerId === draft.containerId) && (
                  <option value={draft.containerId}>{draft.containerId.slice(0, 12)}</option>
                )}
            </select>
            {containers.length === 0 && agentId !== '' && !editing && (
              <p className="text-muted-foreground text-xs">{t('databases.dialog.noContainer')}</p>
            )}
            {error('container')}
          </div>
        )}

        {draft.mode === 'remote' && !sqlite && (
          <div>
            <Field
              id={ids.host}
              label={t('databases.fields.host')}
              value={draft.host}
              autoComplete="off"
              spellCheck={false}
              aria-invalid={shown('host')}
              onChange={(event) => {
                change({ host: event.target.value })
              }}
            />
            {error('host')}
          </div>
        )}

        {sqlite ? (
          <div>
            <Field
              id={ids.filePath}
              label={t('databases.fields.filePath')}
              value={draft.filePath}
              autoComplete="off"
              spellCheck={false}
              placeholder={t('databases.dialog.filePathPlaceholder')}
              aria-invalid={shown('filePath')}
              onChange={(event) => {
                change({ filePath: event.target.value })
              }}
            />
            <p className="text-muted-foreground mt-1 text-xs">{t('databases.dialog.filePathHelp')}</p>
            {error('filePath')}
          </div>
        ) : (
          <>
            <div className="grid gap-4 sm:grid-cols-2">
              <div>
                <Field
                  id={ids.port}
                  label={t('databases.fields.port')}
                  value={draft.port}
                  inputMode="numeric"
                  autoComplete="off"
                  placeholder={draft.engine === 'sqlite' ? '' : String(defaultPorts[draft.engine])}
                  aria-invalid={shown('port')}
                  onChange={(event) => {
                    change({ port: event.target.value })
                  }}
                />
                {error('port')}
              </div>
              <div>
                <Field
                  id={ids.username}
                  label={t('databases.fields.username')}
                  value={draft.username}
                  autoComplete="off"
                  spellCheck={false}
                  aria-invalid={shown('username') || shown('usernameRequired')}
                  onChange={(event) => {
                    change({ username: event.target.value })
                  }}
                />
                {error('username')}
                {error('usernameRequired')}
              </div>
            </div>
            {docker && (
              <label className="flex items-start gap-2 text-sm">
                <input
                  type="checkbox"
                  className="mt-0.5"
                  checked={draft.credentialsFromContainer}
                  onChange={(event) => {
                    change({ credentialsFromContainer: event.target.checked, password: '' })
                  }}
                />
                <span>
                  {t('databases.fields.credentialsFromContainer')}
                  <span className="text-muted-foreground block text-xs">
                    {t('databases.dialog.credentialsFromContainerHelp')}
                  </span>
                </span>
              </label>
            )}
            {!draft.credentialsFromContainer && (
              <div>
                <Field
                  id={ids.password}
                  type="password"
                  label={t(
                    editing && instance.hasStoredPassword
                      ? 'databases.fields.newPassword'
                      : 'databases.fields.password',
                  )}
                  value={draft.password}
                  autoComplete="new-password"
                  maxLength={databaseLimits.password}
                  aria-invalid={shown('password')}
                  onChange={(event) => {
                    change({ password: event.target.value, removePassword: false })
                  }}
                />
                {editing && instance.hasStoredPassword && (
                  <label className="mt-2 flex items-center gap-2 text-sm">
                    <input
                      type="checkbox"
                      checked={draft.removePassword}
                      disabled={draft.password !== ''}
                      onChange={(event) => {
                        change({ removePassword: event.target.checked })
                      }}
                    />
                    {t('databases.fields.removePassword')}
                  </label>
                )}
                <p className="text-muted-foreground mt-1 text-xs">
                  {t(
                    editing && instance.hasStoredPassword
                      ? 'databases.dialog.passwordKept'
                      : 'databases.dialog.passwordHelp',
                  )}
                </p>
                {error('password')}
              </div>
            )}
            <p className="text-muted-foreground text-xs">{t('databases.dialog.readOnlyAdvice')}</p>
          </>
        )}

        {code !== null && <FormMessage tone="error">{t(`databases.errors.api.${code}`)}</FormMessage>}
        <div className="flex flex-wrap gap-2">
          <button type="submit" className={primaryButtonClass} disabled={pending}>
            {t(editing ? 'databases.dialog.save' : 'databases.dialog.create')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={pending}
            onClick={() => {
              onClose()
            }}
          >
            {t('databases.cancel')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}
