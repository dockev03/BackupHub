import { ArrowLeft, ChevronRight, HardDrive, Info, RotateCcw } from 'lucide-react'
import { Fragment, useMemo } from 'react'
import { useTranslation } from 'react-i18next'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { FileList } from '@/files/FileList'
import { SelectionPanel } from '@/files/selection/SelectionPanel'
import type { Selection } from '@/files/selection/useSelection'
import { SnapshotError } from './SnapshotError'
import { useSnapshotTree, type Snapshot } from './snapshotsApi'

/** The trail from the snapshot's root (always `/`, also for a Windows agent: `/C/Users/...`) down to `path`. */
function SnapshotTrail({ path, onNavigate }: { path: string; onNavigate: (path: string) => void }) {
  const { t } = useTranslation()
  const segments = path.split('/').filter((part) => part !== '')
  const link = 'hover:text-accent rounded px-1 py-0.5 font-medium'
  const crumbs = [
    { label: '/', path: '/' },
    ...segments.map((segment, index) => ({
      label: segment,
      path: `/${segments.slice(0, index + 1).join('/')}`,
    })),
  ]
  return (
    <nav aria-label={t('agents.files.breadcrumbLabel')}>
      <ol className="text-muted-foreground flex flex-wrap items-center gap-1 text-sm">
        {crumbs.map((crumb, index) => {
          const last = index === crumbs.length - 1
          const label =
            index === 0 ? (
              <span className="flex items-center gap-1.5">
                <HardDrive aria-hidden className="size-4" />
                {t('snapshots.tree.root')}
              </span>
            ) : (
              crumb.label
            )
          return (
            <Fragment key={crumb.path}>
              {index > 0 && (
                <li aria-hidden>
                  <ChevronRight className="size-4" />
                </li>
              )}
              <li className="min-w-0">
                {last ? (
                  <span aria-current="page" className="text-foreground px-1 font-semibold break-all">
                    {label}
                  </span>
                ) : (
                  <button
                    type="button"
                    className={`${link} break-all`}
                    onClick={() => {
                      onNavigate(crumb.path)
                    }}
                  >
                    {label}
                  </button>
                )}
              </li>
            </Fragment>
          )
        })}
      </ol>
    </nav>
  )
}

/**
 * One snapshot, folder by folder (metadata only, as the file browser). The selection is what a restore takes; with
 * nothing selected the whole snapshot is restored.
 */
export function SnapshotBrowser({
  jobId,
  snapshot,
  path,
  onNavigate,
  onBack,
  selection,
  onRestore,
}: {
  jobId: string
  snapshot: Snapshot
  path: string
  onNavigate: (path: string) => void
  onBack: () => void
  selection: Selection
  /** Absent for readers. */
  onRestore?: ((paths: readonly string[]) => void) | undefined
}) {
  const { t, i18n } = useTranslation()
  const tree = useSnapshotTree(jobId, snapshot.id, path)
  const entries = useMemo(() => tree.data?.pages.flatMap((page) => page.entries) ?? [], [tree.data])
  const { fetchNextPage } = tree
  const loadMore = useMemo(
    () => () => {
      void fetchNextPage()
    },
    [fetchNextPage],
  )
  const when = new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium', timeStyle: 'medium' }).format(
    new Date(snapshot.time),
  )

  let content
  if (tree.isPending) {
    content = (
      <p role="status" className="text-muted-foreground text-sm">
        {t('snapshots.tree.loading')}
      </p>
    )
  } else if (tree.isError && tree.data === undefined) {
    content = (
      <SnapshotError
        error={tree.error}
        retrying={tree.isFetching}
        onRetry={() => {
          void tree.refetch()
        }}
      />
    )
  } else if (entries.length === 0) {
    content = <p className="text-muted-foreground text-sm">{t('snapshots.tree.empty')}</p>
  } else {
    content = (
      <FileList
        key={path}
        entries={entries}
        parent={path}
        style="posix"
        selection={selection}
        onOpen={onNavigate}
        hasMore={tree.hasNextPage}
        fetchingMore={tree.isFetchingNextPage}
        loadFailed={tree.isFetchNextPageError}
        onLoadMore={loadMore}
      />
    )
  }

  return (
    <div className="grid items-start gap-4 min-[1100px]:grid-cols-[minmax(0,1fr)_18rem]">
      <section
        className="bg-card rounded-card shadow-card flex min-w-0 flex-col gap-3 p-[22px]"
        aria-label={t('snapshots.tree.label', { time: when })}
      >
        <div className="flex flex-wrap items-center justify-between gap-2">
          <button
            type="button"
            className="text-muted-foreground hover:text-foreground inline-flex items-center gap-1.5 text-sm"
            onClick={onBack}
          >
            <ArrowLeft aria-hidden className="size-4" />
            {t('snapshots.tree.back')}
          </button>
          <span className="text-muted-foreground text-xs">
            {t('snapshots.tree.snapshot', { time: when })}{' '}
            <span className="font-mono">{snapshot.shortId}</span>
          </span>
        </div>
        <SnapshotTrail path={path} onNavigate={onNavigate} />
        <p className="text-muted-foreground flex items-center gap-1.5 text-xs">
          <Info aria-hidden className="size-3.5 shrink-0" />
          {t('snapshots.tree.notice')}
        </p>
        {content}
      </section>
      <SelectionPanel
        items={selection.items}
        onRemove={selection.remove}
        onClear={selection.clear}
        actions={
          onRestore !== undefined ? (
            <div className="flex flex-col gap-2">
              <button
                type="button"
                className={`${primaryButtonClass} inline-flex items-center justify-center gap-1.5`}
                disabled={selection.items.length === 0}
                onClick={() => {
                  onRestore(selection.items.map((item) => item.path))
                }}
              >
                <RotateCcw aria-hidden className="size-4" />
                {t('snapshots.restoreSelection')}
              </button>
              <button
                type="button"
                className={secondaryButtonClass}
                onClick={() => {
                  onRestore([])
                }}
              >
                {t('snapshots.restoreAll')}
              </button>
            </div>
          ) : undefined
        }
      />
    </div>
  )
}
