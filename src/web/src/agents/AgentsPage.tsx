import { Monitor, Plus, Tag, Terminal } from 'lucide-react'
import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, useSearchParams } from 'react-router'
import { useMe } from '@/auth/session'
import { formatRelative } from '@/lib/relativeTime'
import { cn } from '@/lib/utils'
import { AddAgentDialog } from './AddAgentDialog'
import { useAgentLabels, useAgents, type AgentFilters, type AgentSummary } from './agentsApi'
import { controlClass, primaryButtonClass, secondaryButtonClass } from './controls'
import { LabelChip } from './LabelChip'
import { osName } from './osName'
import { LabelsManager } from './LabelsManager'
import { PresenceBadge } from './PresenceBadge'

const columns = ['name', 'status', 'os', 'version', 'lastSeen', 'groups', 'tags'] as const
const statuses = ['online', 'offline', 'revoked'] as const

/** Pages > Agents (docs/UI.md): the agents of the instance with their live status, filters, and the "Add" wizard. */
export function AgentsPage() {
  const { t, i18n } = useTranslation()
  const [params, setParams] = useSearchParams()
  const isAdmin = useMe().data?.roles.includes('Admin') ?? false
  const [adding, setAdding] = useState(false)
  const [managing, setManaging] = useState(false)

  const filters: AgentFilters = {
    group: params.get('group') ?? undefined,
    tag: params.get('tag') ?? undefined,
    status: params.get('status') ?? undefined,
    q: params.get('q') ?? undefined,
  }
  const agents = useAgents(filters)
  const groups = useAgentLabels('group')
  const tags = useAgentLabels('tag')
  const filtered = Object.values(filters).some((value) => value !== undefined && value !== '')

  function setFilter(name: keyof AgentFilters, value: string) {
    setParams(
      (current) => {
        const next = new URLSearchParams(current)
        if (value === '') next.delete(name)
        else next.set(name, value)
        return next
      },
      { replace: true },
    )
  }

  let body
  if (agents.isPending) {
    body = <p role="status">{t('agents.loading')}</p>
  } else if (agents.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('agents.failed')}
      </p>
    )
  } else if (agents.data.length === 0) {
    body = <p className="text-muted-foreground text-sm">{t(filtered ? 'agents.noMatch' : 'agents.empty')}</p>
  } else {
    const now = new Date()
    body = (
      <>
        <div className={cn('overflow-x-auto', agents.isPlaceholderData && 'opacity-60')}>
          <table className="w-full text-left text-sm">
            <caption className="sr-only">{t('agents.title')}</caption>
            <thead className="text-muted-foreground text-xs">
              <tr>
                {columns.map((column) => (
                  <th key={column} scope="col" className="px-3 py-2 font-medium whitespace-nowrap">
                    {t(`agents.columns.${column}`)}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {agents.data.map((agent) => (
                <Row key={agent.id} agent={agent} now={now} locale={i18n.language} />
              ))}
            </tbody>
          </table>
        </div>
        <p className="text-muted-foreground mt-3 text-xs" data-testid="agents-total">
          {t('agents.total', { count: agents.data.length })}
        </p>
      </>
    )
  }

  return (
    <main className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-2xl font-bold tracking-tight">{t('agents.title')}</h1>
        <div className="flex flex-wrap gap-2">
          {isAdmin && (
            <button
              type="button"
              className={secondaryButtonClass}
              onClick={() => {
                setManaging(true)
              }}
            >
              <Tag aria-hidden className="mr-1.5 inline size-4 align-text-bottom" />
              {t('agents.manageLabels')}
            </button>
          )}
          {isAdmin && (
            <button
              type="button"
              className={primaryButtonClass}
              onClick={() => {
                setAdding(true)
              }}
            >
              <Plus aria-hidden className="mr-1 inline size-4 align-text-bottom" />
              {t('agents.add')}
            </button>
          )}
        </div>
      </div>
      <form
        aria-label={t('agents.filters.label')}
        className="flex flex-wrap items-end gap-3"
        onSubmit={(event) => {
          event.preventDefault()
        }}
      >
        <label className="flex flex-col gap-1 text-xs">
          {t('agents.filters.search')}
          <input
            type="search"
            className={cn(controlClass, 'min-w-[220px]')}
            placeholder={t('agents.filters.searchPlaceholder')}
            maxLength={128}
            value={params.get('q') ?? ''}
            onChange={(event) => {
              setFilter('q', event.target.value)
            }}
          />
        </label>
        <label className="flex flex-col gap-1 text-xs">
          {t('agents.filters.status')}
          <select
            className={controlClass}
            value={params.get('status') ?? ''}
            onChange={(event) => {
              setFilter('status', event.target.value)
            }}
          >
            <option value="">{t('agents.filters.allStatuses')}</option>
            {statuses.map((status) => (
              <option key={status} value={status}>
                {t(
                  `agents.presence.${status === 'online' ? 'Online' : status === 'offline' ? 'Offline' : 'Revoked'}`,
                )}
              </option>
            ))}
          </select>
        </label>
        <label className="flex flex-col gap-1 text-xs">
          {t('agents.filters.group')}
          <select
            className={controlClass}
            value={params.get('group') ?? ''}
            onChange={(event) => {
              setFilter('group', event.target.value)
            }}
          >
            <option value="">{t('agents.filters.allGroups')}</option>
            {groups.data?.map((group) => (
              <option key={group.id} value={group.id}>
                {group.name}
              </option>
            ))}
          </select>
        </label>
        <label className="flex flex-col gap-1 text-xs">
          {t('agents.filters.tag')}
          <select
            className={controlClass}
            value={params.get('tag') ?? ''}
            onChange={(event) => {
              setFilter('tag', event.target.value)
            }}
          >
            <option value="">{t('agents.filters.allTags')}</option>
            {tags.data?.map((tag) => (
              <option key={tag.id} value={tag.id}>
                {tag.name}
              </option>
            ))}
          </select>
        </label>
      </form>
      <section className="bg-card rounded-card shadow-card p-[22px]">{body}</section>
      {adding && (
        <AddAgentDialog
          onClose={() => {
            setAdding(false)
          }}
        />
      )}
      {managing && (
        <LabelsManager
          onClose={() => {
            setManaging(false)
          }}
        />
      )}
    </main>
  )
}

function Row({ agent, now, locale }: { agent: AgentSummary; now: Date; locale: string }) {
  const { t } = useTranslation()
  const OsIcon = agent.os === 'windows' ? Monitor : Terminal
  return (
    <tr className="hover:bg-surface-2 border-t transition-colors">
      <th scope="row" className="px-3 py-3 text-left font-semibold">
        <Link
          to={`/agents/${agent.id}`}
          className="hover:text-accent focus-visible:ring-ring rounded outline-none focus-visible:ring-2"
        >
          {agent.name}
        </Link>
        {agent.hostname !== agent.name && (
          <span className="text-muted-foreground block text-xs font-normal">{agent.hostname}</span>
        )}
      </th>
      <td className="px-3 py-3">
        <PresenceBadge presence={agent.presence} />
      </td>
      <td className="px-3 py-3 whitespace-nowrap">
        <OsIcon aria-hidden className="text-muted-foreground mr-1.5 inline size-4 align-text-bottom" />
        {osName(agent.os, t)}
        <span className="text-muted-foreground ml-1 text-xs">{agent.arch}</span>
      </td>
      <td className="px-3 py-3 whitespace-nowrap">{agent.agentVersion}</td>
      <td className="px-3 py-3 whitespace-nowrap">
        {agent.lastSeenAt === null ? (
          <span className="text-muted-foreground">{t('agents.never')}</span>
        ) : (
          <time dateTime={agent.lastSeenAt}>{formatRelative(new Date(agent.lastSeenAt), now, locale)}</time>
        )}
      </td>
      <td className="px-3 py-3">
        <div className="flex flex-wrap gap-1">
          {agent.groups.map((group) => (
            <LabelChip key={group.id} label={group} />
          ))}
        </div>
      </td>
      <td className="px-3 py-3">
        <div className="flex flex-wrap gap-1">
          {agent.tags.map((tag) => (
            <LabelChip key={tag.id} label={tag} />
          ))}
        </div>
      </td>
    </tr>
  )
}
