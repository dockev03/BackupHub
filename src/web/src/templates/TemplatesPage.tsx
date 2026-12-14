import { Copy, FileStack, Pencil, Play, Plus, Trash2 } from 'lucide-react'
import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { dangerButtonClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { useMe } from '@/auth/session'
import { Card } from '@/components/ui/card'
import { Dialog } from '@/components/ui/dialog'
import { retentionSummary, scheduleSummary } from '@/jobs/scheduleLabel'
import { ApplyTemplateDialog } from './ApplyTemplateDialog'
import { TemplateDialog } from './TemplateDialog'
import { retentionOf } from './templateDraft'
import { templateDescription, templateErrorKey, templateName } from './templateLabels'
import { useDeleteTemplate, useJobTemplates, type JobTemplate } from './templatesApi'

const actionClass =
  'rounded-pill hover:bg-surface-2 text-foreground inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold transition-colors disabled:opacity-50'

type Dialogs =
  | { kind: 'edit'; template?: JobTemplate; duplicate?: boolean }
  | { kind: 'apply'; template: JobTemplate }
  | { kind: 'delete'; template: JobTemplate }

/** Administration > Modèles de jobs (F40): the built-in templates (read-only), the tenant's, and their application. */
export function TemplatesPage() {
  const { t } = useTranslation()
  const isAdmin = useMe().data?.roles.includes('Admin') ?? false
  const templates = useJobTemplates()
  const [dialog, setDialog] = useState<Dialogs | null>(null)
  const close = () => {
    setDialog(null)
  }

  let body
  if (templates.isPending) {
    body = <p role="status">{t('templates.loading')}</p>
  } else if (templates.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('templates.loadError')}
      </p>
    )
  } else if (templates.data.length === 0) {
    body = (
      <Card className="flex flex-col items-start gap-3">
        <FileStack aria-hidden className="text-muted-foreground size-6" />
        <p className="text-muted-foreground text-sm">{t('templates.empty')}</p>
      </Card>
    )
  } else {
    body = (
      <ul className="flex flex-col gap-3">
        {templates.data.map((template) => (
          <TemplateCard key={template.id} template={template} isAdmin={isAdmin} open={setDialog} />
        ))}
      </ul>
    )
  }

  return (
    <main className="flex flex-col gap-4">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h1 className="text-2xl font-bold tracking-tight">{t('templates.title')}</h1>
          <p className="text-muted-foreground text-sm">{t('templates.subtitle')}</p>
        </div>
        {isAdmin && (
          <button
            type="button"
            className={primaryButtonClass}
            onClick={() => {
              setDialog({ kind: 'edit' })
            }}
          >
            <Plus aria-hidden className="mr-1 inline size-4 align-text-bottom" />
            {t('templates.add')}
          </button>
        )}
      </div>
      {body}
      {dialog?.kind === 'edit' && (
        <TemplateDialog
          {...(dialog.template === undefined ? {} : { template: dialog.template })}
          duplicate={dialog.duplicate === true}
          onClose={close}
        />
      )}
      {dialog?.kind === 'apply' && <ApplyTemplateDialog template={dialog.template} onClose={close} />}
      {dialog?.kind === 'delete' && <DeleteTemplateDialog template={dialog.template} onClose={close} />}
    </main>
  )
}

function TemplateCard({
  template,
  isAdmin,
  open,
}: {
  template: JobTemplate
  isAdmin: boolean
  open: (dialog: Dialogs) => void
}) {
  const { t } = useTranslation()
  const description = templateDescription(t, template)
  const retention = retentionOf(template.definition.retention)
  const sources = template.definition.sources
  return (
    <li data-testid="template" className="bg-card rounded-card shadow-card flex flex-col gap-3 p-[22px]">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="min-w-0">
          <h3 className="flex flex-wrap items-center gap-2 text-base font-semibold">
            <span className="break-words">{templateName(t, template)}</span>
            {template.builtIn && (
              <span className="bg-surface-2 text-muted-foreground rounded-pill px-2.5 py-0.5 text-xs font-semibold">
                {t('templates.builtInBadge')}
              </span>
            )}
          </h3>
          {description !== null && <p className="text-muted-foreground mt-1 text-sm">{description}</p>}
        </div>
        {isAdmin && (
          <div className="flex flex-wrap gap-1">
            <button
              type="button"
              className={actionClass}
              onClick={() => {
                open({ kind: 'apply', template })
              }}
            >
              <Play aria-hidden className="size-3.5" />
              {t('templates.actions.apply')}
            </button>
            {template.builtIn ? (
              <button
                type="button"
                className={actionClass}
                onClick={() => {
                  open({ kind: 'edit', template, duplicate: true })
                }}
              >
                <Copy aria-hidden className="size-3.5" />
                {t('templates.actions.duplicate')}
              </button>
            ) : (
              <>
                <button
                  type="button"
                  className={actionClass}
                  onClick={() => {
                    open({ kind: 'edit', template })
                  }}
                >
                  <Pencil aria-hidden className="size-3.5" />
                  {t('templates.actions.edit')}
                </button>
                <button
                  type="button"
                  className={actionClass}
                  onClick={() => {
                    open({ kind: 'edit', template, duplicate: true })
                  }}
                >
                  <Copy aria-hidden className="size-3.5" />
                  {t('templates.actions.duplicate')}
                </button>
                <button
                  type="button"
                  className={`${actionClass} text-danger`}
                  onClick={() => {
                    open({ kind: 'delete', template })
                  }}
                >
                  <Trash2 aria-hidden className="size-3.5" />
                  {t('templates.actions.delete')}
                </button>
              </>
            )}
          </div>
        )}
      </div>
      <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 text-xs">
        <dt className="text-muted-foreground">{t('templates.summary.sources')}</dt>
        <dd className="font-mono break-all">
          {sources
            .map((s) =>
              s.type === 'path' ? s.path : s.type === 'compose' ? s.project : t('templates.summary.database'),
            )
            .join(' · ')}
        </dd>
        <dt className="text-muted-foreground">{t('templates.summary.schedule')}</dt>
        <dd>{scheduleSummary(t, template.definition.schedule ?? null)}</dd>
        {retention !== null && (
          <>
            <dt className="text-muted-foreground">{t('templates.summary.retention')}</dt>
            <dd>{retentionSummary(t, retention)}</dd>
          </>
        )}
        {template.parameters.length > 0 && (
          <>
            <dt className="text-muted-foreground">{t('templates.summary.parameters')}</dt>
            <dd className="flex flex-wrap gap-1.5">
              {template.parameters.map((parameter) => (
                <code key={parameter.name} className="bg-surface-2 rounded-pill px-2 py-0.5 font-mono">
                  {`{${parameter.name}}`}
                </code>
              ))}
            </dd>
          </>
        )}
      </dl>
    </li>
  )
}

function DeleteTemplateDialog({ template, onClose }: { template: JobTemplate; onClose: () => void }) {
  const { t } = useTranslation()
  const remove = useDeleteTemplate()
  return (
    <Dialog
      title={t('templates.delete.title', { name: templateName(t, template) })}
      onClose={onClose}
      busy={remove.isPending}
    >
      <div className="flex flex-col gap-4">
        <p className="text-sm">{t('templates.delete.body')}</p>
        {remove.isError && (
          <p role="alert" className="text-danger text-sm">
            {t(`templates.errors.${templateErrorKey(remove.error)}`)}
          </p>
        )}
        <div className="flex flex-wrap gap-2">
          <button
            type="button"
            className={dangerButtonClass}
            disabled={remove.isPending}
            onClick={() => {
              remove.mutate(template.id, { onSuccess: onClose })
            }}
          >
            {t('templates.delete.confirm')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={remove.isPending}
            onClick={onClose}
          >
            {t('templates.delete.cancel')}
          </button>
        </div>
      </div>
    </Dialog>
  )
}
