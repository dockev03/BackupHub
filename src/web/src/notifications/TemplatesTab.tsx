import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { controlClass } from '@/agents/controls'
import { cn } from '@/lib/utils'
import { deliveryEventOf } from './notificationsApi'
import { TemplateEditor } from './TemplateEditor'
import {
  templateKinds,
  templateLocales,
  useTemplates,
  type TemplateKind,
  type TemplateLocale,
} from './templatesApi'

/** The message templates (W03): one per event, language and kind of channel, edited with a live preview. */
export function TemplatesTab() {
  const { t, i18n } = useTranslation()
  const templates = useTemplates()
  const [locale, setLocale] = useState<TemplateLocale>(
    templateLocales.find((l) => i18n.language.startsWith(l)) ?? 'fr',
  )
  const [kind, setKind] = useState<TemplateKind>('email')
  const [chosen, setChosen] = useState<string | null>(null)

  const events = (templates.data ?? []).filter((row) => row.locale === locale && row.kind === kind)
  const event = events.find((row) => row.event === chosen)?.event ?? events[0]?.event

  function eventText(value: string) {
    const known = deliveryEventOf(value)
    return known === undefined ? value : t(`notifications.events.${known}`)
  }

  let body
  if (templates.isPending) {
    body = <p role="status">{t('notifications.loading')}</p>
  } else if (templates.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('notifications.loadError')}
      </p>
    )
  } else {
    body = (
      <div className="grid grid-cols-[minmax(0,240px)_minmax(0,1fr)] gap-4 max-[900px]:grid-cols-1">
        <ul aria-label={t('notifications.templates.events')} className="flex flex-col gap-1">
          {events.map((row) => (
            <li key={row.event}>
              <button
                type="button"
                aria-current={row.event === event ? 'true' : undefined}
                data-testid="template-event"
                onClick={() => {
                  setChosen(row.event)
                }}
                className={cn(
                  'flex w-full items-center justify-between gap-2 rounded-xl px-3 py-2 text-left text-sm',
                  row.event === event
                    ? 'bg-surface text-foreground shadow-card font-semibold'
                    : 'hover:bg-surface-2',
                )}
              >
                <span>{eventText(row.event)}</span>
                {row.customized && (
                  <span className="bg-accent-soft text-accent rounded-pill px-2 py-0.5 text-xs font-semibold">
                    {t('notifications.templates.customized')}
                  </span>
                )}
              </button>
            </li>
          ))}
        </ul>
        {event !== undefined && (
          <TemplateEditor
            key={`${event}/${locale}/${kind}`}
            templateKey={{ event, locale, kind }}
            eventLabel={eventText(event)}
          />
        )}
      </div>
    )
  }

  return (
    <section className="flex flex-col gap-4" aria-label={t('notifications.tabs.templates')}>
      <p className="text-muted-foreground max-w-2xl text-sm">{t('notifications.templates.intro')}</p>
      <div className="flex flex-wrap items-end gap-3">
        <div className="flex flex-col gap-1.5">
          <label htmlFor="template-locale" className="text-sm font-medium">
            {t('notifications.templates.locale')}
          </label>
          <select
            id="template-locale"
            className={controlClass}
            value={locale}
            onChange={(e) => {
              setLocale(e.target.value as TemplateLocale)
            }}
          >
            {templateLocales.map((value) => (
              <option key={value} value={value}>
                {t(`notifications.templates.locales.${value}`)}
              </option>
            ))}
          </select>
        </div>
        <div className="flex flex-col gap-1.5">
          <label htmlFor="template-kind" className="text-sm font-medium">
            {t('notifications.templates.kind')}
          </label>
          <select
            id="template-kind"
            className={controlClass}
            value={kind}
            onChange={(e) => {
              setKind(e.target.value as TemplateKind)
            }}
          >
            {templateKinds.map((value) => (
              <option key={value} value={value}>
                {t(`notifications.templates.kinds.${value}`)}
              </option>
            ))}
          </select>
        </div>
      </div>
      <p className="text-muted-foreground text-xs">{t('notifications.templates.noTemplate')}</p>
      {body}
    </section>
  )
}
