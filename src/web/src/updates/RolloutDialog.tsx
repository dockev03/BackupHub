import { useId, useMemo, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { useAgentLabels, useAgents } from '@/agents/agentsApi'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { codeOf, isCodeComplete } from '@/lib/totpCode'
import { ReauthCodeField } from '@/components/ReauthCodeField'
import { FormMessage, inputClass } from '@/pages/auth/fields'
import { updateErrorKey, useCreateRollout, useUpdatePackages, type Rollout } from './updatesApi'

type Target = 'agents' | 'group'

const targets: readonly Target[] = ['agents', 'group']

/** What the server accepts for the size of a wave. */
const waveSizeRange = { min: 1, max: 50 } as const

/**
 * Asks for an update by waves (F41): a package, agents or a group, how many agents per wave, whether the first wave is
 * a single pilot agent, whether a failure stops the rest, and the current TOTP code (asked once for the whole rollout).
 */
export function RolloutDialog({
  onClose,
  onCreated,
}: {
  onClose: () => void
  onCreated: (rollout: Rollout) => void
}) {
  const { t } = useTranslation()
  const ids = { pkg: useId(), group: useId(), size: useId(), target: useId() }
  const packages = useUpdatePackages()
  const agents = useAgents({})
  const groups = useAgentLabels('group')
  const create = useCreateRollout()
  const [packageId, setPackageId] = useState('')
  const [target, setTarget] = useState<Target>('agents')
  const [agentIds, setAgentIds] = useState<string[]>([])
  const [groupId, setGroupId] = useState('')
  const [waveSize, setWaveSize] = useState('5')
  const [pilotFirst, setPilotFirst] = useState(true)
  const [haltOnFailure, setHaltOnFailure] = useState(true)
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)

  const usable = useMemo(
    () => (agents.data ?? []).filter((agent) => agent.presence !== 'Revoked'),
    [agents.data],
  )
  const chosen = packages.data?.find((p) => p.id === packageId)
  const size = Number(waveSize)
  const sizeOk = Number.isInteger(size) && size >= waveSizeRange.min && size <= waveSizeRange.max
  const targetOk = target === 'agents' ? agentIds.length > 0 : groupId !== ''
  const valid = packageId !== '' && targetOk && sizeOk && isCodeComplete(code)
  const fieldErrors = create.error instanceof ApiError ? create.error.errors : {}
  const hasFieldErrors = Object.keys(fieldErrors).length > 0

  function submit() {
    setSubmitted(true)
    if (!valid) return
    create.mutate(
      {
        packageId,
        ...(target === 'agents' ? { agentIds } : { groupId }),
        waveSize: size,
        pilotFirst,
        haltOnFailure,
        code: codeOf(code),
      },
      {
        onSuccess: onCreated,
        // A refused code is never kept: the next one is typed again.
        onError: () => {
          setCode('')
        },
      },
    )
  }

  return (
    <Dialog title={t('updates.rollout.dialogTitle')} onClose={onClose} busy={create.isPending}>
      <form
        noValidate
        className="flex flex-col gap-5"
        onSubmit={(event) => {
          event.preventDefault()
          submit()
        }}
      >
        <div className="flex flex-col gap-1.5">
          <label htmlFor={ids.pkg} className="text-sm font-medium">
            {t('updates.rollout.package')}
          </label>
          <select
            id={ids.pkg}
            className={inputClass}
            value={packageId}
            aria-invalid={submitted && packageId === ''}
            onChange={(event) => {
              setPackageId(event.target.value)
            }}
          >
            <option value="">{t('updates.rollout.choose')}</option>
            {(packages.data ?? []).map((item) => (
              <option key={item.id} value={item.id}>
                {item.version} · {item.rid}
              </option>
            ))}
          </select>
          {packages.data?.length === 0 && (
            <p className="text-muted-foreground text-xs">{t('updates.rollout.noPackage')}</p>
          )}
          {submitted && packageId === '' && (
            <p role="alert" className="text-danger text-xs">
              {t('updates.rollout.errors.noPackage')}
            </p>
          )}
        </div>

        <fieldset className="flex flex-col gap-2">
          <legend className="mb-1 text-sm font-semibold">{t('updates.rollout.targetTitle')}</legend>
          <div role="radiogroup" aria-label={t('updates.rollout.targetTitle')} className="flex gap-4 text-sm">
            {targets.map((value) => (
              <label key={value} className="flex items-center gap-2">
                <input
                  type="radio"
                  name={`${ids.target}-target`}
                  checked={target === value}
                  onChange={() => {
                    setTarget(value)
                  }}
                />
                {t(`updates.rollout.target.${value}`)}
              </label>
            ))}
          </div>
          {target === 'agents' ? (
            <ul className="bg-surface-2 flex max-h-44 flex-col gap-1 overflow-y-auto rounded-2xl p-3">
              {usable.length === 0 && (
                <li className="text-muted-foreground text-xs">{t('updates.rollout.noAgents')}</li>
              )}
              {usable.map((agent) => (
                <li key={agent.id}>
                  <label className="flex flex-wrap items-center gap-2 text-sm">
                    <input
                      type="checkbox"
                      checked={agentIds.includes(agent.id)}
                      onChange={(event) => {
                        setAgentIds((current) =>
                          event.target.checked
                            ? [...current, agent.id]
                            : current.filter((id) => id !== agent.id),
                        )
                      }}
                    />
                    <span>{agent.name}</span>
                    <span className="text-muted-foreground font-mono text-xs">{agent.agentVersion}</span>
                    {chosen?.version === agent.agentVersion && (
                      <span className="text-muted-foreground text-xs">{t('updates.rollout.upToDate')}</span>
                    )}
                    {agent.presence === 'Offline' && (
                      <span className="text-muted-foreground text-xs">{t('updates.rollout.offline')}</span>
                    )}
                  </label>
                </li>
              ))}
            </ul>
          ) : (
            <div className="flex flex-col gap-1.5">
              <label htmlFor={ids.group} className="text-sm font-medium">
                {t('updates.rollout.group')}
              </label>
              <select
                id={ids.group}
                className={inputClass}
                value={groupId}
                onChange={(event) => {
                  setGroupId(event.target.value)
                }}
              >
                <option value="">{t('updates.rollout.choose')}</option>
                {(groups.data ?? []).map((group) => (
                  <option key={group.id} value={group.id}>
                    {group.name}
                  </option>
                ))}
              </select>
              <p className="text-muted-foreground text-xs">{t('updates.rollout.groupHelp')}</p>
            </div>
          )}
          {submitted && !targetOk && (
            <p role="alert" className="text-danger text-xs">
              {t(target === 'agents' ? 'updates.rollout.errors.noAgent' : 'updates.rollout.errors.noGroup')}
            </p>
          )}
        </fieldset>

        <fieldset className="flex flex-col gap-3">
          <legend className="mb-1 text-sm font-semibold">{t('updates.rollout.wavesTitle')}</legend>
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.size} className="text-sm font-medium">
              {t('updates.rollout.waveSize')}
            </label>
            <input
              id={ids.size}
              className={`${inputClass} max-w-32`}
              type="number"
              inputMode="numeric"
              min={waveSizeRange.min}
              max={waveSizeRange.max}
              value={waveSize}
              aria-invalid={submitted && !sizeOk}
              onChange={(event) => {
                setWaveSize(event.target.value)
              }}
            />
            {submitted && !sizeOk && (
              <p role="alert" className="text-danger text-xs">
                {t('updates.rollout.errors.waveSize', waveSizeRange)}
              </p>
            )}
          </div>
          <label className="flex items-start gap-2 text-sm">
            <input
              type="checkbox"
              className="mt-1"
              checked={pilotFirst}
              onChange={(event) => {
                setPilotFirst(event.target.checked)
              }}
            />
            <span>
              {t('updates.rollout.pilotFirst')}
              <span className="text-muted-foreground block text-xs">{t('updates.rollout.pilotHelp')}</span>
            </span>
          </label>
          <label className="flex items-start gap-2 text-sm">
            <input
              type="checkbox"
              className="mt-1"
              checked={haltOnFailure}
              onChange={(event) => {
                setHaltOnFailure(event.target.checked)
              }}
            />
            <span>
              {t('updates.rollout.haltOnFailure')}
              <span className="text-muted-foreground block text-xs">{t('updates.rollout.haltHelp')}</span>
            </span>
          </label>
        </fieldset>

        <ReauthCodeField
          value={code}
          onChange={setCode}
          invalid={submitted && !isCodeComplete(code)}
          help={t('updates.rollout.codeHelp')}
        />

        {create.isError && !hasFieldErrors && (
          <FormMessage tone="error">{t(updateErrorKey(create.error))}</FormMessage>
        )}
        {hasFieldErrors && (
          <FormMessage tone="error">{Object.values(fieldErrors).flat().join(' ')}</FormMessage>
        )}

        <div className="flex flex-wrap gap-2">
          <button type="submit" className={primaryButtonClass} disabled={create.isPending}>
            {t('updates.rollout.submit')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={create.isPending}
            onClick={onClose}
          >
            {t('updates.cancel')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}
