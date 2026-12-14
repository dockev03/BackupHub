import { Copy, TriangleAlert } from 'lucide-react'
import { useId, useMemo, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { useAgentLabels, useAgents } from '@/agents/agentsApi'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { useDestinations } from '@/destinations/destinationsApi'
import { FormMessage, inputClass } from '@/pages/auth/fields'
import { templateName } from './templateLabels'
import { useApplyTemplate, type ApplyFailure, type ApplyResult, type JobTemplate } from './templatesApi'

type Target = 'agents' | 'group'

const targets: readonly Target[] = ['agents', 'group']

const failureCodes = [
  'name_taken',
  'agent_revoked',
  'agent_not_found',
  'destination_not_connected',
  'source_outside_roots',
  'hook_unknown',
  'database_instance_unknown',
  'compose_project_unknown',
  'invalid',
] as const

/** The refusal of one agent: its stable code, or a generic text. */
function failureKey(code: string): (typeof failureCodes)[number] | 'refused' {
  return failureCodes.find((c) => c === code) ?? 'refused'
}

/** The 409 of an application refused: the agents that said no, and why. */
function refusalOf(error: unknown): ApplyFailure[] | null {
  if (!(error instanceof ApiError) || error.code !== 'template_apply_refused') return null
  const body = error.body as { failures?: ApplyFailure[] } | undefined
  return body?.failures ?? []
}

/**
 * Applies a template to agents or to a group (F40): one job per agent, all or nothing. The values of the parameters are
 * typed here (nothing is discovered on the agent). The passwords of the repositories the jobs create are shown once.
 */
export function ApplyTemplateDialog({ template, onClose }: { template: JobTemplate; onClose: () => void }) {
  const { t } = useTranslation()
  const prefix = useId()
  const agents = useAgents({})
  const groups = useAgentLabels('group')
  const destinations = useDestinations()
  const apply = useApplyTemplate()
  const [target, setTarget] = useState<Target>('agents')
  const [agentIds, setAgentIds] = useState<string[]>([])
  const [groupId, setGroupId] = useState('')
  const [destinationId, setDestinationId] = useState('')
  const [name, setName] = useState('')
  const [enabled, setEnabled] = useState(true)
  const [values, setValues] = useState<Record<string, string>>({})
  const [submitted, setSubmitted] = useState(false)
  const [result, setResult] = useState<ApplyResult | null>(null)

  const usableAgents = useMemo(
    () => (agents.data ?? []).filter((agent) => agent.presence !== 'Revoked'),
    [agents.data],
  )
  const connected = (destinations.data ?? []).filter((d) => d.status === 'Connected')
  const agentName = (id: string) => agents.data?.find((a) => a.id === id)?.name ?? id

  const missing = template.parameters.filter(
    (p) => p.defaultValue === null && (values[p.name] ?? '').trim() === '',
  )
  const targetOk = target === 'agents' ? agentIds.length > 0 : groupId !== ''
  const valid = targetOk && destinationId !== '' && missing.length === 0
  const refusals = refusalOf(apply.error)
  const fieldErrors = apply.error instanceof ApiError ? apply.error.errors : {}
  const generic = apply.isError && refusals === null && Object.keys(fieldErrors).length === 0

  function submit() {
    setSubmitted(true)
    if (!valid) return
    const given = Object.fromEntries(
      template.parameters.flatMap((p) => {
        const value = (values[p.name] ?? '').trim()
        return value === '' ? [] : [[p.name, value] as const]
      }),
    )
    apply.mutate(
      {
        id: template.id,
        ...(target === 'agents' ? { agentIds } : { groupId }),
        destinationId,
        ...(name.trim() === '' ? {} : { name: name.trim() }),
        enabled,
        values: given,
      },
      { onSuccess: setResult },
    )
  }

  if (result !== null) {
    return <ApplyResultView result={result} agentName={agentName} onClose={onClose} />
  }

  return (
    <Dialog
      title={t('templates.apply.title', { name: templateName(t, template) })}
      onClose={onClose}
      busy={apply.isPending}
    >
      <form
        noValidate
        className="flex flex-col gap-5"
        onSubmit={(event) => {
          event.preventDefault()
          submit()
        }}
      >
        <fieldset className="flex flex-col gap-2">
          <legend className="mb-1 text-sm font-semibold">{t('templates.apply.targetTitle')}</legend>
          <div role="radiogroup" aria-label={t('templates.apply.targetTitle')} className="flex gap-4 text-sm">
            {targets.map((value) => (
              <label key={value} className="flex items-center gap-2">
                <input
                  type="radio"
                  name={`${prefix}-target`}
                  checked={target === value}
                  onChange={() => {
                    setTarget(value)
                  }}
                />
                {t(`templates.apply.target.${value}`)}
              </label>
            ))}
          </div>
          {target === 'agents' ? (
            <ul className="bg-surface-2 flex max-h-44 flex-col gap-1 overflow-y-auto rounded-2xl p-3">
              {usableAgents.length === 0 && (
                <li className="text-muted-foreground text-xs">{t('templates.apply.noAgents')}</li>
              )}
              {usableAgents.map((agent) => (
                <li key={agent.id}>
                  <label className="flex items-center gap-2 text-sm">
                    <input
                      type="checkbox"
                      checked={agentIds.includes(agent.id)}
                      onChange={(event) => {
                        setAgentIds((ids) =>
                          event.target.checked ? [...ids, agent.id] : ids.filter((id) => id !== agent.id),
                        )
                      }}
                    />
                    <span>{agent.name}</span>
                    {agent.presence === 'Offline' && (
                      <span className="text-muted-foreground text-xs">{t('templates.apply.offline')}</span>
                    )}
                  </label>
                </li>
              ))}
            </ul>
          ) : (
            <div className="flex flex-col gap-1.5">
              <label htmlFor={`${prefix}-group`} className="text-sm font-medium">
                {t('templates.apply.group')}
              </label>
              <select
                id={`${prefix}-group`}
                className={inputClass}
                value={groupId}
                onChange={(event) => {
                  setGroupId(event.target.value)
                }}
              >
                <option value="">{t('templates.apply.choose')}</option>
                {(groups.data ?? []).map((group) => (
                  <option key={group.id} value={group.id}>
                    {group.name}
                  </option>
                ))}
              </select>
              <p className="text-muted-foreground text-xs">{t('templates.apply.groupHelp')}</p>
            </div>
          )}
          {submitted && !targetOk && (
            <p role="alert" className="text-danger text-xs">
              {t(target === 'agents' ? 'templates.apply.errors.noAgent' : 'templates.apply.errors.noGroup')}
            </p>
          )}
        </fieldset>

        <div className="flex flex-col gap-1.5">
          <label htmlFor={`${prefix}-destination`} className="text-sm font-medium">
            {t('templates.apply.destination')}
          </label>
          <select
            id={`${prefix}-destination`}
            className={inputClass}
            value={destinationId}
            onChange={(event) => {
              setDestinationId(event.target.value)
            }}
          >
            <option value="">{t('templates.apply.choose')}</option>
            {connected.map((destination) => (
              <option key={destination.id} value={destination.id}>
                {destination.name}
              </option>
            ))}
          </select>
          {submitted && destinationId === '' && (
            <p role="alert" className="text-danger text-xs">
              {t('templates.apply.errors.noDestination')}
            </p>
          )}
        </div>

        {template.parameters.length > 0 && (
          <fieldset className="flex flex-col gap-3">
            <legend className="mb-1 text-sm font-semibold">{t('templates.apply.valuesTitle')}</legend>
            {template.parameters.map((parameter) => {
              const empty = missing.some((p) => p.name === parameter.name)
              return (
                <div key={parameter.name} className="flex flex-col gap-1.5">
                  <label htmlFor={`${prefix}-v-${parameter.name}`} className="text-sm font-medium">
                    <code className="font-mono">{`{${parameter.name}}`}</code>
                    {parameter.defaultValue === null && (
                      <span className="text-muted-foreground ml-2 text-xs">
                        {t('templates.apply.required')}
                      </span>
                    )}
                  </label>
                  <input
                    id={`${prefix}-v-${parameter.name}`}
                    className={`${inputClass} font-mono`}
                    value={values[parameter.name] ?? ''}
                    placeholder={parameter.defaultValue ?? ''}
                    spellCheck={false}
                    aria-invalid={submitted && empty}
                    onChange={(event) => {
                      setValues((all) => ({ ...all, [parameter.name]: event.target.value }))
                    }}
                  />
                  {submitted && empty && (
                    <p role="alert" className="text-danger text-xs">
                      {t('templates.apply.errors.valueRequired')}
                    </p>
                  )}
                </div>
              )
            })}
          </fieldset>
        )}

        <div className="grid gap-4 sm:grid-cols-[1fr_auto] sm:items-end">
          <div className="flex flex-col gap-1.5">
            <label htmlFor={`${prefix}-name`} className="text-sm font-medium">
              {t('templates.apply.jobName')}
            </label>
            <input
              id={`${prefix}-name`}
              className={inputClass}
              value={name}
              placeholder={templateName(t, template)}
              onChange={(event) => {
                setName(event.target.value)
              }}
            />
          </div>
          <label className="flex items-center gap-2 pb-2 text-sm">
            <input
              type="checkbox"
              checked={enabled}
              onChange={(event) => {
                setEnabled(event.target.checked)
              }}
            />
            {t('templates.apply.enabled')}
          </label>
        </div>
        <p className="text-muted-foreground text-xs">{t('templates.apply.allOrNothing')}</p>

        {refusals !== null && (
          <div
            role="alert"
            className="bg-danger-soft text-danger rounded-xl px-3 py-2 text-sm"
            data-testid="apply-refused"
          >
            <p className="font-semibold">{t('templates.apply.refused')}</p>
            <ul className="mt-1 list-inside list-disc">
              {refusals.map((failure) => (
                <li key={failure.agentId}>
                  {t('templates.apply.failure', {
                    agent: failure.agentName,
                    reason: t(`templates.apply.failures.${failureKey(failure.code)}`),
                  })}
                </li>
              ))}
            </ul>
          </div>
        )}
        {Object.keys(fieldErrors).length > 0 && (
          <FormMessage tone="error">{Object.values(fieldErrors).flat().join(' ')}</FormMessage>
        )}
        {generic && <FormMessage tone="error">{t('templates.apply.errors.generic')}</FormMessage>}

        <div className="flex flex-wrap gap-2">
          <button type="submit" className={primaryButtonClass} disabled={apply.isPending}>
            {t('templates.apply.submit')}
          </button>
          <button type="button" className={secondaryButtonClass} disabled={apply.isPending} onClick={onClose}>
            {t('templates.apply.cancel')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}

/** The jobs created, the agents that failed after the checks (207) and the repository passwords, shown once. */
function ApplyResultView({
  result,
  agentName,
  onClose,
}: {
  result: ApplyResult
  agentName: (id: string) => string
  onClose: () => void
}) {
  const { t } = useTranslation()
  const [copied, setCopied] = useState<string | null>(null)
  const [copyFailed, setCopyFailed] = useState(false)

  function copy(id: string, password: string) {
    navigator.clipboard.writeText(password).then(
      () => {
        setCopied(id)
        setCopyFailed(false)
      },
      () => {
        setCopyFailed(true)
      },
    )
  }

  return (
    <Dialog title={t('templates.result.title', { count: result.jobs.length })} onClose={onClose}>
      <div className="flex flex-col gap-4">
        {result.failures.length > 0 && (
          <div
            role="alert"
            className="bg-danger-soft text-danger rounded-xl px-3 py-2 text-sm"
            data-testid="apply-partial"
          >
            <p className="font-semibold">{t('templates.result.partial')}</p>
            <ul className="mt-1 list-inside list-disc">
              {result.failures.map((failure) => (
                <li key={failure.agentId}>
                  {t('templates.apply.failure', {
                    agent: failure.agentName,
                    reason: t(`templates.apply.failures.${failureKey(failure.code)}`),
                  })}
                </li>
              ))}
            </ul>
          </div>
        )}
        <ul className="flex flex-col gap-1 text-sm" data-testid="created-jobs">
          {result.jobs.map((job) => (
            <li key={job.id}>
              <span className="font-medium">{job.name}</span>
              <span className="text-muted-foreground"> · {agentName(job.agentId)}</span>
            </li>
          ))}
        </ul>
        {result.repositories.length > 0 && (
          <section className="flex flex-col gap-3">
            <p className="flex items-start gap-2 text-sm">
              <TriangleAlert aria-hidden className="text-warning mt-0.5 size-4 shrink-0" />
              {t('templates.result.passwordsWarning')}
            </p>
            <ul className="flex flex-col gap-3">
              {result.repositories.map((repository) => (
                <li
                  key={repository.repositoryId}
                  className="bg-surface-2 flex flex-col gap-1.5 rounded-2xl p-3"
                >
                  <span className="text-sm font-medium">{agentName(repository.agentId)}</span>
                  <span className="text-muted-foreground font-mono text-xs break-all">{repository.path}</span>
                  <div className="flex items-center gap-2">
                    <code
                      data-testid="repository-password"
                      className="bg-card min-w-0 flex-1 rounded-xl px-3 py-2 font-mono text-sm break-all select-all"
                    >
                      {repository.password}
                    </code>
                    <button
                      type="button"
                      className={secondaryButtonClass}
                      onClick={() => {
                        copy(repository.repositoryId, repository.password)
                      }}
                    >
                      <Copy aria-hidden className="mr-1 inline size-4 align-text-bottom" />
                      {t(
                        copied === repository.repositoryId
                          ? 'jobs.repository.copied'
                          : 'jobs.repository.copy',
                      )}
                    </button>
                  </div>
                </li>
              ))}
            </ul>
            <p className="text-muted-foreground text-xs">{t('jobs.repository.later')}</p>
            {copyFailed && (
              <p role="alert" className="text-danger text-xs">
                {t('jobs.repository.copyFailed')}
              </p>
            )}
          </section>
        )}
        <div>
          <button type="button" className={primaryButtonClass} onClick={onClose}>
            {t('templates.result.saved')}
          </button>
        </div>
      </div>
    </Dialog>
  )
}
