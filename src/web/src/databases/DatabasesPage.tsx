import { Database, Pencil, Plus, RotateCcw, Trash2 } from 'lucide-react'
import { useMemo, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { useAgents } from '@/agents/agentsApi'
import { dangerButtonClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { useMe } from '@/auth/session'
import { Card } from '@/components/ui/card'
import { Dialog } from '@/components/ui/dialog'
import { useFormatBytes } from '@/lib/format'
import { formatRelative } from '@/lib/relativeTime'
import { formatDuration } from '@/runs/duration'
import {
  isActive,
  useCancelRestore,
  useDatabaseInstances,
  useDatabaseRestores,
  useDeleteDatabaseInstance,
  type DatabaseInstance,
  type DatabaseRestore,
} from './databasesApi'
import { InstanceDialog } from './InstanceDialog'
import { RestoreDialog } from './RestoreDialog'
import { RestoreStatusBadge } from './RestoreStatusBadge'

const iconButtonClass =
  'rounded-pill hover:bg-surface-2 text-foreground inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold transition-colors disabled:opacity-50'

/** How the agent reaches the instance, in one line: container, host and port, or the SQLite file. */
function target(instance: DatabaseInstance, noneText: string): string {
  if (instance.engine === 'sqlite') return instance.filePath ?? noneText
  if (instance.mode === 'remote')
    return `${instance.host ?? ''}${instance.port === null ? '' : `:${String(instance.port)}`}`
  if (instance.mode === 'dockerContainer') return instance.containerId?.slice(0, 12) ?? noneText
  return instance.port === null ? '' : `127.0.0.1:${String(instance.port)}`
}

/** Pages > Bases (docs/UI.md, F01 and F22): the database instances of the agents, and their restores. */
export function DatabasesPage() {
  const { t, i18n } = useTranslation()
  const isAdmin = useMe().data?.roles.includes('Admin') ?? false
  const instances = useDatabaseInstances()
  const agents = useAgents({})
  const restores = useDatabaseRestores(undefined, 10)
  const remove = useDeleteDatabaseInstance()
  const cancel = useCancelRestore()
  const formatBytes = useFormatBytes()
  const [editing, setEditing] = useState<DatabaseInstance | 'new' | null>(null)
  const [restoring, setRestoring] = useState<DatabaseInstance | null>(null)
  const [deleting, setDeleting] = useState<DatabaseInstance | null>(null)

  const agentName = useMemo(() => new Map((agents.data ?? []).map((a) => [a.id, a.name])), [agents.data])
  const instanceName = useMemo(
    () => new Map((instances.data ?? []).map((i) => [i.id, i.name])),
    [instances.data],
  )
  const restoreList = restores.data
  const lastRestore = useMemo(() => {
    const byInstance = new Map<string, DatabaseRestore>()
    for (const restore of restoreList ?? []) {
      if (!byInstance.has(restore.sourceInstanceId)) byInstance.set(restore.sourceInstanceId, restore)
    }
    return byInstance
  }, [restoreList])

  const deleteJobs =
    remove.error instanceof ApiError && remove.error.code === 'database_instance_in_use' ? remove.error : null

  let body
  if (instances.isPending) {
    body = <p role="status">{t('databases.loading')}</p>
  } else if (instances.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('databases.failed')}
      </p>
    )
  } else if (instances.data.length === 0) {
    body = (
      <Card className="flex flex-col items-start gap-3" data-testid="databases-empty">
        <Database aria-hidden className="text-muted-foreground size-6" />
        <p className="text-muted-foreground max-w-prose text-sm">{t('databases.empty')}</p>
      </Card>
    )
  } else {
    body = (
      <div className="grid gap-4 min-[1100px]:grid-cols-2">
        {instances.data.map((instance, index) => {
          const last = lastRestore.get(instance.id)
          return (
            <Card key={instance.id} index={index} className="flex flex-col gap-3" data-testid="database-card">
              <div className="flex flex-wrap items-start justify-between gap-2">
                <div>
                  <h2 className="text-base font-semibold">{instance.name}</h2>
                  <p className="text-muted-foreground text-xs">
                    {t(`databases.engines.${instance.engine}`)} ·{' '}
                    {agentName.get(instance.agentId) ?? t('databases.unknownAgent')}
                  </p>
                </div>
                <span className="bg-surface-2 text-muted-foreground rounded-pill px-2.5 py-1 text-xs font-semibold">
                  {instance.engine === 'sqlite'
                    ? t('databases.modes.file')
                    : t(`databases.modes.${instance.mode}`)}
                </span>
              </div>
              <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-xs">
                <dt className="text-muted-foreground">{t('databases.fields.target')}</dt>
                <dd className="font-mono break-all" data-testid="database-target">
                  {target(instance, t('common.none'))}
                </dd>
                {instance.composeProject !== null && (
                  <>
                    <dt className="text-muted-foreground">{t('databases.fields.composeProject')}</dt>
                    <dd className="font-mono">{instance.composeProject}</dd>
                  </>
                )}
                {instance.engine !== 'sqlite' && (
                  <>
                    <dt className="text-muted-foreground">{t('databases.fields.credentials')}</dt>
                    <dd data-testid="database-credentials">
                      {instance.credentialsFromContainer
                        ? t('databases.credentials.container')
                        : instance.hasStoredPassword
                          ? t('databases.credentials.stored', { user: instance.username ?? '' })
                          : t('databases.credentials.none')}
                    </dd>
                  </>
                )}
                {last !== undefined && (
                  <>
                    <dt className="text-muted-foreground">{t('databases.fields.lastRestore')}</dt>
                    <dd className="flex flex-wrap items-center gap-2" data-testid="database-last-restore">
                      <RestoreStatusBadge status={last.status} />
                      <span className="font-mono">{last.targetDatabase}</span>
                    </dd>
                  </>
                )}
              </dl>
              {isAdmin && (
                <div className="flex flex-wrap gap-1 pt-1">
                  <button
                    type="button"
                    className={iconButtonClass}
                    aria-label={t('databases.actions.restoreNamed', { name: instance.name })}
                    onClick={() => {
                      setRestoring(instance)
                    }}
                  >
                    <RotateCcw aria-hidden className="size-3.5" />
                    {t('databases.actions.restore')}
                  </button>
                  <button
                    type="button"
                    className={iconButtonClass}
                    aria-label={t('databases.actions.editNamed', { name: instance.name })}
                    onClick={() => {
                      setEditing(instance)
                    }}
                  >
                    <Pencil aria-hidden className="size-3.5" />
                    {t('databases.actions.edit')}
                  </button>
                  <button
                    type="button"
                    className={iconButtonClass}
                    aria-label={t('databases.actions.deleteNamed', { name: instance.name })}
                    onClick={() => {
                      remove.reset()
                      setDeleting(instance)
                    }}
                  >
                    <Trash2 aria-hidden className="size-3.5" />
                    {t('databases.actions.delete')}
                  </button>
                </div>
              )}
            </Card>
          )
        })}
      </div>
    )
  }

  return (
    <main className="flex flex-col gap-4">
      <header className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-2xl font-semibold">{t('databases.title')}</h1>
          <p className="text-muted-foreground max-w-prose text-sm">{t('databases.intro')}</p>
        </div>
        {isAdmin && (
          <button
            type="button"
            className={`${primaryButtonClass} inline-flex items-center gap-2`}
            onClick={() => {
              setEditing('new')
            }}
          >
            <Plus aria-hidden className="size-4" />
            {t('databases.add')}
          </button>
        )}
      </header>
      {body}

      <Card className="flex flex-col gap-3" data-testid="restores">
        <h2 className="text-base font-semibold">{t('databases.restores.title')}</h2>
        {restores.isSuccess && restores.data.length === 0 ? (
          <p className="text-muted-foreground text-sm">{t('databases.restores.none')}</p>
        ) : (
          <ul className="flex flex-col">
            {(restores.data ?? []).map((restore) => (
              <li
                key={restore.id}
                className="flex flex-wrap items-center justify-between gap-3 border-t py-2.5 first:border-t-0"
                data-testid="restore-row"
              >
                <div className="flex min-w-0 flex-col gap-0.5">
                  <p className="font-mono text-sm font-medium break-all">
                    {restore.database} → {restore.targetDatabase}
                  </p>
                  <p className="text-muted-foreground text-xs">
                    {instanceName.get(restore.sourceInstanceId) ?? t('databases.unknownInstance')}
                    {restore.targetInstanceId !== restore.sourceInstanceId &&
                      ` → ${instanceName.get(restore.targetInstanceId) ?? t('databases.unknownInstance')}`}
                    {' · '}
                    {formatRelative(new Date(restore.requestedAt), new Date(), i18n.language)}
                    {restore.status === 'succeeded' &&
                      restore.bytesRestored !== null &&
                      restore.durationMs !== null && (
                        <>
                          {' '}
                          · {formatBytes(restore.bytesRestored)} · {formatDuration(restore.durationMs)}
                        </>
                      )}
                  </p>
                  {restore.overwrite && (
                    <p className="text-danger text-xs font-semibold">{t('databases.restores.overwrite')}</p>
                  )}
                  {restore.message !== null && restore.message !== '' && (
                    <p className="text-muted-foreground text-xs break-words">{restore.message}</p>
                  )}
                </div>
                <div className="flex items-center gap-2">
                  <RestoreStatusBadge status={restore.status} />
                  {isAdmin && isActive(restore.status) && (
                    <button
                      type="button"
                      className={iconButtonClass}
                      disabled={cancel.isPending}
                      onClick={() => {
                        cancel.mutate(restore.id)
                      }}
                    >
                      {t('databases.restore.cancel')}
                    </button>
                  )}
                </div>
              </li>
            ))}
          </ul>
        )}
        {cancel.isError && (
          <p role="alert" className="text-danger text-xs">
            {t('databases.restore.cancelFailed')}
          </p>
        )}
      </Card>

      {editing !== null && (
        <InstanceDialog
          {...(editing === 'new' ? {} : { instance: editing })}
          onClose={() => {
            setEditing(null)
          }}
        />
      )}
      {restoring !== null && (
        <RestoreDialog
          source={restoring}
          instances={instances.data ?? []}
          onClose={() => {
            setRestoring(null)
          }}
        />
      )}
      {deleting !== null && (
        <Dialog
          title={t('databases.delete.title')}
          busy={remove.isPending}
          onClose={() => {
            setDeleting(null)
          }}
        >
          <div className="flex flex-col gap-4">
            <p className="text-sm">{t('databases.delete.confirm', { name: deleting.name })}</p>
            {deleteJobs !== null && (
              <p role="alert" className="bg-danger-soft text-danger rounded-xl px-3 py-2 text-sm">
                {t('databases.delete.inUse')}
              </p>
            )}
            {remove.isError && deleteJobs === null && (
              <p role="alert" className="bg-danger-soft text-danger rounded-xl px-3 py-2 text-sm">
                {t('databases.delete.failed')}
              </p>
            )}
            <div className="flex flex-wrap gap-2">
              <button
                type="button"
                className={dangerButtonClass}
                disabled={remove.isPending || deleteJobs !== null}
                onClick={() => {
                  remove.mutate(deleting.id, {
                    onSuccess: () => {
                      setDeleting(null)
                    },
                  })
                }}
              >
                {t('databases.delete.submit')}
              </button>
              <button
                type="button"
                className={secondaryButtonClass}
                onClick={() => {
                  setDeleting(null)
                }}
              >
                {t('databases.cancel')}
              </button>
            </div>
          </div>
        </Dialog>
      )}
    </main>
  )
}
