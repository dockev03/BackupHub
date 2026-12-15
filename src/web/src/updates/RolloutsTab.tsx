import { ChevronDown, ChevronUp, Rocket } from 'lucide-react'
import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { secondaryButtonClass, dangerButtonClass, primaryButtonClass } from '@/agents/controls'
import { Card } from '@/components/ui/card'
import { Dialog } from '@/components/ui/dialog'
import { formatRelative } from '@/lib/relativeTime'
import { FormMessage } from '@/pages/auth/fields'
import { RolloutDialog } from './RolloutDialog'
import { RolloutBar, RolloutStatusBadge, TargetBadge } from './UpdateBadges'
import { useReasonLabel } from './useReasonLabel'
import {
  updateErrorKey,
  useCancelRollout,
  useRollout,
  useRollouts,
  type Rollout,
  type RolloutTarget,
} from './updatesApi'

/** Skips decided before any wave: the agent could never take the package. */
const creationSkips = new Set(['package_wrong_platform', 'agent_revoked'])

/** Deployments: one card per rollout (progress by outcome), the waves and agents on demand, cancel while it runs. */
export function RolloutsTab({ canEdit }: { canEdit: boolean }) {
  const { t } = useTranslation()
  const rollouts = useRollouts()
  const [creating, setCreating] = useState(false)
  const [opened, setOpened] = useState<string | null>(null)

  let body
  if (rollouts.isPending) {
    body = <p role="status">{t('updates.loading')}</p>
  } else if (rollouts.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('updates.loadError')}
      </p>
    )
  } else if (rollouts.data.length === 0) {
    body = (
      <Card className="flex flex-col items-start gap-3">
        <Rocket aria-hidden className="text-muted-foreground size-6" />
        <p className="text-muted-foreground text-sm">{t('updates.rollout.empty')}</p>
      </Card>
    )
  } else {
    body = (
      <ul className="flex flex-col gap-3">
        {rollouts.data.map((rollout) => (
          <RolloutCard
            key={rollout.id}
            rollout={rollout}
            canEdit={canEdit}
            open={opened === rollout.id}
            toggle={() => {
              setOpened((current) => (current === rollout.id ? null : rollout.id))
            }}
          />
        ))}
      </ul>
    )
  }

  return (
    <div className="flex flex-col gap-4">
      {canEdit && (
        <div>
          <button
            type="button"
            className={`${primaryButtonClass} inline-flex items-center gap-2`}
            onClick={() => {
              setCreating(true)
            }}
          >
            <Rocket aria-hidden className="size-4" />
            {t('updates.rollout.new')}
          </button>
        </div>
      )}
      {body}
      {creating && (
        <RolloutDialog
          onClose={() => {
            setCreating(false)
          }}
          onCreated={(rollout) => {
            setCreating(false)
            setOpened(rollout.id)
          }}
        />
      )}
    </div>
  )
}

function RolloutCard({
  rollout,
  canEdit,
  open,
  toggle,
}: {
  rollout: Rollout
  canEdit: boolean
  open: boolean
  toggle: () => void
}) {
  const { t, i18n } = useTranslation()
  const reason = useReasonLabel()
  const [cancelling, setCancelling] = useState(false)
  const c = rollout.counters
  const headingId = `rollout-${rollout.id}`

  return (
    <li>
      <Card aria-labelledby={headingId} data-testid="rollout-card" className="flex flex-col gap-3">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <div className="flex flex-wrap items-center gap-3">
            <h3 id={headingId} className="text-base font-semibold">
              {t('updates.rollout.heading', { version: rollout.version })}
            </h3>
            <RolloutStatusBadge status={rollout.status} />
            {rollout.reason !== null && rollout.status === 'halted' && (
              <span className="text-muted-foreground text-xs">{reason(rollout.reason)}</span>
            )}
          </div>
          <span className="text-muted-foreground text-xs">
            {formatRelative(new Date(rollout.requestedAt), new Date(), i18n.language)}
          </span>
        </div>
        <RolloutBar counters={c} />
        <p className="text-muted-foreground text-sm">
          {t('updates.rollout.summary', {
            succeeded: c.succeeded,
            failed: c.failed,
            inProgress: c.inProgress,
            waiting: c.waiting,
            skipped: c.skipped,
          })}
        </p>
        <p className="text-muted-foreground text-xs">
          {t('updates.rollout.settings', {
            waves: rollout.waveCount,
            size: rollout.waveSize,
            pilot: rollout.pilotFirst ? t('updates.rollout.yes') : t('updates.rollout.no'),
            halt: rollout.haltOnFailure ? t('updates.rollout.yes') : t('updates.rollout.no'),
          })}
        </p>
        <div className="flex flex-wrap gap-2">
          <button
            type="button"
            className="rounded-pill hover:bg-surface-2 text-foreground inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold"
            aria-expanded={open}
            onClick={toggle}
          >
            {open ? (
              <ChevronUp aria-hidden className="size-3.5" />
            ) : (
              <ChevronDown aria-hidden className="size-3.5" />
            )}
            {open ? t('updates.rollout.hide') : t('updates.rollout.details')}
          </button>
          {canEdit && rollout.status === 'running' && (
            <button
              type="button"
              className="rounded-pill hover:bg-surface-2 text-danger inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold"
              onClick={() => {
                setCancelling(true)
              }}
            >
              {t('updates.rollout.cancel')}
            </button>
          )}
        </div>
        {open && <RolloutDetail id={rollout.id} />}
      </Card>
      {cancelling && (
        <CancelDialog
          rollout={rollout}
          onClose={() => {
            setCancelling(false)
          }}
        />
      )}
    </li>
  )
}

/** The waves and their agents: the pilot first, then the rest; agents that never went are listed apart. */
function RolloutDetail({ id }: { id: string }) {
  const { t } = useTranslation()
  const reason = useReasonLabel()
  const detail = useRollout(id)

  if (detail.isPending) return <p role="status">{t('updates.loading')}</p>
  if (detail.isError) {
    return (
      <p role="alert" className="text-danger text-sm">
        {t('updates.loadError')}
      </p>
    )
  }
  const targets = detail.data.targets ?? []
  const ignored = targets.filter(
    (x) => x.state === 'skipped' && x.updateId === null && creationSkips.has(x.skipReason ?? ''),
  )
  const inWaves = targets.filter((x) => !ignored.includes(x))
  const waves = [...new Set(inWaves.map((x) => x.wave))].sort((a, b) => a - b)

  const row = (target: RolloutTarget) => (
    <li key={target.agentId} className="flex flex-wrap items-center justify-between gap-2 py-1.5 text-sm">
      <span className="font-medium">{target.agentName}</span>
      <span className="flex flex-wrap items-center gap-2">
        {(target.updateReason ?? target.skipReason) !== null && (
          <span className="text-muted-foreground text-xs">
            {reason(target.updateReason ?? target.skipReason ?? '')}
          </span>
        )}
        <TargetBadge target={target} />
      </span>
    </li>
  )

  return (
    <div className="flex flex-col gap-3 border-t pt-3" data-testid="rollout-detail">
      {waves.map((wave, index) => (
        <section key={wave} aria-label={t('updates.rollout.wave', { n: index + 1 })}>
          <h4 className="text-muted-foreground text-xs font-semibold">
            {t('updates.rollout.wave', { n: index + 1 })}
            {wave === 0 && detail.data.pilotFirst && detail.data.waveCount > 1
              ? ` · ${t('updates.rollout.pilot')}`
              : ''}
          </h4>
          <ul className="divide-y">{inWaves.filter((x) => x.wave === wave).map(row)}</ul>
        </section>
      ))}
      {ignored.length > 0 && (
        <section aria-label={t('updates.rollout.ignored')}>
          <h4 className="text-muted-foreground text-xs font-semibold">{t('updates.rollout.ignored')}</h4>
          <ul className="divide-y">{ignored.map(row)}</ul>
        </section>
      )}
    </div>
  )
}

function CancelDialog({ rollout, onClose }: { rollout: Rollout; onClose: () => void }) {
  const { t } = useTranslation()
  const cancel = useCancelRollout()
  return (
    <Dialog
      title={t('updates.rollout.cancelTitle', { version: rollout.version })}
      onClose={onClose}
      busy={cancel.isPending}
    >
      <div className="flex flex-col gap-4">
        <p className="text-sm">{t('updates.rollout.cancelText')}</p>
        {cancel.isError && <FormMessage tone="error">{t(updateErrorKey(cancel.error))}</FormMessage>}
        <div className="flex flex-wrap gap-2">
          <button
            type="button"
            className={dangerButtonClass}
            disabled={cancel.isPending}
            onClick={() => {
              cancel.mutate(rollout.id, { onSuccess: onClose })
            }}
          >
            {t('updates.rollout.cancelConfirm')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={cancel.isPending}
            onClick={onClose}
          >
            {t('updates.rollout.keep')}
          </button>
        </div>
      </div>
    </Dialog>
  )
}
