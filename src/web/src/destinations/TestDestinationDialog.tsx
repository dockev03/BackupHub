import { CheckCircle2, Loader2, XCircle } from 'lucide-react'
import { useId, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Dialog } from '@/components/ui/dialog'
import { controlClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { useAgents } from '@/agents/agentsApi'
import { useFormatters } from '@/lib/format'
import { toTestOutcome, useTestDestination, type Destination, type TestOutcome } from './destinationsApi'

/**
 * Runs `rclone lsd` on the destination from an online agent (the server never sees the data nor the secrets: the agent
 * fetches them itself). The answer is explained from the stable `code` of the API, never from its English title.
 */
export function TestDestinationDialog({
  destination,
  onClose,
}: {
  destination: Destination
  onClose: () => void
}) {
  const { t } = useTranslation()
  const agents = useAgents({ status: 'online' })
  const test = useTestDestination()
  const selectId = useId()
  const [chosen, setChosen] = useState('')
  const online = agents.data ?? []
  // Until one is chosen, the first online agent is the default.
  const agentId = online.some((agent) => agent.id === chosen) ? chosen : (online[0]?.id ?? '')
  const outcome = toTestOutcome(test.data, test.error)

  let picker
  if (agents.isPending) {
    picker = <p role="status">{t('destinations.loading')}</p>
  } else if (agents.isError) {
    picker = (
      <p role="alert" className="text-danger text-sm">
        {t('destinations.test.agentsFailed')}
      </p>
    )
  } else if (online.length === 0) {
    picker = <p className="text-muted-foreground text-sm">{t('destinations.test.noAgent')}</p>
  } else {
    picker = (
      <div className="flex flex-col gap-1.5">
        <label htmlFor={selectId} className="text-sm font-medium">
          {t('destinations.test.agent')}
        </label>
        <select
          id={selectId}
          className={controlClass}
          value={agentId}
          disabled={test.isPending}
          onChange={(event) => {
            setChosen(event.target.value)
            test.reset()
          }}
        >
          {online.map((agent) => (
            <option key={agent.id} value={agent.id}>
              {agent.name}
            </option>
          ))}
        </select>
      </div>
    )
  }

  return (
    <Dialog
      title={t('destinations.test.title', { name: destination.name })}
      onClose={onClose}
      busy={test.isPending}
    >
      <div className="flex flex-col gap-4">
        <p className="text-sm">{t('destinations.test.help')}</p>
        {picker}
        {test.isPending && (
          <p role="status" className="text-muted-foreground flex items-center gap-2 text-sm">
            <Loader2 aria-hidden className="size-4 animate-spin" />
            {t('destinations.test.running')}
          </p>
        )}
        {outcome !== undefined && <TestResult outcome={outcome} />}
        <div className="flex flex-wrap gap-2">
          <button
            type="button"
            className={primaryButtonClass}
            disabled={test.isPending || agentId === ''}
            onClick={() => {
              test.mutate({ id: destination.id, agentId })
            }}
          >
            {t(outcome === undefined ? 'destinations.test.run' : 'destinations.test.again')}
          </button>
          <button type="button" className={secondaryButtonClass} disabled={test.isPending} onClick={onClose}>
            {t('destinations.close')}
          </button>
        </div>
      </div>
    </Dialog>
  )
}

function TestResult({ outcome }: { outcome: TestOutcome }) {
  const { t } = useTranslation()
  const { number } = useFormatters()
  const seconds = (ms: number) => t('destinations.test.seconds', { value: number(ms / 1000, 1) })

  if (outcome.kind === 'success') {
    return (
      <div
        role="status"
        data-testid="test-result"
        data-code="ok"
        className="bg-success-soft text-success flex items-start gap-2.5 rounded-xl p-3 text-sm"
      >
        <CheckCircle2 aria-hidden className="mt-0.5 size-4 shrink-0" />
        <div>
          <b className="block font-semibold">{t('destinations.test.result.ok')}</b>
          <span className="text-xs">
            {t('destinations.test.duration', { duration: seconds(outcome.durationMs) })}
          </span>
        </div>
      </div>
    )
  }

  const code = outcome.kind === 'destination_error' ? 'destination_error' : outcome.code
  const detail = outcome.message
  return (
    <div
      role="alert"
      data-testid="test-result"
      data-code={code}
      className="bg-danger-soft text-danger flex items-start gap-2.5 rounded-xl p-3 text-sm"
    >
      <XCircle aria-hidden className="mt-0.5 size-4 shrink-0" />
      <div className="min-w-0">
        <b className="block font-semibold">{t(`destinations.test.result.${code}`)}</b>
        {outcome.kind === 'destination_error' && (
          <span className="text-xs">
            {t('destinations.test.duration', { duration: seconds(outcome.durationMs) })}
          </span>
        )}
        {/* What rclone (or the agent) printed: already masked by the agent, shown as data, not as a translation. */}
        {detail !== null && (
          <code data-testid="test-detail" className="mt-1.5 block font-mono text-xs break-words">
            {detail}
          </code>
        )}
      </div>
    </div>
  )
}
