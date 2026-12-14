import { Plus, X } from 'lucide-react'
import { useId, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { AlertsEditor } from '@/jobs/AlertsEditor'
import { RetentionEditor, ScheduleEditor } from '@/jobs/ScheduleEditor'
import { FormMessage, inputClass } from '@/pages/auth/fields'
import {
  isValid,
  keptParts,
  keptSourceCount,
  templateLimits,
  toTemplateDraft,
  toTemplateRequest,
  validateTemplate,
  type TemplateDraft,
} from './templateDraft'
import { templateErrorKey, templateName } from './templateLabels'
import { useCreateTemplate, useUpdateTemplate, type JobTemplate } from './templatesApi'

/**
 * Creates, edits or duplicates a template (F40). `template` is the one edited (or the built-in one a copy starts from,
 * with `duplicate`); the hooks, upload limit, Docker consistency and database sources are kept as they are (D1).
 */
export function TemplateDialog({
  template,
  duplicate = false,
  onClose,
}: {
  template?: JobTemplate
  duplicate?: boolean
  onClose: () => void
}) {
  const { t } = useTranslation()
  const ids = { name: useId(), description: useId(), paths: useId(), projects: useId(), excludes: useId() }
  const editing = template !== undefined && !duplicate
  const create = useCreateTemplate()
  const update = useUpdateTemplate()
  const save = editing ? update : create
  const [draft, setDraft] = useState<TemplateDraft>(() =>
    toTemplateDraft(
      template,
      duplicate && template !== undefined
        ? t('templates.dialog.copyName', { name: templateName(t, template) })
        : undefined,
    ),
  )
  const [submitted, setSubmitted] = useState(false)
  const validation = validateTemplate(draft, keptSourceCount(template))
  const shown = submitted
    ? validation
    : { ...validation, issues: [], schedule: [], retention: [], alerts: [] }
  const kept = keptParts(template)
  const fieldErrors = save.error instanceof ApiError ? save.error.errors : {}
  const refusal = save.isError && Object.keys(fieldErrors).length === 0 ? templateErrorKey(save.error) : null

  const set = (next: Partial<TemplateDraft>) => {
    setDraft((current) => ({ ...current, ...next }))
  }
  const issue = (key: (typeof validation.issues)[number]) => shown.issues.includes(key)

  function submit() {
    setSubmitted(true)
    if (!isValid(validation)) return
    const fields = toTemplateRequest(draft, template)
    if (editing) {
      update.mutate({ id: template.id, ...fields }, { onSuccess: onClose })
    } else {
      create.mutate(fields, { onSuccess: onClose })
    }
  }

  const title = t(
    editing
      ? 'templates.dialog.editTitle'
      : duplicate
        ? 'templates.dialog.duplicateTitle'
        : 'templates.dialog.createTitle',
  )

  return (
    <Dialog title={title} onClose={onClose} busy={save.isPending} className="max-w-[760px]">
      <form
        noValidate
        className="flex flex-col gap-5"
        onSubmit={(event) => {
          event.preventDefault()
          submit()
        }}
      >
        <div className="flex flex-col gap-1.5">
          <label htmlFor={ids.name} className="text-sm font-medium">
            {t('templates.dialog.name')}
          </label>
          <input
            id={ids.name}
            className={inputClass}
            value={draft.name}
            maxLength={templateLimits.name + 20}
            aria-invalid={issue('name')}
            onChange={(event) => {
              set({ name: event.target.value })
            }}
          />
          {issue('name') && <Problem>{t('templates.issues.name', { max: templateLimits.name })}</Problem>}
        </div>
        <div className="flex flex-col gap-1.5">
          <label htmlFor={ids.description} className="text-sm font-medium">
            {t('templates.dialog.description')}
          </label>
          <textarea
            id={ids.description}
            className={inputClass}
            rows={2}
            value={draft.description}
            aria-invalid={issue('description')}
            onChange={(event) => {
              set({ description: event.target.value })
            }}
          />
          {issue('description') && (
            <Problem>{t('templates.issues.description', { max: templateLimits.description })}</Problem>
          )}
        </div>

        <fieldset className="flex flex-col gap-3">
          <legend className="mb-1 text-sm font-semibold">{t('templates.dialog.parametersTitle')}</legend>
          <p className="text-muted-foreground text-xs">{t('templates.dialog.parametersHelp')}</p>
          {draft.parameters.map((parameter, index) => (
            <div
              key={index}
              className="grid grid-cols-[1fr_1fr_auto] items-end gap-2"
              data-testid="parameter-row"
            >
              <div className="flex flex-col gap-1.5">
                <label htmlFor={`${ids.name}-p${String(index)}-name`} className="text-xs font-medium">
                  {t('templates.dialog.paramName')}
                </label>
                <input
                  id={`${ids.name}-p${String(index)}-name`}
                  className={`${inputClass} font-mono`}
                  value={parameter.name}
                  autoCapitalize="off"
                  spellCheck={false}
                  onChange={(event) => {
                    set({
                      parameters: draft.parameters.map((p, i) =>
                        i === index ? { ...p, name: event.target.value } : p,
                      ),
                    })
                  }}
                />
              </div>
              <div className="flex flex-col gap-1.5">
                <label htmlFor={`${ids.name}-p${String(index)}-default`} className="text-xs font-medium">
                  {t('templates.dialog.paramDefault')}
                </label>
                <input
                  id={`${ids.name}-p${String(index)}-default`}
                  className={`${inputClass} font-mono`}
                  value={parameter.defaultValue}
                  placeholder={t('templates.dialog.paramRequired')}
                  spellCheck={false}
                  onChange={(event) => {
                    set({
                      parameters: draft.parameters.map((p, i) =>
                        i === index ? { ...p, defaultValue: event.target.value } : p,
                      ),
                    })
                  }}
                />
              </div>
              <button
                type="button"
                className="rounded-pill hover:bg-surface-2 grid size-9 place-items-center"
                aria-label={t('templates.dialog.removeParameter', {
                  name: parameter.name || String(index + 1),
                })}
                onClick={() => {
                  set({ parameters: draft.parameters.filter((_, i) => i !== index) })
                }}
              >
                <X aria-hidden className="size-4" />
              </button>
            </div>
          ))}
          {issue('tooManyParameters') && (
            <Problem>{t('templates.issues.tooManyParameters', { max: templateLimits.parameters })}</Problem>
          )}
          {issue('parameterName') && (
            <Problem>{t('templates.issues.parameterName', { max: templateLimits.parameterName })}</Problem>
          )}
          {issue('parameterDuplicate') && <Problem>{t('templates.issues.parameterDuplicate')}</Problem>}
          {issue('parameterValue') && (
            <Problem>{t('templates.issues.parameterValue', { max: templateLimits.value })}</Problem>
          )}
          <button
            type="button"
            className={`${secondaryButtonClass} w-fit`}
            disabled={draft.parameters.length >= templateLimits.parameters}
            onClick={() => {
              set({ parameters: [...draft.parameters, { name: '', defaultValue: '' }] })
            }}
          >
            <Plus aria-hidden className="mr-1 inline size-4 align-text-bottom" />
            {t('templates.dialog.addParameter')}
          </button>
        </fieldset>

        <fieldset className="flex flex-col gap-3">
          <legend className="mb-1 text-sm font-semibold">{t('templates.dialog.sourcesTitle')}</legend>
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.paths} className="text-sm font-medium">
              {t('templates.dialog.paths')}
            </label>
            <textarea
              id={ids.paths}
              className={`${inputClass} font-mono`}
              rows={3}
              spellCheck={false}
              value={draft.paths}
              aria-invalid={issue('sources')}
              onChange={(event) => {
                set({ paths: event.target.value })
              }}
            />
            <p className="text-muted-foreground text-xs">{t('templates.dialog.pathsHelp')}</p>
          </div>
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.projects} className="text-sm font-medium">
              {t('templates.dialog.projects')}
            </label>
            <textarea
              id={ids.projects}
              className={`${inputClass} font-mono`}
              rows={2}
              spellCheck={false}
              value={draft.projects}
              onChange={(event) => {
                set({ projects: event.target.value })
              }}
            />
            <p className="text-muted-foreground text-xs">{t('templates.dialog.projectsHelp')}</p>
          </div>
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.excludes} className="text-sm font-medium">
              {t('templates.dialog.excludes')}
            </label>
            <textarea
              id={ids.excludes}
              className={`${inputClass} font-mono`}
              rows={2}
              spellCheck={false}
              value={draft.excludes}
              onChange={(event) => {
                set({ excludes: event.target.value })
              }}
            />
          </div>
          {issue('sources') && <Problem>{t('templates.issues.sources')}</Problem>}
          {issue('tooManySources') && <Problem>{t('templates.issues.tooManySources')}</Problem>}
          {issue('tooManyExcludes') && <Problem>{t('templates.issues.tooManyExcludes')}</Problem>}
          {issue('patternLength') && <Problem>{t('templates.issues.patternLength')}</Problem>}
          {issue('undeclared') && (
            <Problem>{t('templates.issues.undeclared', { names: validation.undeclared.join(', ') })}</Problem>
          )}
        </fieldset>

        <ScheduleEditor
          draft={draft.schedule}
          issues={shown.schedule}
          onChange={(schedule) => {
            set({ schedule })
          }}
        />
        <RetentionEditor
          draft={draft.retention}
          issues={shown.retention}
          onChange={(retention) => {
            set({ retention })
          }}
        />
        <AlertsEditor
          draft={draft.alerts}
          issues={shown.alerts}
          onChange={(alerts) => {
            set({ alerts })
          }}
        />

        {kept.length > 0 && (
          <div className="bg-surface-2 rounded-2xl p-4 text-xs" data-testid="kept-parts">
            <p className="font-semibold">{t('templates.dialog.kept.title')}</p>
            <ul className="mt-1 list-inside list-disc">
              {kept.map((part) => (
                <li key={part}>{t(`templates.dialog.kept.${part}`)}</li>
              ))}
            </ul>
          </div>
        )}

        {refusal !== null && <FormMessage tone="error">{t(`templates.errors.${refusal}`)}</FormMessage>}
        <div className="flex flex-wrap gap-2">
          <button type="submit" className={primaryButtonClass} disabled={save.isPending}>
            {t('templates.dialog.save')}
          </button>
          <button type="button" className={secondaryButtonClass} disabled={save.isPending} onClick={onClose}>
            {t('templates.dialog.cancel')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}

function Problem({ children }: { children: string }) {
  return (
    <p role="alert" className="text-danger text-xs">
      {children}
    </p>
  )
}
