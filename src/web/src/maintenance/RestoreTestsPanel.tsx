import { Download } from 'lucide-react'
import { useId, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { useFormatBytes } from '@/lib/format'
import { Field, FormMessage } from '@/pages/auth/fields'
import { MaintenanceError } from './MaintenanceError'
import {
  isOperationActive,
  restoreTestReportUrl,
  useCancelOperation,
  useRestoreTests,
  useSaveRestoreTestSettings,
  useStartRestoreTest,
  type JobRestoreTests,
  type RestoreTest,
  type RestoreTestFileResult,
} from './maintenanceApi'
import { OperationBadge } from './OperationBadge'
import { formatDuration, useDateTime } from './useDateTime'

const inRange = (value: string, min: number, max: number) => {
  const n = Number(value)
  return value.trim() !== '' && Number.isInteger(n) && n >= min && n <= max
}

/** Automatic restore tests of a job (F23): their settings, the history and the report of each test. */
export function RestoreTestsPanel({ jobId, isAdmin }: { jobId: string; isAdmin: boolean }) {
  const { t } = useTranslation()
  const tests = useRestoreTests(jobId)
  if (tests.isPending) return <p role="status">{t('maintenance.tests.loading')}</p>
  if (tests.isError) {
    return (
      <p role="alert" className="text-danger text-sm">
        {t('maintenance.tests.loadError')}
      </p>
    )
  }
  return <Loaded jobId={jobId} isAdmin={isAdmin} data={tests.data} />
}

function Loaded({ jobId, isAdmin, data }: { jobId: string; isAdmin: boolean; data: JobRestoreTests }) {
  const { t } = useTranslation()
  const dateTime = useDateTime()
  const start = useStartRestoreTest(jobId)
  const cancel = useCancelOperation()
  const active = data.tests.find((test) => isOperationActive(test.status))
  const needsAttention =
    data.tests.find((test) => test.status === 'Succeeded' || test.status === 'Failed')?.passed === false

  return (
    <div className="flex flex-col gap-4">
      <section
        className="bg-card rounded-card shadow-card flex flex-col gap-4 p-[22px]"
        aria-label={t('maintenance.tests.title')}
      >
        <div className="flex flex-wrap items-start justify-between gap-2">
          <div>
            <h2 className="text-base font-semibold">{t('maintenance.tests.title')}</h2>
            <p className="text-muted-foreground mt-1 max-w-2xl text-sm">{t('maintenance.tests.intro')}</p>
          </div>
          {isAdmin &&
            (active === undefined ? (
              <button
                type="button"
                className={primaryButtonClass}
                disabled={start.isPending}
                onClick={() => {
                  start.mutate()
                }}
              >
                {t('maintenance.tests.runNow')}
              </button>
            ) : (
              <button
                type="button"
                className={secondaryButtonClass}
                disabled={cancel.isPending}
                onClick={() => {
                  cancel.mutate(active.id)
                }}
              >
                {t('maintenance.tests.cancel')}
              </button>
            ))}
        </div>
        <p className="text-sm" data-testid="next-test">
          <span className="text-muted-foreground">{t('maintenance.tests.next')} </span>
          {data.settings.enabled && data.nextTestAt !== null
            ? dateTime(data.nextTestAt)
            : t('maintenance.tests.disabled')}
        </p>
        {needsAttention && (
          <p role="alert" className="bg-danger-soft text-danger rounded-xl px-3 py-2 text-sm">
            {t('maintenance.tests.lastFailed')}
          </p>
        )}
        <MaintenanceError error={start.error ?? cancel.error} />
        <SettingsForm jobId={jobId} data={data} isAdmin={isAdmin} />
      </section>

      <section
        className="bg-card rounded-card shadow-card flex flex-col gap-3 p-[22px]"
        aria-label={t('maintenance.tests.history')}
      >
        <h2 className="text-base font-semibold">{t('maintenance.tests.history')}</h2>
        {data.tests.length === 0 ? (
          <p className="text-muted-foreground text-sm">{t('maintenance.tests.empty')}</p>
        ) : (
          <ul className="flex flex-col gap-3">
            {data.tests.map((test) => (
              <TestRow key={test.id} test={test} />
            ))}
          </ul>
        )}
      </section>
    </div>
  )
}

function SettingsForm({ jobId, data, isAdmin }: { jobId: string; data: JobRestoreTests; isAdmin: boolean }) {
  const { t } = useTranslation()
  const ids = { enabled: useId(), interval: useId(), sample: useId() }
  const save = useSaveRestoreTestSettings(jobId)
  const [enabled, setEnabled] = useState(data.settings.enabled)
  const [interval, setIntervalDays] = useState(String(data.settings.intervalDays))
  const [sample, setSample] = useState(String(data.settings.sampleSize))
  const [submitted, setSubmitted] = useState(false)
  const issues = { interval: !inRange(interval, 1, 90), sample: !inRange(sample, 1, 100) }

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (issues.interval || issues.sample) return
    save.mutate({ enabled, intervalDays: Number(interval), sampleSize: Number(sample) })
  }

  return (
    <form
      onSubmit={onSubmit}
      noValidate
      className="flex flex-col gap-3"
      aria-label={t('maintenance.tests.settings')}
    >
      <label htmlFor={ids.enabled} className="flex items-center gap-2 text-sm">
        <input
          id={ids.enabled}
          type="checkbox"
          checked={enabled}
          disabled={!isAdmin}
          onChange={(event) => {
            setEnabled(event.target.checked)
          }}
        />
        {t('maintenance.tests.enabled')}
      </label>
      <div className="grid gap-3 sm:grid-cols-2">
        <div>
          <Field
            id={ids.interval}
            label={t('maintenance.tests.interval')}
            type="number"
            min={1}
            max={90}
            value={interval}
            disabled={!isAdmin || !enabled}
            aria-invalid={submitted && issues.interval}
            onChange={(event) => {
              setIntervalDays(event.target.value)
            }}
          />
          {submitted && issues.interval && (
            <p role="alert" className="text-danger mt-1 text-xs">
              {t('maintenance.tests.intervalInvalid')}
            </p>
          )}
        </div>
        <div>
          <Field
            id={ids.sample}
            label={t('maintenance.tests.sample')}
            type="number"
            min={1}
            max={100}
            value={sample}
            disabled={!isAdmin || !enabled}
            aria-invalid={submitted && issues.sample}
            onChange={(event) => {
              setSample(event.target.value)
            }}
          />
          <p className="text-muted-foreground mt-1 text-xs">{t('maintenance.tests.sampleHelp')}</p>
          {submitted && issues.sample && (
            <p role="alert" className="text-danger mt-1 text-xs">
              {t('maintenance.tests.sampleInvalid')}
            </p>
          )}
        </div>
      </div>
      {isAdmin && (
        <div className="flex flex-wrap items-center gap-3">
          <button type="submit" className={secondaryButtonClass} disabled={save.isPending}>
            {t('maintenance.tests.save')}
          </button>
          {save.isSuccess && <FormMessage tone="info">{t('maintenance.tests.saved')}</FormMessage>}
        </div>
      )}
      <MaintenanceError error={save.error} />
    </form>
  )
}

const resultOk: Record<RestoreTestFileResult, boolean> = {
  Identical: true,
  Verified: true,
  Different: false,
  Missing: false,
}

function TestRow({ test }: { test: RestoreTest }) {
  const { t } = useTranslation()
  const dateTime = useDateTime()
  const bytes = useFormatBytes()
  const [open, setOpen] = useState(false)
  const done = test.status === 'Succeeded'
  return (
    <li
      data-testid="restore-test"
      className="border-border flex flex-col gap-2 border-b pb-3 last:border-b-0 last:pb-0"
    >
      <div className="flex flex-wrap items-center gap-2">
        <OperationBadge status={test.status} />
        {done && test.passed !== null && (
          <span
            data-testid="test-verdict"
            className={`text-xs font-semibold ${test.passed ? 'text-success' : 'text-danger'}`}
          >
            {t(test.passed ? 'maintenance.tests.passed' : 'maintenance.tests.notPassed')}
          </span>
        )}
        <span className="text-sm">{dateTime(test.finishedAt ?? test.requestedAt)}</span>
        <span className="text-muted-foreground text-xs">
          {t(`integrity.trigger.${test.trigger}`)}
          {test.durationMs !== null && ` · ${formatDuration(test.durationMs)}`}
        </span>
        {done && (
          <a
            className={`${secondaryButtonClass} ml-auto inline-flex items-center gap-1.5 px-3 py-1.5 text-xs`}
            href={restoreTestReportUrl(test.id)}
            download
          >
            <Download aria-hidden className="size-3.5" />
            {t('maintenance.tests.report')}
          </a>
        )}
      </div>
      {test.status === 'Failed' && test.message !== null && (
        <p className="text-danger text-xs break-all">{test.message}</p>
      )}
      {done && (
        <p className="text-muted-foreground text-xs">
          {t('maintenance.tests.summary', { files: test.files.length, candidates: test.candidateFiles ?? 0 })}
          {test.snapshotId !== null && <span className="font-mono"> · {test.snapshotId.slice(0, 8)}</span>}
        </p>
      )}
      {test.temporaryFilesLeft && (
        <p role="alert" className="text-danger text-xs font-semibold">
          {t('maintenance.tests.leftovers')}
        </p>
      )}
      {done && test.files.length > 0 && (
        <>
          <button
            type="button"
            aria-expanded={open}
            className="text-muted-foreground hover:text-foreground w-fit text-xs font-semibold"
            onClick={() => {
              setOpen((value) => !value)
            }}
          >
            {t(open ? 'maintenance.tests.hideFiles' : 'maintenance.tests.showFiles', {
              count: test.files.length,
            })}
          </button>
          {open && (
            <ul className="flex flex-col gap-1" aria-label={t('maintenance.tests.filesLabel')}>
              {test.files.map((file) => (
                <li
                  key={`${file.snapshotId}:${file.path}`}
                  className="flex flex-wrap items-center gap-2 text-xs"
                >
                  {resultOk[file.result] ? (
                    <span className="bg-success-soft text-success rounded-pill px-2 py-0.5 font-semibold">
                      {t(`maintenance.tests.result.${file.result}`)}
                    </span>
                  ) : (
                    <span className="bg-danger-soft text-danger rounded-pill px-2 py-0.5 font-semibold">
                      {t(`maintenance.tests.result.${file.result}`)}
                    </span>
                  )}
                  <span className="font-mono break-all">{file.path}</span>
                  <span className="text-muted-foreground font-mono">{bytes(file.size)}</span>
                </li>
              ))}
            </ul>
          )}
        </>
      )}
    </li>
  )
}
