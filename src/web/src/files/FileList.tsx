import { File, Folder, HardDrive, Link2, Lock, type LucideIcon } from 'lucide-react'
import { useEffect, useMemo, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { secondaryButtonClass } from '@/agents/controls'
import { useFormatBytes, useFormatters } from '@/lib/format'
import { cn } from '@/lib/utils'
import type { FsEntry, FsEntryType } from './filesApi'
import { joinPath, type PathStyle } from './paths'
import type { Selection } from './selection/useSelection'

/** Fixed row height: what makes it possible to draw only the rows in view (windowing). */
export const rowHeight = 44
/** Rows drawn above and below the visible ones, so a fast scroll never shows a blank. */
export const overscan = 8
/** Height assumed until the real one is measured (and where nothing can be measured). */
const defaultViewport = 448
/** The next page is requested when the drawn rows come within this many rows of the end of what is loaded. */
const prefetchRows = 40

const icons: Record<FsEntryType, LucideIcon> = {
  file: File,
  directory: Folder,
  symlink: Link2,
  other: File,
}

const columns =
  'grid gap-x-3 grid-cols-[2.25rem_minmax(0,1fr)_5.5rem] min-[700px]:grid-cols-[2.25rem_minmax(0,1fr)_6rem_6rem_10rem]'

/**
 * The entries of a folder as a table. A folder of tens of thousands of entries stays smooth because only the rows in
 * view are in the DOM, and the next page is requested as the end of what is loaded comes into view.
 */
export function FileList({
  entries,
  parent,
  style,
  selection,
  onOpen,
  hasMore,
  fetchingMore,
  loadFailed,
  onLoadMore,
}: {
  entries: readonly FsEntry[]
  /** The folder shown; `''` for the list of roots (entry names are then absolute paths). */
  parent: string
  style: PathStyle
  selection: Selection
  onOpen: (path: string) => void
  hasMore: boolean
  fetchingMore: boolean
  /** The last request for a next page failed: it is not repeated by itself. */
  loadFailed: boolean
  onLoadMore: () => void
}) {
  const { t, i18n } = useTranslation()
  const formatBytes = useFormatBytes()
  const { integer } = useFormatters()
  const dateTime = useMemo(
    () => new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium', timeStyle: 'short' }),
    [i18n.language],
  )
  const scroller = useRef<HTMLDivElement>(null)
  const [scrollTop, setScrollTop] = useState(0)
  const [viewport, setViewport] = useState(defaultViewport)

  useEffect(() => {
    const element = scroller.current
    if (element === null || typeof ResizeObserver === 'undefined') return undefined
    const observer = new ResizeObserver(() => {
      if (element.clientHeight > 0) setViewport(element.clientHeight)
    })
    observer.observe(element)
    return () => {
      observer.disconnect()
    }
  }, [])

  const total = entries.length
  const first = Math.max(0, Math.floor(scrollTop / rowHeight) - overscan)
  const end = Math.min(total, Math.ceil((scrollTop + viewport) / rowHeight) + overscan)

  useEffect(() => {
    if (hasMore && !fetchingMore && !loadFailed && end >= total - prefetchRows) onLoadMore()
  }, [hasMore, fetchingMore, loadFailed, end, total, onLoadMore])

  const rows = []
  for (let index = first; index < end; index++) {
    const entry = entries[index]
    if (entry === undefined) break
    const path = joinPath(parent, entry.name, style)
    const state = selection.stateOf(path)
    const Icon = parent === '' ? HardDrive : icons[entry.type]
    const openable = entry.readable && (entry.type === 'directory' || entry.type === 'symlink')
    rows.push(
      <div
        key={entry.name}
        role="row"
        aria-rowindex={index + 2}
        data-readable={entry.readable}
        style={{ position: 'absolute', top: index * rowHeight, height: rowHeight, left: 0, right: 0 }}
        className={cn(
          columns,
          'border-border hover:bg-surface-2 items-center border-b px-2 text-sm',
          !entry.readable && 'text-muted-foreground',
          state !== 'none' && 'bg-accent-soft',
        )}
      >
        <div role="cell">
          <input
            type="checkbox"
            className="accent-accent size-4"
            aria-label={t('agents.files.selectEntry', { name: entry.name })}
            checked={state !== 'none'}
            disabled={!entry.readable || state === 'covered'}
            title={
              !entry.readable
                ? t('agents.files.unreadable')
                : state === 'covered'
                  ? t('agents.files.covered')
                  : undefined
            }
            onChange={() => {
              selection.toggle({ path, name: entry.name, type: entry.type })
            }}
          />
        </div>
        <div role="cell" className="flex min-w-0 items-center gap-2">
          <Icon aria-hidden className="text-muted-foreground size-4 shrink-0" />
          {openable ? (
            <button
              type="button"
              aria-label={t('agents.files.open', { name: entry.name })}
              className="hover:text-accent min-w-0 truncate text-left font-medium"
              onClick={() => {
                onOpen(path)
              }}
            >
              {entry.name}
            </button>
          ) : (
            <span className="min-w-0 truncate">{entry.name}</span>
          )}
          {!entry.readable && (
            <span title={t('agents.files.unreadable')} className="shrink-0">
              <Lock aria-label={t('agents.files.unreadable')} role="img" className="size-3.5" />
            </span>
          )}
          {state === 'covered' && (
            <span className="bg-surface-2 rounded-pill shrink-0 px-2 py-0.5 text-[11px] font-semibold">
              {t('agents.files.covered')}
            </span>
          )}
        </div>
        <div role="cell" className="text-muted-foreground hidden min-[700px]:block">
          {t(`agents.files.types.${entry.type}`)}
        </div>
        <div role="cell" className="text-muted-foreground text-right tabular-nums">
          {entry.type === 'file' ? formatBytes(entry.sizeBytes) : ''}
        </div>
        <div role="cell" className="text-muted-foreground hidden min-[700px]:block">
          {entry.modifiedAt === null ? '' : dateTime.format(new Date(entry.modifiedAt))}
        </div>
      </div>,
    )
  }

  return (
    <div className="flex flex-col gap-2">
      <div role="table" aria-label={t('agents.files.listLabel')} aria-rowcount={total + 1}>
        <div
          role="row"
          aria-rowindex={1}
          className={cn(
            columns,
            'text-muted-foreground border-border items-center border-b px-2 py-2 text-xs font-semibold',
          )}
        >
          <div role="columnheader">
            <span className="sr-only">{t('agents.files.columns.select')}</span>
          </div>
          <div role="columnheader">{t('agents.files.columns.name')}</div>
          <div role="columnheader" className="hidden min-[700px]:block">
            {t('agents.files.columns.type')}
          </div>
          <div role="columnheader" className="text-right">
            {t('agents.files.columns.size')}
          </div>
          <div role="columnheader" className="hidden min-[700px]:block">
            {t('agents.files.columns.modified')}
          </div>
        </div>
        <div
          ref={scroller}
          role="rowgroup"
          data-testid="file-scroller"
          className="h-[28rem] overflow-y-auto"
          onScroll={(event) => {
            setScrollTop(event.currentTarget.scrollTop)
          }}
        >
          <div style={{ height: total * rowHeight, position: 'relative' }}>{rows}</div>
        </div>
      </div>
      <div className="flex flex-wrap items-center gap-3">
        <p role="status" className="text-muted-foreground text-xs">
          {fetchingMore
            ? t('agents.files.loadingMore')
            : t('agents.files.loaded', { count: total, n: integer(total) })}
        </p>
        {hasMore && (
          <button type="button" className={secondaryButtonClass} disabled={fetchingMore} onClick={onLoadMore}>
            {loadFailed ? t('agents.files.retry') : t('agents.files.loadMore')}
          </button>
        )}
      </div>
    </div>
  )
}
