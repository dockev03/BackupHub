import { FolderOpen, GitCompare, RotateCcw } from 'lucide-react'
import { useId, useMemo } from 'react'
import { useTranslation } from 'react-i18next'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { inputClass } from '@/pages/auth/fields'
import { useFormatBytes, useFormatters } from '@/lib/format'
import { SnapshotError } from './SnapshotError'
import { snapshotKindOf, useSnapshots, type Snapshot, type SnapshotKind } from './snapshotsApi'

const kinds: readonly SnapshotKind[] = ['all', 'paths', 'database', 'compose']

/**
 * The snapshots of a job, newest first. Two can be ticked to compare them; each one can be browsed, and an
 * administrator can restore it whole.
 */
export function SnapshotList({
  jobId,
  kind,
  onKindChange,
  compared,
  onToggleCompared,
  onCompare,
  onBrowse,
  onRestoreAll,
}: {
  jobId: string
  kind: SnapshotKind
  onKindChange: (kind: SnapshotKind) => void
  compared: readonly string[]
  onToggleCompared: (id: string) => void
  /** Oldest first: restic diff reads "from" then "to". */
  onCompare: (from: string, to: string) => void
  onBrowse: (snapshot: Snapshot) => void
  /** Absent for readers: restoring is for administrators. */
  onRestoreAll?: ((snapshot: Snapshot) => void) | undefined
}) {
  const { t, i18n } = useTranslation()
  const formatBytes = useFormatBytes()
  const { integer } = useFormatters()
  const kindId = useId()
  // The API asks for an instance with kind=database: "Databases" reads every snapshot and keeps those of a database.
  const list = useSnapshots(jobId, { kind: kind === 'database' ? 'all' : kind })
  const dateTime = useMemo(
    () => new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium', timeStyle: 'medium' }),
    [i18n.language],
  )
  const snapshots = useMemo(
    () =>
      (list.data?.snapshots ?? [])
        .filter((s) => kind !== 'database' || snapshotKindOf(s) === 'database')
        .sort((a, b) => b.time.localeCompare(a.time)),
    [list.data, kind],
  )

  let content
  if (list.isPending) {
    content = (
      <p role="status" className="text-muted-foreground text-sm">
        {t('snapshots.loading')}
      </p>
    )
  } else if (list.isError) {
    content = (
      <SnapshotError
        error={list.error}
        retrying={list.isFetching}
        onRetry={() => {
          void list.refetch()
        }}
      />
    )
  } else if (snapshots.length === 0) {
    content = <p className="text-muted-foreground text-sm">{t('snapshots.empty')}</p>
  } else {
    content = (
      <div className="relative overflow-x-auto">
        <table className="w-full text-sm" aria-label={t('snapshots.listLabel')}>
          <thead>
            <tr className="text-muted-foreground border-border border-b text-left text-xs font-semibold">
              <th className="w-8 py-2 pr-2">
                <span className="sr-only">{t('snapshots.columns.compare')}</span>
              </th>
              <th className="py-2 pr-3">{t('snapshots.columns.time')}</th>
              <th className="py-2 pr-3">{t('snapshots.columns.id')}</th>
              <th className="hidden py-2 pr-3 min-[900px]:table-cell">{t('snapshots.columns.kind')}</th>
              <th className="hidden py-2 pr-3 min-[700px]:table-cell">{t('snapshots.columns.host')}</th>
              <th className="py-2 pr-3 text-right">{t('snapshots.columns.files')}</th>
              <th className="hidden py-2 pr-3 text-right min-[700px]:table-cell">
                {t('snapshots.columns.size')}
              </th>
              <th className="hidden py-2 pr-3 text-right min-[900px]:table-cell">
                {t('snapshots.columns.added')}
              </th>
              <th className="py-2 text-right">
                <span className="sr-only">{t('snapshots.columns.actions')}</span>
              </th>
            </tr>
          </thead>
          <tbody>
            {snapshots.map((snapshot) => {
              const ticked = compared.includes(snapshot.id)
              const when = dateTime.format(new Date(snapshot.time))
              return (
                <tr
                  key={snapshot.id}
                  data-testid="snapshot-row"
                  className={`border-border hover:bg-surface-2 border-b ${ticked ? 'bg-accent-soft' : ''}`}
                >
                  <td className="py-2 pr-2">
                    <input
                      type="checkbox"
                      className="accent-accent size-4"
                      aria-label={t('snapshots.compareEntry', { time: when })}
                      checked={ticked}
                      disabled={!ticked && compared.length >= 2}
                      onChange={() => {
                        onToggleCompared(snapshot.id)
                      }}
                    />
                  </td>
                  <td className="py-2 pr-3 whitespace-nowrap">{when}</td>
                  <td className="py-2 pr-3 font-mono text-xs">{snapshot.shortId}</td>
                  <td className="text-muted-foreground hidden py-2 pr-3 min-[900px]:table-cell">
                    {t(`snapshots.kinds.${snapshotKindOf(snapshot)}`)}
                  </td>
                  <td className="text-muted-foreground hidden py-2 pr-3 min-[700px]:table-cell">
                    {snapshot.hostname}
                  </td>
                  <td className="py-2 pr-3 text-right tabular-nums">
                    {snapshot.totalFilesProcessed === null
                      ? t('common.none')
                      : integer(snapshot.totalFilesProcessed)}
                  </td>
                  <td className="hidden py-2 pr-3 text-right tabular-nums min-[700px]:table-cell">
                    {snapshot.totalBytesProcessed === null
                      ? t('common.none')
                      : formatBytes(snapshot.totalBytesProcessed)}
                  </td>
                  <td className="hidden py-2 pr-3 text-right tabular-nums min-[900px]:table-cell">
                    {snapshot.dataAddedBytes === null
                      ? t('common.none')
                      : formatBytes(snapshot.dataAddedBytes)}
                  </td>
                  <td className="py-2 text-right">
                    <div className="flex justify-end gap-1">
                      <button
                        type="button"
                        className={`${secondaryButtonClass} inline-flex items-center gap-1.5 px-3 py-1.5 text-xs`}
                        aria-label={t('snapshots.browseFor', { time: when })}
                        onClick={() => {
                          onBrowse(snapshot)
                        }}
                      >
                        <FolderOpen aria-hidden className="size-3.5" />
                        {t('snapshots.browse')}
                      </button>
                      {onRestoreAll !== undefined && (
                        <button
                          type="button"
                          className={`${secondaryButtonClass} inline-flex items-center gap-1.5 px-3 py-1.5 text-xs`}
                          aria-label={t('snapshots.restoreAllFor', { time: when })}
                          onClick={() => {
                            onRestoreAll(snapshot)
                          }}
                        >
                          <RotateCcw aria-hidden className="size-3.5" />
                          {t('snapshots.restoreAll')}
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
    )
  }

  return (
    <section className="bg-card rounded-card shadow-card flex flex-col gap-4 p-[22px]">
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div className="flex flex-col gap-1.5">
          <label htmlFor={kindId} className="text-sm font-medium">
            {t('snapshots.kindFilter')}
          </label>
          <select
            id={kindId}
            className={inputClass}
            value={kind}
            onChange={(event) => {
              onKindChange(event.target.value as SnapshotKind)
            }}
          >
            {kinds.map((k) => (
              <option key={k} value={k}>
                {t(`snapshots.kinds.${k}`)}
              </option>
            ))}
          </select>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <span className="text-muted-foreground text-xs" role="status">
            {t('snapshots.compareHint', { count: compared.length })}
          </span>
          <button
            type="button"
            className={`${primaryButtonClass} inline-flex items-center gap-1.5`}
            disabled={compared.length !== 2}
            onClick={() => {
              const [from, to] = snapshots.filter((s) => compared.includes(s.id)).reverse()
              if (from !== undefined && to !== undefined) onCompare(from.id, to.id)
            }}
          >
            <GitCompare aria-hidden className="size-4" />
            {t('snapshots.compare')}
          </button>
        </div>
      </div>
      {list.data?.truncated === true && (
        <p role="status" className="bg-surface-2 rounded-xl px-3 py-2 text-xs">
          {t('snapshots.truncated')}
        </p>
      )}
      {content}
    </section>
  )
}
