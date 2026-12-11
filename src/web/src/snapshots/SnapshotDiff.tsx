import { ArrowLeft, ArrowRight } from 'lucide-react'
import { useMemo } from 'react'
import { useTranslation } from 'react-i18next'
import { useFormatBytes, useFormatters } from '@/lib/format'
import { cn } from '@/lib/utils'
import { SnapshotError } from './SnapshotError'
import { useSnapshotDiff, type SnapshotChangeKind } from './snapshotsApi'

const order: readonly SnapshotChangeKind[] = ['added', 'modified', 'removed', 'typeChanged', 'metadata']

/** The marker and tone of each kind of change (status tokens only, never a raw colour). */
const tone: Record<SnapshotChangeKind, { mark: string; className: string }> = {
  added: { mark: '+', className: 'bg-success-soft text-success' },
  modified: { mark: 'M', className: 'bg-accent-soft text-accent' },
  removed: { mark: '-', className: 'bg-danger-soft text-danger' },
  typeChanged: { mark: 'T', className: 'bg-surface-2 text-foreground' },
  metadata: { mark: 'U', className: 'bg-surface-2 text-muted-foreground' },
}

/** Two snapshots of a job side by side: counters, then the changed paths grouped by kind (F24). */
export function SnapshotDiff({
  jobId,
  from,
  to,
  onBack,
}: {
  jobId: string
  from: string
  to: string
  onBack: () => void
}) {
  const { t } = useTranslation()
  const formatBytes = useFormatBytes()
  const { integer } = useFormatters()
  const diff = useSnapshotDiff(jobId, from, to)
  const groups = useMemo(() => {
    const byKind = new Map<SnapshotChangeKind, string[]>()
    for (const change of diff.data?.changes ?? []) {
      const list = byKind.get(change.kind) ?? []
      list.push(change.path)
      byKind.set(change.kind, list)
    }
    return order.flatMap((kind) => {
      const paths = byKind.get(kind)
      return paths === undefined ? [] : [{ kind, paths }]
    })
  }, [diff.data])

  let content
  if (diff.isPending) {
    content = (
      <p role="status" className="text-muted-foreground text-sm">
        {t('snapshots.diff.loading')}
      </p>
    )
  } else if (diff.isError) {
    content = (
      <SnapshotError
        error={diff.error}
        retrying={diff.isFetching}
        onRetry={() => {
          void diff.refetch()
        }}
      />
    )
  } else {
    const s = diff.data.statistics
    const stats = [
      {
        key: 'added' as const,
        value: t('snapshots.diff.stats.addedValue', {
          files: integer(s.addedFiles),
          dirs: integer(s.addedDirs),
          size: formatBytes(s.addedBytes),
        }),
      },
      { key: 'changed' as const, value: integer(s.changedFiles) },
      {
        key: 'removed' as const,
        value: t('snapshots.diff.stats.removedValue', {
          files: integer(s.removedFiles),
          dirs: integer(s.removedDirs),
          size: formatBytes(s.removedBytes),
        }),
      },
    ]
    content = (
      <>
        <dl className="grid gap-3 sm:grid-cols-3" aria-label={t('snapshots.diff.statsLabel')}>
          {stats.map((stat) => (
            <div key={stat.key} className="bg-surface-2 rounded-2xl px-4 py-3">
              <dt className="text-muted-foreground text-xs font-semibold">
                {t(`snapshots.diff.stats.${stat.key}`)}
              </dt>
              <dd className="mt-1 text-sm font-semibold tabular-nums">{stat.value}</dd>
            </div>
          ))}
        </dl>
        {diff.data.truncated && (
          <p role="status" className="bg-surface-2 rounded-xl px-3 py-2 text-xs">
            {t('snapshots.diff.truncated')}
          </p>
        )}
        {groups.length === 0 ? (
          <p className="text-muted-foreground text-sm">{t('snapshots.diff.none')}</p>
        ) : (
          groups.map((group) => (
            <section key={group.kind} aria-labelledby={`diff-${group.kind}`} className="flex flex-col gap-2">
              <h3 id={`diff-${group.kind}`} className="text-sm font-bold">
                {t(`snapshots.diff.kinds.${group.kind}`, { count: group.paths.length })}
              </h3>
              <ul className="flex max-h-72 flex-col gap-1 overflow-y-auto" data-testid={`diff-${group.kind}`}>
                {group.paths.map((path) => (
                  <li key={path} className="flex items-center gap-2 text-sm">
                    <span
                      aria-hidden
                      className={cn(
                        'rounded-pill inline-flex size-5 shrink-0 items-center justify-center font-mono text-[11px] font-bold',
                        tone[group.kind].className,
                      )}
                    >
                      {tone[group.kind].mark}
                    </span>
                    <span className="min-w-0 font-mono text-xs break-all">{path}</span>
                  </li>
                ))}
              </ul>
            </section>
          ))
        )}
      </>
    )
  }

  return (
    <section
      className="bg-card rounded-card shadow-card flex flex-col gap-4 p-[22px]"
      aria-label={t('snapshots.diff.title')}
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
        <h2 className="flex items-center gap-2 text-base font-bold">
          {t('snapshots.diff.title')}
          <span className="text-muted-foreground inline-flex items-center gap-1 font-mono text-xs font-normal">
            {from.slice(0, 8)}
            <ArrowRight aria-hidden className="size-3" />
            {to.slice(0, 8)}
          </span>
        </h2>
      </div>
      {content}
    </section>
  )
}
