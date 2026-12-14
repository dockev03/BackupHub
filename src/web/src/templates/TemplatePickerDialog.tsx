import { useTranslation } from 'react-i18next'
import { Link } from 'react-router'
import { secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { ApplyTemplateDialog } from './ApplyTemplateDialog'
import { templateDescription, templateName } from './templateLabels'
import { useJobTemplates, type JobTemplate } from './templatesApi'
import { useState } from 'react'

/** "Create from a template" on the Jobs page (F40): choose a template, then apply it to agents or a group. */
export function TemplatePickerDialog({ onClose }: { onClose: () => void }) {
  const { t } = useTranslation()
  const templates = useJobTemplates()
  const [chosen, setChosen] = useState<JobTemplate | null>(null)

  if (chosen !== null) {
    return <ApplyTemplateDialog template={chosen} onClose={onClose} />
  }
  return (
    <Dialog title={t('templates.picker.title')} onClose={onClose}>
      <div className="flex flex-col gap-4">
        {templates.isPending && <p role="status">{t('templates.loading')}</p>}
        {templates.isError && (
          <p role="alert" className="text-danger text-sm">
            {t('templates.loadError')}
          </p>
        )}
        {templates.data !== undefined && (
          <ul className="flex flex-col gap-2">
            {templates.data.map((template) => (
              <li key={template.id}>
                <button
                  type="button"
                  data-testid="template-choice"
                  className="bg-surface-2 hover:bg-accent-soft w-full rounded-2xl px-4 py-3 text-left transition-colors"
                  onClick={() => {
                    setChosen(template)
                  }}
                >
                  <span className="block text-sm font-semibold">{templateName(t, template)}</span>
                  <span className="text-muted-foreground block text-xs">
                    {templateDescription(t, template)}
                  </span>
                </button>
              </li>
            ))}
          </ul>
        )}
        <div className="flex flex-wrap items-center justify-between gap-2">
          <Link to="/admin/templates" className="text-sm font-medium underline">
            {t('templates.picker.manage')}
          </Link>
          <button type="button" className={secondaryButtonClass} onClick={onClose}>
            {t('templates.picker.cancel')}
          </button>
        </div>
      </div>
    </Dialog>
  )
}
