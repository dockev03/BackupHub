import type { TFunction } from 'i18next'
import { TriangleAlert, Upload } from 'lucide-react'
import { useId, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useAgents } from '@/agents/agentsApi'
import { dangerButtonClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Card, CardHeader } from '@/components/ui/card'
import { cn } from '@/lib/utils'
import { codeOf, isCodeComplete } from '@/lib/totpCode'
import { ReauthCodeField } from '@/components/ReauthCodeField'
import { Field, FormMessage, inputClass } from '@/pages/auth/fields'
import {
  configurationErrorKey,
  configurationLimits,
  previewOf,
  readAsBase64,
  useImportConfiguration,
  usePreviewImport,
  type ImportAction,
  type ImportFields,
  type ImportMode,
  type ImportPreview,
} from './configurationApi'
import { passphraseIssue } from './passphrase'

const actionStyle: Record<ImportAction, string> = {
  Add: 'bg-success-soft text-success',
  Update: 'bg-accent-soft text-foreground',
  Unchanged: 'bg-surface-2 text-muted-foreground',
  Delete: 'bg-danger-soft text-danger',
  Skip: 'bg-surface-2 text-warning',
  Conflict: 'bg-danger-soft text-danger',
}

const knownKinds = [
  'agent',
  'label',
  'destination',
  'repository',
  'databaseInstance',
  'job',
  'jobTemplate',
  'channel',
  'rule',
  'messageTemplate',
  'notificationSettings',
  'email',
  'alertThresholds',
  'brand',
  'brandAsset',
] as const

const knownReasons = [
  'agent_unresolved',
  'agent_map_invalid',
  'agent_mapped_twice',
  'repository_missing',
  'repository_path_differs',
  'repository_password_differs',
  'instance_skipped',
  'job_skipped',
  'job_destination_differs',
  'kind_differs',
  'channel_type_differs',
  'channel_skipped',
  'filter_unresolved',
  'secret_missing',
  'destination_missing',
] as const

const actionOrder: readonly ImportAction[] = ['Conflict', 'Add', 'Update', 'Delete', 'Skip', 'Unchanged']

const importModes = ['merge', 'replace'] as const

type Step = 'form' | 'preview' | 'done'

/**
 * Administration > Configuration, import (F45) in three steps: the file with its passphrase and the mode, the preview of
 * what it would change (agents matched, entries added, changed, deleted, skipped, conflicts), then the confirmation with
 * a TOTP code. Nothing is written before the last step; a preview that went stale is shown again, never applied.
 */
export function ImportCard() {
  const { t } = useTranslation()
  const ids = { file: useId(), pass: useId() }
  const agents = useAgents({})
  const preview = usePreviewImport()
  const apply = useImportConfiguration()
  const [step, setStep] = useState<Step>('form')
  const [file, setFile] = useState<{ name: string; base64: string } | null>(null)
  const [fileError, setFileError] = useState<'tooLarge' | 'unreadable' | null>(null)
  const [passphrase, setPassphrase] = useState('')
  const [mode, setMode] = useState<ImportMode>('merge')
  const [agentMap, setAgentMap] = useState<Record<string, string>>({})
  const [current, setCurrent] = useState<ImportPreview | null>(null)
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const [showUnchanged, setShowUnchanged] = useState(false)
  const [confirmed, setConfirmed] = useState(false)

  const request = (): ImportFields | null =>
    file === null ? null : { file: file.base64, passphrase, mode, agentMap }

  async function choose(selected: File | undefined) {
    setFile(null)
    setFileError(null)
    if (selected === undefined) return
    if (selected.size > configurationLimits.fileBytes) {
      setFileError('tooLarge')
      return
    }
    try {
      setFile({ name: selected.name, base64: await readAsBase64(selected) })
    } catch {
      setFileError('unreadable')
    }
  }

  function analyse() {
    setSubmitted(true)
    const fields = request()
    if (fields === null || passphraseIssue(passphrase) !== null) return
    preview.mutate(fields, {
      onSuccess: (result) => {
        setCurrent(result)
        setCode('')
        setConfirmed(false)
        setSubmitted(false)
        setStep('preview')
      },
    })
  }

  function confirm() {
    setSubmitted(true)
    const fields = request()
    if (fields === null || current === null || !current.canApply || !isCodeComplete(code)) return
    if (mode === 'replace' && !confirmed) return
    apply.mutate(
      { ...fields, code: codeOf(code), fingerprint: current.fingerprint },
      {
        onSuccess: (result) => {
          setCurrent(result)
          setPassphrase('')
          setCode('')
          setFile(null)
          setStep('done')
        },
        onError: (error) => {
          setCode('')
          const again = previewOf(error)
          if (again !== null) setCurrent(again)
        },
      },
    )
  }

  function restart() {
    setStep('form')
    setCurrent(null)
    setAgentMap({})
    setSubmitted(false)
    preview.reset()
    apply.reset()
  }

  const previewFailure = preview.isError ? configurationErrorKey(preview.error) : null
  const applyFailure = apply.isError ? configurationErrorKey(apply.error) : null

  if (step === 'done' && current !== null) {
    return (
      <Card data-testid="import-done">
        <CardHeader title={t('configuration.import.title')} />
        <div className="flex flex-col gap-4">
          <FormMessage tone="info">{t('configuration.import.done')}</FormMessage>
          <Counts preview={current} />
        </div>
        <div className="mt-4">
          <button type="button" className={secondaryButtonClass} onClick={restart}>
            {t('configuration.import.again')}
          </button>
        </div>
      </Card>
    )
  }

  if (step === 'preview' && current !== null) {
    const shownItems = current.items
      .filter((item) => showUnchanged || item.action !== 'Unchanged')
      .toSorted((a, b) => actionOrder.indexOf(a.action) - actionOrder.indexOf(b.action))
    const activeAgents = (agents.data ?? []).filter((a) => a.presence !== 'Revoked')
    const unresolved = current.agents.filter((a) => a.match === 'Unresolved')
    const codeMissing = !isCodeComplete(code)
    return (
      <Card data-testid="import-preview">
        <CardHeader title={t('configuration.import.previewTitle')} />
        <div className="flex flex-col gap-5">
          <p className="text-muted-foreground text-sm">
            {t('configuration.import.previewIntro', {
              date: new Date(current.exportedAt).toLocaleString(),
              mode: t(`configuration.import.mode.${mode}`),
              secrets: t(
                current.includesSecrets
                  ? 'configuration.import.withSecrets'
                  : 'configuration.import.withoutSecrets',
              ),
            })}
          </p>
          <Counts preview={current} />

          {current.agents.length > 0 && (
            <section className="flex flex-col gap-2" aria-label={t('configuration.import.agentsTitle')}>
              <h4 className="text-sm font-semibold">{t('configuration.import.agentsTitle')}</h4>
              <p className="text-muted-foreground text-xs">{t('configuration.import.agentsHelp')}</p>
              <ul className="flex flex-col gap-2">
                {current.agents.map((agent) => (
                  <li
                    key={agent.sourceId}
                    data-testid="agent-resolution"
                    className="bg-surface-2 grid items-center gap-2 rounded-2xl px-3 py-2 text-sm sm:grid-cols-[1fr_auto_1fr]"
                  >
                    <span>
                      <span className="font-medium">{agent.name}</span>
                      <span className="text-muted-foreground font-mono text-xs"> {agent.hostname}</span>
                    </span>
                    <span className="text-muted-foreground text-xs">
                      {t(`configuration.import.match.${agent.match}`)}
                    </span>
                    <select
                      aria-label={t('configuration.import.mapAgent', { name: agent.name })}
                      className={inputClass}
                      value={agentMap[agent.sourceId] ?? ''}
                      onChange={(event) => {
                        const value = event.target.value
                        setAgentMap((map) => {
                          const others = Object.entries(map).filter(([source]) => source !== agent.sourceId)
                          return Object.fromEntries(
                            value === '' ? others : [...others, [agent.sourceId, value]],
                          )
                        })
                      }}
                    >
                      <option value="">{t('configuration.import.automatic')}</option>
                      {[...activeAgents]
                        .toSorted(
                          (a, b) =>
                            Number(agent.candidates.includes(b.id)) - Number(agent.candidates.includes(a.id)),
                        )
                        .map((target) => (
                          <option key={target.id} value={target.id}>
                            {target.name}
                            {agent.candidates.includes(target.id)
                              ? ` · ${t('configuration.import.candidate')}`
                              : ''}
                          </option>
                        ))}
                    </select>
                  </li>
                ))}
              </ul>
              <div className="flex flex-wrap items-center gap-3">
                <button
                  type="button"
                  className={secondaryButtonClass}
                  disabled={preview.isPending}
                  onClick={() => {
                    const fields = request()
                    if (fields !== null) {
                      preview.mutate(fields, {
                        onSuccess: (result) => {
                          setCurrent(result)
                        },
                      })
                    }
                  }}
                >
                  {t('configuration.import.recompute')}
                </button>
                {unresolved.length > 0 && (
                  <span className="text-warning text-xs">
                    {t('configuration.import.unresolved', { count: unresolved.length })}
                  </span>
                )}
              </div>
            </section>
          )}

          <section className="flex flex-col gap-2" aria-label={t('configuration.import.itemsTitle')}>
            <div className="flex flex-wrap items-center justify-between gap-2">
              <h4 className="text-sm font-semibold">{t('configuration.import.itemsTitle')}</h4>
              <label className="flex items-center gap-2 text-xs">
                <input
                  type="checkbox"
                  checked={showUnchanged}
                  onChange={(event) => {
                    setShowUnchanged(event.target.checked)
                  }}
                />
                {t('configuration.import.showUnchanged', { count: current.counts.unchanged })}
              </label>
            </div>
            {shownItems.length === 0 ? (
              <p className="text-muted-foreground text-sm">{t('configuration.import.noChange')}</p>
            ) : (
              <div className="overflow-x-auto">
                <table className="w-full text-left text-sm" data-testid="import-items">
                  <thead className="text-muted-foreground text-xs">
                    <tr>
                      <th className="py-1 pr-3 font-medium">{t('configuration.import.columns.action')}</th>
                      <th className="py-1 pr-3 font-medium">{t('configuration.import.columns.kind')}</th>
                      <th className="py-1 pr-3 font-medium">{t('configuration.import.columns.name')}</th>
                      <th className="py-1 font-medium">{t('configuration.import.columns.detail')}</th>
                    </tr>
                  </thead>
                  <tbody>
                    {shownItems.map((item, index) => (
                      <tr
                        key={`${item.kind}-${item.key}-${String(index)}`}
                        className="hover:bg-surface-2 border-t"
                      >
                        <td className="py-1.5 pr-3">
                          <span
                            data-action={item.action}
                            className={cn(
                              'rounded-pill px-2.5 py-0.5 text-xs font-semibold',
                              actionStyle[item.action],
                            )}
                          >
                            {t(`configuration.import.actions.${item.action}`)}
                          </span>
                        </td>
                        <td className="py-1.5 pr-3 text-xs">{kindLabel(t, item.kind)}</td>
                        <td className="py-1.5 pr-3 font-mono text-xs break-all">{item.key}</td>
                        <td className="py-1.5 text-xs">
                          {item.fields.length > 0 && (
                            <span className="font-mono">
                              {item.fields
                                .map((field) =>
                                  field === 'secret' ? t('configuration.import.secretField') : field,
                                )
                                .join(', ')}
                            </span>
                          )}
                          {item.reason !== null && (
                            <span className="text-muted-foreground block">{reasonLabel(t, item.reason)}</span>
                          )}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </section>

          {!current.canApply && (
            <FormMessage tone="error">
              {t('configuration.import.blocked', { count: current.counts.conflicts })}
            </FormMessage>
          )}
          {mode === 'replace' && (
            <div
              className="bg-danger-soft text-danger rounded-xl px-3 py-2 text-sm"
              data-testid="replace-warning"
            >
              <p className="flex items-start gap-2 font-semibold">
                <TriangleAlert aria-hidden className="mt-0.5 size-4 shrink-0" />
                {t('configuration.import.replaceWarning', { count: current.counts.deleted })}
              </p>
              <label className="mt-2 flex items-center gap-2 text-sm font-medium">
                <input
                  type="checkbox"
                  checked={confirmed}
                  onChange={(event) => {
                    setConfirmed(event.target.checked)
                  }}
                />
                {t('configuration.import.replaceConfirm')}
              </label>
              {submitted && !confirmed && (
                <p role="alert" className="mt-1 text-xs">
                  {t('configuration.import.replaceRequired')}
                </p>
              )}
            </div>
          )}
          <ReauthCodeField
            value={code}
            onChange={setCode}
            invalid={submitted && codeMissing}
            help={t('configuration.import.codeHelp')}
          />
          {applyFailure !== null && (
            <FormMessage tone="error">{t(`configuration.errors.${applyFailure}`)}</FormMessage>
          )}
          {previewFailure !== null && (
            <FormMessage tone="error">{t(`configuration.errors.${previewFailure}`)}</FormMessage>
          )}
          <div className="flex flex-wrap gap-2">
            <button
              type="button"
              className={mode === 'replace' ? dangerButtonClass : primaryButtonClass}
              disabled={apply.isPending || !current.canApply}
              onClick={confirm}
            >
              {t(apply.isPending ? 'configuration.import.applying' : 'configuration.import.apply')}
            </button>
            <button
              type="button"
              className={secondaryButtonClass}
              disabled={apply.isPending}
              onClick={restart}
            >
              {t('configuration.import.back')}
            </button>
          </div>
        </div>
      </Card>
    )
  }

  return (
    <Card>
      <CardHeader title={t('configuration.import.title')} />
      <p className="text-muted-foreground mb-4 text-sm">{t('configuration.import.intro')}</p>
      <form
        noValidate
        className="flex flex-col gap-4"
        onSubmit={(event) => {
          event.preventDefault()
          analyse()
        }}
      >
        <div className="flex flex-col gap-1.5">
          <label htmlFor={ids.file} className="text-sm font-medium">
            {t('configuration.import.file')}
          </label>
          <input
            id={ids.file}
            type="file"
            accept=".bhcfg,application/octet-stream"
            className={inputClass}
            aria-invalid={submitted && file === null}
            onChange={(event) => {
              void choose(event.target.files?.[0])
            }}
          />
          {fileError !== null && (
            <p role="alert" className="text-danger text-xs">
              {t(`configuration.import.fileErrors.${fileError}`)}
            </p>
          )}
          {submitted && file === null && fileError === null && (
            <p role="alert" className="text-danger text-xs">
              {t('configuration.import.fileRequired')}
            </p>
          )}
        </div>
        <Field
          id={ids.pass}
          label={t('configuration.passphrase.label')}
          type="password"
          autoComplete="off"
          value={passphrase}
          aria-invalid={submitted && passphraseIssue(passphrase) !== null}
          onChange={(event) => {
            setPassphrase(event.target.value)
          }}
        />
        {submitted && passphraseIssue(passphrase) !== null && (
          <p role="alert" className="text-danger -mt-2 text-xs">
            {t(`configuration.passphrase.issues.${passphraseIssue(passphrase) ?? 'short'}`, {
              min: configurationLimits.passphraseMin,
              max: configurationLimits.passphraseMax,
            })}
          </p>
        )}
        <fieldset className="flex flex-col gap-2">
          <legend className="mb-1 text-sm font-semibold">{t('configuration.import.modeTitle')}</legend>
          {importModes.map((value) => (
            <label key={value} className="flex items-start gap-2 text-sm">
              <input
                type="radio"
                name="import-mode"
                className="mt-1"
                checked={mode === value}
                onChange={() => {
                  setMode(value)
                }}
              />
              <span>
                <span className="font-medium">{t(`configuration.import.mode.${value}`)}</span>
                <span className="text-muted-foreground block text-xs">
                  {t(`configuration.import.modeHelp.${value}`)}
                </span>
              </span>
            </label>
          ))}
        </fieldset>
        {previewFailure !== null && (
          <FormMessage tone="error">{t(`configuration.errors.${previewFailure}`)}</FormMessage>
        )}
        <div>
          <button type="submit" className={primaryButtonClass} disabled={preview.isPending}>
            <Upload aria-hidden className="mr-1 inline size-4 align-text-bottom" />
            {t(preview.isPending ? 'configuration.import.analysing' : 'configuration.import.analyse')}
          </button>
        </div>
      </form>
    </Card>
  )
}

function Counts({ preview }: { preview: ImportPreview }) {
  const { t } = useTranslation()
  const entries = [
    ['added', preview.counts.added],
    ['updated', preview.counts.updated],
    ['deleted', preview.counts.deleted],
    ['skipped', preview.counts.skipped],
    ['conflicts', preview.counts.conflicts],
  ] as const
  return (
    <dl className="grid grid-cols-2 gap-3 sm:grid-cols-5" data-testid="import-counts">
      {entries.map(([key, value]) => (
        <div key={key} className="bg-surface-2 rounded-2xl px-3 py-2">
          <dt className="text-muted-foreground text-xs">{t(`configuration.import.counts.${key}`)}</dt>
          <dd data-testid={`count-${key}`} className="text-2xl font-semibold tabular-nums">
            {value}
          </dd>
        </div>
      ))}
    </dl>
  )
}

function kindLabel(t: TFunction, kind: string): string {
  const known = knownKinds.find((k) => k === kind)
  return known === undefined ? kind : t(`configuration.kinds.${known}`)
}

function reasonLabel(t: TFunction, reason: string): string {
  const known = knownReasons.find((r) => r === reason)
  return known === undefined ? reason : t(`configuration.reasons.${known}`)
}
