import { ChevronDown, ChevronRight, Folder, HardDrive } from 'lucide-react'
import { useMemo, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { cn } from '@/lib/utils'
import { fsErrorKind, useDirectory } from './filesApi'
import { isWithin, joinPath, samePath, type PathStyle } from './paths'

/** The folders of an agent, one level loaded when a branch is opened. Shares its cache with the list. */
export function DirectoryTree({
  agentId,
  style,
  currentPath,
  onNavigate,
}: {
  agentId: string
  style: PathStyle
  currentPath: string
  onNavigate: (path: string) => void
}) {
  const { t } = useTranslation()
  const roots = useDirectory(agentId, '')
  const entries = useMemo(() => roots.data?.pages.flatMap((page) => page.entries) ?? [], [roots.data])

  return (
    <nav aria-label={t('agents.files.treeLabel')}>
      {roots.isPending && (
        <p role="status" className="text-muted-foreground text-xs">
          {t('agents.files.loading')}
        </p>
      )}
      {roots.isError && (
        <p className="text-danger text-xs">{t(`agents.files.states.${fsErrorKind(roots.error)}.title`)}</p>
      )}
      <ul role="tree" aria-label={t('agents.files.rootsTitle')} className="flex flex-col gap-0.5">
        {entries.map((entry) => (
          <TreeNode
            key={entry.name}
            agentId={agentId}
            style={style}
            path={entry.name}
            label={entry.name}
            readable={entry.readable}
            isRoot
            currentPath={currentPath}
            onNavigate={onNavigate}
          />
        ))}
      </ul>
    </nav>
  )
}

function TreeNode({
  agentId,
  style,
  path,
  label,
  readable,
  isRoot,
  currentPath,
  onNavigate,
}: {
  agentId: string
  style: PathStyle
  path: string
  label: string
  readable: boolean
  isRoot: boolean
  currentPath: string
  onNavigate: (path: string) => void
}) {
  const { t } = useTranslation()
  const onTrail = currentPath !== '' && isWithin(currentPath, path, style)
  // Open by itself while the current folder is below it, until the user opens or closes it by hand.
  const [chosen, setChosen] = useState<boolean | undefined>(undefined)
  const expanded = chosen ?? onTrail
  const children = useDirectory(agentId, path, expanded && readable)
  const folders = useMemo(
    () =>
      children.data?.pages
        .flatMap((page) => page.entries)
        .filter((e) => e.type === 'directory' && e.readable) ?? [],
    [children.data],
  )
  // Folders come first in a listing: once a page holds something else, no folder is left on the next ones.
  const lastPage = children.data?.pages.at(-1)
  const moreFolders =
    children.hasNextPage && (lastPage?.entries.at(-1)?.type === 'directory' || lastPage === undefined)
  const current = currentPath !== '' && samePath(currentPath, path, style)
  const Icon = isRoot ? HardDrive : Folder
  const Chevron = expanded ? ChevronDown : ChevronRight

  return (
    <li role="treeitem" aria-expanded={readable ? expanded : undefined} aria-selected={current}>
      <div className={cn('flex items-center gap-1 rounded-xl pr-2', current && 'bg-accent-soft')}>
        <button
          type="button"
          disabled={!readable}
          aria-label={t(expanded ? 'agents.files.collapse' : 'agents.files.expand', { name: label })}
          className="hover:text-accent shrink-0 rounded p-1 disabled:opacity-30"
          onClick={() => {
            setChosen(!expanded)
          }}
        >
          <Chevron aria-hidden className="size-4" />
        </button>
        <button
          type="button"
          disabled={!readable}
          aria-current={current ? 'page' : undefined}
          className={cn(
            'hover:text-accent flex min-w-0 flex-1 items-center gap-1.5 py-1 text-left text-sm',
            current && 'font-semibold',
            !readable && 'text-muted-foreground',
          )}
          onClick={() => {
            onNavigate(path)
          }}
        >
          <Icon aria-hidden className="text-muted-foreground size-4 shrink-0" />
          <span className="truncate">{label}</span>
        </button>
      </div>
      {expanded && readable && (
        <ul role="group" className="border-border ml-3 flex flex-col gap-0.5 border-l pl-2">
          {children.isPending && (
            <li role="status" className="text-muted-foreground px-2 py-1 text-xs">
              {t('agents.files.loading')}
            </li>
          )}
          {children.isError && (
            <li className="text-danger px-2 py-1 text-xs">
              {t(`agents.files.states.${fsErrorKind(children.error)}.title`)}{' '}
              <button
                type="button"
                className="underline"
                onClick={() => {
                  void children.refetch()
                }}
              >
                {t('agents.files.retry')}
              </button>
            </li>
          )}
          {folders.map((folder) => (
            <TreeNode
              key={folder.name}
              agentId={agentId}
              style={style}
              path={joinPath(path, folder.name, style)}
              label={folder.name}
              readable
              isRoot={false}
              currentPath={currentPath}
              onNavigate={onNavigate}
            />
          ))}
          {moreFolders && (
            <li>
              <button
                type="button"
                className="text-muted-foreground hover:text-accent px-2 py-1 text-xs"
                disabled={children.isFetchingNextPage}
                onClick={() => {
                  void children.fetchNextPage()
                }}
              >
                {t('agents.files.loadMore')}
              </button>
            </li>
          )}
        </ul>
      )}
    </li>
  )
}
