import { File, Folder, Link2, X, type LucideIcon } from 'lucide-react'
import type { ReactNode } from 'react'
import { useTranslation } from 'react-i18next'
import type { SelectedItem, SelectionItemType } from './selection'

const icons: Record<SelectionItemType, LucideIcon> = {
  file: File,
  directory: Folder,
  symlink: Link2,
  other: File,
}

/**
 * The "Selection" panel: what is ticked, with a way to drop one item or all of them. It knows nothing of agents or
 * of the API (items and callbacks only), so the job editor (phases 04 and 05) can reuse it as is; `actions` is where
 * that editor puts its buttons.
 */
export function SelectionPanel({
  items,
  onRemove,
  onClear,
  actions,
}: {
  items: readonly SelectedItem[]
  onRemove: (path: string) => void
  onClear: () => void
  actions?: ReactNode
}) {
  const { t } = useTranslation()
  return (
    <section
      aria-labelledby="selection-panel-title"
      className="bg-card rounded-card shadow-card flex flex-col gap-3 p-[22px]"
    >
      <div className="flex items-center justify-between gap-2">
        <h2 id="selection-panel-title" className="text-sm font-bold">
          {t('agents.files.selection.title')}
        </h2>
        {items.length > 0 && (
          <button
            type="button"
            className="text-muted-foreground hover:text-accent text-xs font-semibold"
            onClick={onClear}
          >
            {t('agents.files.selection.clear')}
          </button>
        )}
      </div>
      {items.length === 0 ? (
        <p className="text-muted-foreground text-sm">{t('agents.files.selection.empty')}</p>
      ) : (
        <>
          <p role="status" className="text-muted-foreground text-xs">
            {t('agents.files.selection.count', { count: items.length })}
          </p>
          <ul
            aria-label={t('agents.files.selection.listLabel')}
            className="flex max-h-80 flex-col gap-1 overflow-y-auto"
          >
            {items.map((item) => {
              const Icon = icons[item.type]
              return (
                <li key={item.path} className="bg-surface-2 flex items-start gap-2 rounded-xl px-3 py-1.5">
                  <Icon aria-hidden className="text-muted-foreground mt-0.5 size-4 shrink-0" />
                  <span className="min-w-0 flex-1 font-mono text-xs break-all">{item.path}</span>
                  <button
                    type="button"
                    aria-label={t('agents.files.selection.remove', { path: item.path })}
                    className="hover:text-accent shrink-0 rounded p-0.5"
                    onClick={() => {
                      onRemove(item.path)
                    }}
                  >
                    <X aria-hidden className="size-4" />
                  </button>
                </li>
              )
            })}
          </ul>
          <p className="text-muted-foreground text-xs">{t('agents.files.selection.folderHint')}</p>
        </>
      )}
      {actions}
    </section>
  )
}
