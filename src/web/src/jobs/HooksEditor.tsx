import { useId } from 'react'
import { useTranslation } from 'react-i18next'
import { inputClass } from '@/pages/auth/fields'
import type { JobHooks } from './jobsApi'

/**
 * The hooks of a job: names of hooks declared in the agent's own `agent.json`, never a command (the server cannot
 * add one). A name the agent no longer declares stays shown, flagged, so that saving it again is a conscious choice.
 */
export function HooksEditor({
  hooks,
  available,
  onChange,
}: {
  hooks: JobHooks
  /** The names the agent declared in its last connection; undefined while unknown. */
  available: string[] | undefined
  onChange: (next: JobHooks) => void
}) {
  const { t } = useTranslation()
  const prefix = useId()
  const declared = available ?? []
  const undeclared = [hooks.preHook, hooks.postHook].filter(
    (name): name is string => name !== null && available !== undefined && !declared.includes(name),
  )

  function select(stage: 'preHook' | 'postHook') {
    const value = hooks[stage]
    const options = value !== null && !declared.includes(value) ? [...declared, value] : declared
    return (
      <div className="flex flex-col gap-1.5">
        <label htmlFor={`${prefix}-${stage}`} className="text-sm font-medium">
          {t(`jobs.hooks.${stage}`)}
        </label>
        <select
          id={`${prefix}-${stage}`}
          className={inputClass}
          value={value ?? ''}
          aria-invalid={value !== null && undeclared.includes(value)}
          onChange={(event) => {
            const next = event.target.value === '' ? null : event.target.value
            onChange({
              ...hooks,
              [stage]: next,
              continueOnPreHookFailure:
                stage === 'preHook' && next === null ? false : hooks.continueOnPreHookFailure,
            })
          }}
        >
          <option value="">{t('jobs.hooks.none')}</option>
          {options.map((name) => (
            <option key={name} value={name}>
              {declared.includes(name) ? name : t('jobs.hooks.notDeclared', { name })}
            </option>
          ))}
        </select>
      </div>
    )
  }

  return (
    <fieldset className="flex flex-col gap-3">
      <legend className="mb-1 text-sm font-semibold">{t('jobs.hooks.title')}</legend>
      <div className="grid gap-4 sm:grid-cols-2">
        {select('preHook')}
        {select('postHook')}
      </div>
      <label htmlFor={`${prefix}-continue`} className="flex items-center gap-2 text-sm">
        <input
          id={`${prefix}-continue`}
          type="checkbox"
          checked={hooks.continueOnPreHookFailure}
          disabled={hooks.preHook === null}
          onChange={(event) => {
            onChange({ ...hooks, continueOnPreHookFailure: event.target.checked })
          }}
        />
        {t('jobs.hooks.continueOnFailure')}
      </label>
      <p className="text-muted-foreground text-xs">
        {available !== undefined && declared.length === 0
          ? t('jobs.hooks.noneDeclared')
          : t('jobs.hooks.help')}
      </p>
      {undeclared.length > 0 && (
        <p role="alert" className="text-danger text-xs">
          {t('jobs.hooks.undeclared', { names: undeclared.join(', ') })}
        </p>
      )}
    </fieldset>
  )
}
