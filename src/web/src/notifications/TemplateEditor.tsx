import { useId, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { controlClass, dangerButtonClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { useSettled } from '@/lib/useSettled'
import { useDateTime } from '@/maintenance/useDateTime'
import { FormMessage } from '@/pages/auth/fields'
import {
  maxHtml,
  maxSubject,
  maxText,
  templateErrorsOf,
  useResetTemplate,
  useSaveTemplate,
  useTemplate,
  useTemplatePreview,
  type MessageTemplate,
  type TemplateKey,
  type TemplateSource,
} from './templatesApi'

type Field = 'subject' | 'html' | 'text'

/** Loads one template, then edits it. The form starts again from the saved source after a save or a reset. */
export function TemplateEditor({
  templateKey,
  eventLabel,
}: {
  templateKey: TemplateKey
  eventLabel: string
}) {
  const { t } = useTranslation()
  const template = useTemplate(templateKey)
  const save = useSaveTemplate(templateKey)
  const reset = useResetTemplate(templateKey)

  if (template.isPending) return <p role="status">{t('notifications.loading')}</p>
  if (template.isError) {
    return (
      <p role="alert" className="text-danger text-sm">
        {t('notifications.loadError')}
      </p>
    )
  }
  return (
    <EditorForm
      key={template.data.updatedAt ?? 'default'}
      template={template.data}
      eventLabel={eventLabel}
      templateKey={templateKey}
      save={save}
      reset={reset}
    />
  )
}

const sourceOf = (source: TemplateSource, email: boolean): TemplateSource => ({
  subject: email ? (source.subject ?? '') : null,
  html: email ? (source.html ?? '') : null,
  text: source.text,
})

function EditorForm({
  template,
  eventLabel,
  templateKey,
  save,
  reset,
}: {
  template: MessageTemplate
  eventLabel: string
  templateKey: TemplateKey
  save: ReturnType<typeof useSaveTemplate>
  reset: ReturnType<typeof useResetTemplate>
}) {
  const { t } = useTranslation()
  const dateTime = useDateTime()
  const email = template.kind === 'email'
  const [draft, setDraft] = useState<TemplateSource>(() => sourceOf(template.source, email))
  const [confirmingReset, setConfirmingReset] = useState(false)
  const lastField = useRef<Field>('text')
  const subjectRef = useRef<HTMLInputElement>(null)
  const htmlRef = useRef<HTMLTextAreaElement>(null)
  const textRef = useRef<HTMLTextAreaElement>(null)
  const ids = { subject: useId(), html: useId(), text: useId() }

  const saturated = sourceOf(template.source, email)
  const dirty =
    draft.subject !== saturated.subject || draft.html !== saturated.html || draft.text !== saturated.text
  const preview = useTemplatePreview(templateKey, useSettled(draft))
  const errors = {
    ...templateErrorsOf(preview.error),
    ...templateErrorsOf(save.error),
  }
  const tooLong =
    (draft.subject ?? '').length > maxSubject ||
    (draft.html ?? '').length > maxHtml ||
    draft.text.length > maxText
  const empty =
    draft.text.trim() === '' ||
    (email && ((draft.subject ?? '').trim() === '' || (draft.html ?? '').trim() === ''))

  function change(field: Field, value: string) {
    setDraft((current) => ({ ...current, [field]: value }))
  }

  function insert(variable: string) {
    const field = email ? lastField.current : 'text'
    const element = { subject: subjectRef, html: htmlRef, text: textRef }[field].current
    if (element === null) return
    const token = `{{ ${variable} }}`
    const start = element.selectionStart ?? element.value.length
    const end = element.selectionEnd ?? start
    change(field, element.value.slice(0, start) + token + element.value.slice(end))
    requestAnimationFrame(() => {
      element.focus()
      element.setSelectionRange(start + token.length, start + token.length)
    })
  }

  function applyDefault() {
    setDraft(sourceOf(template.default, email))
  }

  const fieldError = (field: Field) =>
    errors[field] === undefined ? null : (
      <p role="alert" data-testid={`template-error-${field}`} className="text-danger text-xs break-words">
        {errors[field]}
      </p>
    )

  return (
    <div className="bg-card rounded-card shadow-card flex flex-col gap-4 p-4" data-testid="template-editor">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h2 className="text-lg font-semibold">{eventLabel}</h2>
        <span className="text-muted-foreground text-xs">
          {template.customized && template.updatedAt !== null
            ? t('notifications.templates.customizedOn', { date: dateTime(template.updatedAt) })
            : t('notifications.templates.isDefault')}
        </span>
      </div>

      <div className="flex flex-col gap-2">
        <h3 className="text-sm font-medium">{t('notifications.templates.variables')}</h3>
        <p className="text-muted-foreground text-xs">{t('notifications.templates.variablesHelp')}</p>
        <ul className="flex flex-wrap gap-1.5" aria-label={t('notifications.templates.variables')}>
          {template.variables.map((name) => (
            <li key={name}>
              <button
                type="button"
                className="bg-surface-2 hover:bg-surface-3 rounded-pill px-2.5 py-1 font-mono text-xs"
                onMouseDown={(e) => {
                  e.preventDefault()
                }}
                onClick={() => {
                  insert(name)
                }}
              >
                {name}
              </button>
            </li>
          ))}
        </ul>
      </div>

      <div className="grid grid-cols-2 gap-4 max-[1100px]:grid-cols-1">
        <div className="flex min-w-0 flex-col gap-3">
          {email && (
            <div className="flex flex-col gap-1.5">
              <label htmlFor={ids.subject} className="text-sm font-medium">
                {t('notifications.templates.subject')}
              </label>
              <input
                id={ids.subject}
                ref={subjectRef}
                className={`${controlClass} font-mono`}
                value={draft.subject ?? ''}
                maxLength={maxSubject}
                onFocus={() => {
                  lastField.current = 'subject'
                }}
                onChange={(e) => {
                  change('subject', e.target.value)
                }}
              />
              {fieldError('subject')}
            </div>
          )}
          {email && (
            <div className="flex flex-col gap-1.5">
              <label htmlFor={ids.html} className="text-sm font-medium">
                {t('notifications.templates.html')}
              </label>
              <textarea
                id={ids.html}
                ref={htmlRef}
                rows={12}
                spellCheck={false}
                className={`${controlClass} font-mono text-xs`}
                value={draft.html ?? ''}
                onFocus={() => {
                  lastField.current = 'html'
                }}
                onChange={(e) => {
                  change('html', e.target.value)
                }}
              />
              {fieldError('html')}
            </div>
          )}
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.text} className="text-sm font-medium">
              {email ? t('notifications.templates.textPlain') : t('notifications.templates.message')}
            </label>
            <textarea
              id={ids.text}
              ref={textRef}
              rows={email ? 8 : 10}
              spellCheck={false}
              className={`${controlClass} font-mono text-xs`}
              value={draft.text}
              onFocus={() => {
                lastField.current = 'text'
              }}
              onChange={(e) => {
                change('text', e.target.value)
              }}
            />
            {fieldError('text')}
          </div>
        </div>

        <section aria-label={t('notifications.templates.preview')} className="flex min-w-0 flex-col gap-3">
          <h3 className="text-sm font-medium">{t('notifications.templates.preview')}</h3>
          <p className="text-muted-foreground text-xs">{t('notifications.templates.previewHelp')}</p>
          {preview.data === undefined ? (
            <p className="text-muted-foreground text-sm" role="status">
              {preview.isError ? t('notifications.templates.previewInvalid') : t('notifications.loading')}
            </p>
          ) : (
            <div
              data-testid="template-preview"
              aria-busy={preview.isFetching}
              className={preview.isError ? 'flex flex-col gap-3 opacity-50' : 'flex flex-col gap-3'}
            >
              {preview.data.subject !== null && (
                <p className="bg-surface-2 rounded-xl px-3 py-2 text-sm font-semibold break-words">
                  {preview.data.subject}
                </p>
              )}
              {preview.data.html !== null && (
                <iframe
                  title={t('notifications.templates.previewFrame')}
                  sandbox=""
                  referrerPolicy="no-referrer"
                  srcDoc={preview.data.html}
                  className="h-[420px] w-full rounded-xl border bg-white"
                />
              )}
              <details open={preview.data.html === null}>
                <summary className="cursor-pointer text-sm font-medium">
                  {t('notifications.templates.previewText')}
                </summary>
                <pre className="bg-surface-2 mt-2 max-h-72 overflow-auto rounded-xl p-3 font-mono text-xs break-words whitespace-pre-wrap">
                  {preview.data.text}
                </pre>
              </details>
            </div>
          )}
        </section>
      </div>

      {save.isError && Object.keys(templateErrorsOf(save.error)).length === 0 && (
        <FormMessage tone="error">{t('notifications.templates.saveError')}</FormMessage>
      )}
      {reset.isError && <FormMessage tone="error">{t('notifications.templates.resetError')}</FormMessage>}
      {save.isSuccess && !dirty && (
        <FormMessage tone="info">{t('notifications.templates.saved')}</FormMessage>
      )}
      {tooLong && <FormMessage tone="error">{t('notifications.templates.tooLong')}</FormMessage>}

      <div className="flex flex-wrap gap-2">
        <button
          type="button"
          className={primaryButtonClass}
          disabled={!dirty || empty || tooLong || save.isPending}
          onClick={() => {
            save.mutate(draft)
          }}
        >
          {t('notifications.templates.save')}
        </button>
        <button type="button" className={secondaryButtonClass} onClick={applyDefault}>
          {t('notifications.templates.useDefault')}
        </button>
        <button
          type="button"
          className={secondaryButtonClass}
          disabled={!template.customized}
          onClick={() => {
            setConfirmingReset(true)
          }}
        >
          {t('notifications.templates.reset')}
        </button>
      </div>

      {confirmingReset && (
        <Dialog
          title={t('notifications.templates.resetTitle')}
          onClose={() => {
            setConfirmingReset(false)
          }}
          busy={reset.isPending}
          className="max-w-[480px]"
        >
          <div className="flex flex-col gap-4">
            <p className="text-sm">{t('notifications.templates.resetBody', { name: eventLabel })}</p>
            <div className="flex flex-wrap gap-2">
              <button
                type="button"
                className={dangerButtonClass}
                disabled={reset.isPending}
                onClick={() => {
                  reset.mutate(undefined, {
                    onSuccess: () => {
                      setConfirmingReset(false)
                    },
                  })
                }}
              >
                {t('notifications.templates.reset')}
              </button>
              <button
                type="button"
                className={secondaryButtonClass}
                disabled={reset.isPending}
                onClick={() => {
                  setConfirmingReset(false)
                }}
              >
                {t('notifications.cancel')}
              </button>
            </div>
          </div>
        </Dialog>
      )}
    </div>
  )
}
