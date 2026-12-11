import { Boxes, Container, RefreshCw } from 'lucide-react'
import { useState, type ReactNode } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, useNavigate } from 'react-router'
import { ApiError } from '@/api/client'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Card } from '@/components/ui/card'
import { useCreateFromDiscovery, useDatabaseInstances } from '@/databases/databasesApi'
import { formatRelative } from '@/lib/relativeTime'
import { cn } from '@/lib/utils'
import { isNotDiscovered, useDiscoverDocker, useDockerDiscovery, type DockerContainer } from './dockerApi'

/** Answers of a discovery or of an instance creation the tab explains; any other gets the generic text. */
const knownCodes = [
  'docker_disabled',
  'agent_offline',
  'agent_timeout',
  'agent_busy',
  'docker_error',
  'name_taken',
  'container_not_discovered',
  'engine_not_supported',
  'agent_revoked',
] as const

function errorKey(error: unknown): (typeof knownCodes)[number] | 'generic' {
  if (error instanceof ApiError && error.code !== undefined) {
    const code = knownCodes.find((c) => c === error.code)
    if (code !== undefined) return code
  }
  return 'generic'
}

const pillClass = 'rounded-pill px-2.5 py-1 text-xs font-semibold whitespace-nowrap'
const headerClass = 'text-muted-foreground px-3 py-2 text-left text-xs font-medium'
const cellClass = 'px-3 py-2.5 align-top'

/**
 * The "Docker" tab of an agent (F02, UI.md): the database containers and Compose projects the agent found, with
 * "Back up this database" (an instance in one click, then a job) and "Back up this project". The agent answers only
 * when its local configuration enables Docker; no value of a container's environment ever reaches this screen.
 */
export function DockerTab({ agentId, isAdmin }: { agentId: string; isAdmin: boolean }) {
  const { t, i18n } = useTranslation()
  const navigate = useNavigate()
  const discovery = useDockerDiscovery(agentId)
  const discover = useDiscoverDocker(agentId)
  const instances = useDatabaseInstances(agentId)
  const create = useCreateFromDiscovery()
  const [creating, setCreating] = useState<string | null>(null)

  const instanceOf = (containerId: string) => instances.data?.find((i) => i.containerId === containerId)

  function backUpDatabase(container: DockerContainer) {
    const existing = instanceOf(container.containerId)
    const toJob = (instanceId: string) => {
      void navigate(`/jobs?new=1&agent=${agentId}&database=${instanceId}`)
    }
    if (existing !== undefined) {
      toJob(existing.id)
      return
    }
    create.reset()
    setCreating(container.containerId)
    create.mutate(
      { agentId, containerId: container.containerId },
      {
        onSuccess: (instance) => {
          toJob(instance.id)
        },
        onSettled: () => {
          setCreating(null)
        },
      },
    )
  }

  const discoverButton = isAdmin && (
    <button
      type="button"
      className={cn(
        discovery.isSuccess ? secondaryButtonClass : primaryButtonClass,
        'inline-flex items-center gap-2',
      )}
      disabled={discover.isPending}
      onClick={() => {
        discover.mutate()
      }}
    >
      <RefreshCw aria-hidden className={cn('size-4', discover.isPending && 'animate-spin')} />
      {t(
        discover.isPending
          ? 'docker.discovering'
          : discovery.isSuccess
            ? 'docker.rediscover'
            : 'docker.discover',
      )}
    </button>
  )

  const failure = discover.isError ? errorKey(discover.error) : create.isError ? errorKey(create.error) : null
  const failureDetail =
    failure === 'docker_error' && discover.error instanceof ApiError ? discover.error.message : undefined
  const failureBlock = failure !== null && (
    <p role="alert" className="text-danger text-sm">
      {t(`docker.errors.${failure}`)}
      {failureDetail !== undefined && failureDetail !== '' && (
        <span className="font-mono"> {failureDetail}</span>
      )}
    </p>
  )

  let body: ReactNode
  if (discovery.isPending) {
    body = <p role="status">{t('docker.loading')}</p>
  } else if (discovery.isError && !isNotDiscovered(discovery.error)) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('docker.failed')}
      </p>
    )
  } else if (discovery.isError) {
    body = (
      <Card className="flex flex-col items-start gap-3" data-testid="docker-empty">
        <Container aria-hidden className="text-muted-foreground size-6" />
        <p className="text-muted-foreground max-w-prose text-sm">{t('docker.notDiscovered')}</p>
        {discoverButton}
      </Card>
    )
  } else {
    const data = discovery.data
    body = (
      <>
        <div className="flex flex-wrap items-center justify-between gap-3">
          <p className="text-muted-foreground text-sm" data-testid="docker-summary">
            {t('docker.summary', {
              version: data.dockerVersion,
              when: formatRelative(new Date(data.collectedAt), new Date(), i18n.language),
            })}
          </p>
          {discoverButton}
        </div>
        {data.truncated && (
          <p role="status" className="text-muted-foreground text-xs">
            {t('docker.truncated')}
          </p>
        )}
        <Card className="flex flex-col gap-3" data-testid="docker-containers">
          <h2 className="text-base font-semibold">{t('docker.containers.title')}</h2>
          {data.containers.length === 0 ? (
            <p className="text-muted-foreground text-sm">{t('docker.containers.none')}</p>
          ) : (
            <div className="overflow-x-auto">
              <table className="w-full text-sm">
                <thead>
                  <tr>
                    {[
                      t('docker.containers.columns.name'),
                      t('docker.containers.columns.image'),
                      t('docker.containers.columns.engine'),
                      t('docker.containers.columns.project'),
                      t('docker.containers.columns.port'),
                      t('docker.containers.columns.credentials'),
                    ].map((column) => (
                      <th key={column} scope="col" className={headerClass}>
                        {column}
                      </th>
                    ))}
                    <th scope="col" className={headerClass}>
                      <span className="sr-only">{t('docker.containers.columns.actions')}</span>
                    </th>
                  </tr>
                </thead>
                <tbody>
                  {data.containers.map((c) => {
                    const instance = instanceOf(c.containerId)
                    return (
                      <tr
                        key={c.containerId}
                        className="hover:bg-surface-2 border-t"
                        data-testid="docker-container"
                      >
                        <td className={cn(cellClass, 'font-mono font-medium')}>{c.name}</td>
                        <td className={cn(cellClass, 'font-mono break-all')}>{c.image}</td>
                        <td className={cellClass}>
                          {t(`databases.engines.${c.engine}`)}
                          {c.engineVersion !== null && (
                            <span className="text-muted-foreground font-mono"> {c.engineVersion}</span>
                          )}
                        </td>
                        <td className={cn(cellClass, 'font-mono')}>{c.composeProject ?? t('common.none')}</td>
                        <td className={cn(cellClass, 'font-mono')}>{c.port}</td>
                        <td className={cellClass}>
                          <span
                            className={cn(
                              pillClass,
                              c.hasCredentials
                                ? 'bg-success-soft text-success'
                                : 'bg-surface-2 text-muted-foreground',
                            )}
                          >
                            {t(
                              c.hasCredentials
                                ? 'docker.containers.credentialsYes'
                                : 'docker.containers.credentialsNo',
                            )}
                          </span>
                        </td>
                        <td className={cn(cellClass, 'text-right')}>
                          <div className="flex flex-col items-end gap-1.5">
                            {instance !== undefined && (
                              <Link to="/databases" className="text-muted-foreground text-xs underline">
                                {t('docker.containers.instance', { name: instance.name })}
                              </Link>
                            )}
                            {isAdmin && (
                              <button
                                type="button"
                                className={cn(primaryButtonClass, 'px-3 py-1.5 text-xs')}
                                disabled={creating !== null}
                                aria-label={t('docker.containers.backUpNamed', { name: c.name })}
                                onClick={() => {
                                  backUpDatabase(c)
                                }}
                              >
                                {t('docker.containers.backUp')}
                              </button>
                            )}
                          </div>
                        </td>
                      </tr>
                    )
                  })}
                </tbody>
              </table>
            </div>
          )}
          <p className="text-muted-foreground text-xs">{t('docker.containers.hint')}</p>
        </Card>
        <Card className="flex flex-col gap-3" data-testid="docker-projects">
          <h2 className="text-base font-semibold">{t('docker.projects.title')}</h2>
          {data.projects.length === 0 ? (
            <p className="text-muted-foreground text-sm">{t('docker.projects.none')}</p>
          ) : (
            <ul className="flex flex-col">
              {data.projects.map((p) => (
                <li
                  key={p.name}
                  className="flex flex-wrap items-center justify-between gap-3 border-t py-2.5 first:border-t-0"
                  data-testid="docker-project"
                >
                  <div className="flex min-w-0 items-center gap-3">
                    <Boxes aria-hidden className="text-muted-foreground size-5 shrink-0" />
                    <div className="min-w-0">
                      <p className="font-mono text-sm font-medium">{p.name}</p>
                      <p className="text-muted-foreground font-mono text-xs break-all">
                        {p.workingDir ?? t('docker.projects.noFolder')}
                      </p>
                    </div>
                  </div>
                  <div className="flex items-center gap-3">
                    <span className="text-muted-foreground text-xs">
                      {t('docker.projects.running', { count: p.runningContainers })}
                    </span>
                    {isAdmin && (
                      <Link
                        to={`/jobs?new=1&agent=${agentId}&compose=${encodeURIComponent(p.name)}`}
                        aria-label={t('docker.projects.backUpNamed', { name: p.name })}
                        aria-disabled={p.workingDir === null}
                        className={cn(
                          secondaryButtonClass,
                          'px-3 py-1.5 text-xs',
                          p.workingDir === null && 'pointer-events-none opacity-50',
                        )}
                      >
                        {t('docker.projects.backUp')}
                      </Link>
                    )}
                  </div>
                </li>
              ))}
            </ul>
          )}
        </Card>
      </>
    )
  }

  return (
    <div className="flex flex-col gap-4" data-testid="docker-tab">
      {failureBlock}
      {body}
    </div>
  )
}
