import { ArrowLeft } from 'lucide-react'
import { useMemo, useState, type ReactNode } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, useParams, useSearchParams } from 'react-router'
import { ApiError } from '@/api/client'
import { useAgents } from '@/agents/agentsApi'
import { JobAnomalies } from '@/anomalies/AnomalyList'
import { useMe } from '@/auth/session'
import { Tabs } from '@/components/ui/tabs'
import { DeletionPanel } from '@/maintenance/DeletionPanel'
import { RestoreTestsPanel } from '@/maintenance/RestoreTestsPanel'
import { useDestinations } from '@/destinations/destinationsApi'
import { useSelection } from '@/files/selection/useSelection'
import { useJob, type BackupJob } from '@/jobs/jobsApi'
import { FileRestoreDialog } from './FileRestoreDialog'
import { FileRestoreList } from './FileRestoreList'
import { SnapshotBrowser } from './SnapshotBrowser'
import { SnapshotDiff } from './SnapshotDiff'
import { SnapshotList } from './SnapshotList'
import { useSnapshots, type Snapshot, type SnapshotKind } from './snapshotsApi'

const tabParam = 'tab'
const snapshotsTab = 'snapshots'
const restoresTab = 'restores'
const testsTab = 'tests'
const deletionsTab = 'deletions'
const anomaliesTab = 'anomalies'
const tabIds = [snapshotsTab, restoresTab, testsTab, deletionsTab, anomaliesTab] as const
/** What the Snapshots tab shows lives in the address, so that reload and the back button keep the place. */
const params = { kind: 'kind', snapshot: 'snapshot', path: 'path', from: 'from', to: 'to' } as const
const kinds: readonly SnapshotKind[] = ['all', 'paths', 'database', 'compose']

/** A job: its snapshots (list, browse, compare, restore: F21, F24, F25) and its file restores. */
export function JobDetailPage() {
  const { t } = useTranslation()
  const { id } = useParams()
  const job = useJob(id)

  let body: ReactNode
  if (job.isPending) {
    body = <p role="status">{t('jobs.loading')}</p>
  } else if (job.isError) {
    const notFound = job.error instanceof ApiError && job.error.status === 404
    body = (
      <p role="alert" className="text-danger text-sm">
        {t(notFound ? 'snapshots.page.notFound' : 'jobs.failed')}
      </p>
    )
  } else {
    body = <Detail job={job.data} />
  }

  return (
    <main className="flex flex-col gap-4">
      <Link
        to="/jobs"
        className="text-muted-foreground hover:text-foreground inline-flex items-center gap-1.5 text-sm"
      >
        <ArrowLeft aria-hidden className="size-4" />
        {t('snapshots.page.back')}
      </Link>
      {body}
    </main>
  )
}

function Detail({ job }: { job: BackupJob }) {
  const { t } = useTranslation()
  const isAdmin = useMe().data?.roles.includes('Admin') ?? false
  const agents = useAgents({})
  const destinations = useDestinations()
  const [search, setSearch] = useSearchParams()
  const tab = tabIds.find((id) => id === search.get(tabParam)) ?? snapshotsTab
  const requestedKind = search.get(params.kind)
  const kind = kinds.find((k) => k === requestedKind) ?? 'all'
  const snapshotId = search.get(params.snapshot)
  const path = search.get(params.path) ?? '/'
  const from = search.get(params.from)
  const to = search.get(params.to)
  const [compared, setCompared] = useState<readonly string[]>([])
  const [restoring, setRestoring] = useState<{ snapshot: Snapshot; paths: readonly string[] } | null>(null)
  // Kept here: the selection survives a trip into another folder of the same snapshot.
  const selection = useSelection('posix')
  // The browsed snapshot comes from the full list (also cached for the list itself).
  const all = useSnapshots(job.id, { kind: 'all' }, snapshotId !== null)
  const browsed = useMemo(() => all.data?.snapshots.find((s) => s.id === snapshotId), [all.data, snapshotId])
  const agentName = agents.data?.find((a) => a.id === job.agentId)?.name ?? t('jobs.unknownAgent')
  const destinationName =
    destinations.data?.find((d) => d.id === job.destinationId)?.name ?? t('jobs.unknownDestination')

  const update = (changes: Partial<Record<string, string | null>>) => {
    setSearch((current) => {
      const next = new URLSearchParams(current)
      for (const [key, value] of Object.entries(changes)) {
        if (value === null || value === undefined) next.delete(key)
        else next.set(key, value)
      }
      return next
    })
  }

  const backToList = () => {
    update({ [params.snapshot]: null, [params.path]: null, [params.from]: null, [params.to]: null })
  }

  let panel: ReactNode
  if (tab === restoresTab) {
    panel = <FileRestoreList jobId={job.id} isAdmin={isAdmin} />
  } else if (tab === testsTab) {
    panel = <RestoreTestsPanel jobId={job.id} isAdmin={isAdmin} />
  } else if (tab === deletionsTab) {
    panel = <DeletionPanel job={job} isAdmin={isAdmin} />
  } else if (tab === anomaliesTab) {
    panel = <JobAnomalies jobId={job.id} />
  } else if (from !== null && to !== null) {
    panel = <SnapshotDiff jobId={job.id} from={from} to={to} onBack={backToList} />
  } else if (snapshotId !== null) {
    panel =
      browsed !== undefined ? (
        <SnapshotBrowser
          jobId={job.id}
          snapshot={browsed}
          path={path}
          onNavigate={(next) => {
            update({ [params.path]: next === '/' ? null : next })
          }}
          onBack={() => {
            selection.clear()
            backToList()
          }}
          selection={selection}
          onRestore={
            isAdmin
              ? (paths) => {
                  setRestoring({ snapshot: browsed, paths })
                }
              : undefined
          }
        />
      ) : all.isPending ? (
        <p role="status" className="text-muted-foreground text-sm">
          {t('snapshots.loading')}
        </p>
      ) : (
        <p role="alert" className="text-danger text-sm">
          {t('snapshots.errors.snapshot_not_found')}
        </p>
      )
  } else {
    panel = (
      <SnapshotList
        jobId={job.id}
        kind={kind}
        onKindChange={(next) => {
          setCompared([])
          update({ [params.kind]: next === 'all' ? null : next })
        }}
        compared={compared}
        onToggleCompared={(snapshot) => {
          setCompared((current) =>
            current.includes(snapshot)
              ? current.filter((s) => s !== snapshot)
              : [...current, snapshot].slice(-2),
          )
        }}
        onCompare={(first, second) => {
          update({ [params.from]: first, [params.to]: second })
        }}
        onBrowse={(snapshot) => {
          selection.clear()
          update({ [params.snapshot]: snapshot.id, [params.path]: null })
        }}
        onRestoreAll={
          isAdmin
            ? (snapshot) => {
                setRestoring({ snapshot, paths: [] })
              }
            : undefined
        }
      />
    )
  }

  return (
    <>
      <header className="flex flex-col gap-1">
        <h1 className="text-2xl font-bold tracking-tight">{job.name}</h1>
        <p className="text-muted-foreground text-sm">{`${agentName} → ${destinationName}`}</p>
      </header>
      <Tabs
        label={t('snapshots.page.tabsLabel')}
        tabs={[
          { id: snapshotsTab, label: t('snapshots.page.tabs.snapshots') },
          { id: restoresTab, label: t('snapshots.page.tabs.restores') },
          { id: testsTab, label: t('snapshots.page.tabs.tests') },
          { id: deletionsTab, label: t('snapshots.page.tabs.deletions') },
          { id: anomaliesTab, label: t('snapshots.page.tabs.anomalies') },
        ]}
        value={tab}
        onChange={(next) => {
          update({ [tabParam]: next === snapshotsTab ? null : next })
        }}
      >
        {panel}
      </Tabs>
      {restoring !== null && (
        <FileRestoreDialog
          job={job}
          snapshot={restoring.snapshot}
          paths={restoring.paths}
          onClose={() => {
            setRestoring(null)
          }}
        />
      )}
    </>
  )
}
