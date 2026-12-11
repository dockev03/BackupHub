import { ArrowLeft, Info, RotateCcw } from 'lucide-react'
import { useMemo } from 'react'
import { useTranslation } from 'react-i18next'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Breadcrumb } from '@/files/Breadcrumb'
import { FileList } from '@/files/FileList'
import { SelectionPanel } from '@/files/selection/SelectionPanel'
import type { Selection } from '@/files/selection/useSelection'
import { SnapshotError } from './SnapshotError'
import { useSnapshotTree, type Snapshot } from './snapshotsApi'

/** The tree of a snapshot is always written with `/`, also for a Windows agent (`/C/Users/...`). */
const roots = ['/'] as const
const treeOs = 'linux'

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
        <Breadcrumb
          path={path}
          roots={roots}
          os={treeOs}
          onNavigate={(next) => {
            onNavigate(next === '' ? '/' : next)
          }}
        />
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
