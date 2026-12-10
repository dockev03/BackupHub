import { Info, RefreshCw } from 'lucide-react'
import { useEffect, useMemo, useRef } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, useSearchParams } from 'react-router'
import { useMe } from '@/auth/session'
import type { AgentDetail } from '@/agents/agentsApi'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Breadcrumb } from './Breadcrumb'
import { DirectoryTree } from './DirectoryTree'
import { FileList } from './FileList'
import { fsErrorKind, useDirectory, useResetDirectories } from './filesApi'
import { FsState } from './FsState'
import { parentPath, pathStyle } from './paths'
import { SelectionPanel } from './selection/SelectionPanel'
import type { Selection } from './selection/useSelection'

/** Query parameter holding the folder shown, so that reload and the back button keep the place. */
export const pathParam = 'path'

/** The "Files" tab of an agent: tree, folder contents and the selection panel. Metadata only. */
export function FilesTab({ agent, selection }: { agent: AgentDetail; selection: Selection }) {
  const { t } = useTranslation()
  const [params, setParams] = useSearchParams()
  const path = params.get(pathParam) ?? ''
  const { id, os, presence } = agent.summary
  const style = pathStyle(os)
  const revoked = presence === 'Revoked'
  const directory = useDirectory(id, path, !revoked)
  const reset = useResetDirectories(id)
  const isAdmin = useMe().data?.roles.includes('Admin') ?? false
  // The selection becomes the sources of a new job (the editor opens on the Jobs page with them filled in).
  const newJobLink = `/jobs?${new URLSearchParams([
    ['new', '1'],
    ['agent', id],
    ...selection.items.map((item): [string, string] => ['source', item.path]),
  ]).toString()}`

  const navigate = (next: string) => {
    setParams((current) => {
      const updated = new URLSearchParams(current)
      if (next === '') updated.delete(pathParam)
      else updated.set(pathParam, next)
      return updated
    })
  }

  // An agent that comes back online: what failed or went stale while it was away is read again.
  const wasOnline = useRef(presence === 'Online')
  useEffect(() => {
    if (presence === 'Online' && !wasOnline.current) void reset()
    wasOnline.current = presence === 'Online'
  }, [presence, reset])

  const entries = useMemo(() => directory.data?.pages.flatMap((page) => page.entries) ?? [], [directory.data])
  const { fetchNextPage } = directory
  const loadMore = useMemo(
    () => () => {
      void fetchNextPage()
    },
    [fetchNextPage],
  )

  let content
  if (revoked) {
    content = (
      <p role="status" className="text-muted-foreground text-sm">
        {t('agents.files.revoked')}
      </p>
    )
  } else if (directory.isPending) {
    content = (
      <p role="status" className="text-muted-foreground text-sm">
        {t('agents.files.loading')}
      </p>
    )
  } else if (directory.isError && directory.data === undefined) {
    content = (
      <FsState
        kind={fsErrorKind(directory.error)}
        retrying={directory.isFetching}
        onRetry={() => {
          void reset(path)
        }}
        onBackToRoots={() => {
          navigate('')
        }}
        onBackToParent={() => {
          navigate(parentPath(path, agent.allowedRoots, style))
        }}
      />
    )
  } else if (entries.length === 0) {
    content = (
      <p className="text-muted-foreground text-sm">
        {t(path === '' ? 'agents.files.emptyRoots' : 'agents.files.empty')}
      </p>
    )
  } else {
    content = (
      <>
        {presence === 'Offline' && (
          <p role="status" className="bg-surface-2 rounded-xl px-3 py-2 text-sm">
            {t('agents.files.stale')}
          </p>
        )}
        <FileList
          key={path}
          entries={entries}
          parent={path}
          style={style}
          selection={selection}
          onOpen={navigate}
          hasMore={directory.hasNextPage}
          fetchingMore={directory.isFetchingNextPage}
          loadFailed={directory.isFetchNextPageError}
          onLoadMore={loadMore}
        />
      </>
    )
  }

  return (
    <div className="grid items-start gap-4 min-[1100px]:grid-cols-[16rem_minmax(0,1fr)_18rem]">
      <section className="bg-card rounded-card shadow-card p-[22px]">
        <h2 className="mb-3 text-sm font-bold">{t('agents.files.treeLabel')}</h2>
        {!revoked && <DirectoryTree agentId={id} style={style} currentPath={path} onNavigate={navigate} />}
      </section>
      <section className="bg-card rounded-card shadow-card flex min-w-0 flex-col gap-3 p-[22px]">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <Breadcrumb path={path} roots={agent.allowedRoots} os={os} onNavigate={navigate} />
          <button
            type="button"
            className={`${secondaryButtonClass} inline-flex items-center gap-1.5`}
            disabled={revoked || directory.isFetching}
            onClick={() => {
              void reset(path)
            }}
          >
            <RefreshCw aria-hidden className="size-4" />
            {t('agents.files.refresh')}
          </button>
        </div>
        <p className="text-muted-foreground flex items-center gap-1.5 text-xs">
          <Info aria-hidden className="size-3.5 shrink-0" />
          {t('agents.files.notice')}
        </p>
        {content}
      </section>
      <SelectionPanel
        items={selection.items}
        onRemove={selection.remove}
        onClear={selection.clear}
        actions={
          isAdmin && selection.items.length > 0 && !revoked ? (
            <Link to={newJobLink} className={`${primaryButtonClass} text-center`}>
              {t('agents.files.selection.createJob')}
            </Link>
          ) : undefined
        }
      />
    </div>
  )
}
