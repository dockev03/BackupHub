import { useId, type KeyboardEvent, type ReactNode } from 'react'
import { cn } from '@/lib/utils'

export interface TabItem {
  id: string
  label: string
}

export interface TabsProps {
  tabs: readonly TabItem[]
  value: string
  onChange: (id: string) => void
  /** Accessible name of the tab list. */
  label: string
  /** The panel of the active tab. */
  children: ReactNode
}

/** Pill tabs (ARIA tablist: arrows, Home and End move between tabs). The caller renders the active panel only. */
export function Tabs({ tabs, value, onChange, label, children }: TabsProps) {
  const base = useId()
  const tabId = (id: string) => `${base}-tab-${id}`
  const panelId = (id: string) => `${base}-panel-${id}`

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const index = tabs.findIndex((tab) => tab.id === value)
    const moves: Record<string, number> = {
      ArrowRight: (index + 1) % tabs.length,
      ArrowLeft: (index - 1 + tabs.length) % tabs.length,
      Home: 0,
      End: tabs.length - 1,
    }
    const next = moves[event.key]
    if (next === undefined) return
    event.preventDefault()
    const target = tabs[next]
    if (target !== undefined) {
      onChange(target.id)
      document.getElementById(tabId(target.id))?.focus()
    }
  }

  return (
    <div className="flex flex-col gap-4">
      <div
        role="tablist"
        aria-label={label}
        onKeyDown={onKeyDown}
        className="bg-surface rounded-pill shadow-card flex w-fit max-w-full gap-1 overflow-x-auto p-1"
      >
        {tabs.map((tab) => {
          const active = tab.id === value
          return (
            <button
              key={tab.id}
              id={tabId(tab.id)}
              type="button"
              role="tab"
              aria-selected={active}
              aria-controls={panelId(tab.id)}
              tabIndex={active ? 0 : -1}
              className={cn(
                'rounded-pill px-4 py-1.5 text-sm font-semibold whitespace-nowrap transition-colors',
                active ? 'bg-ink text-ink-foreground' : 'text-muted-foreground hover:text-foreground',
              )}
              onClick={() => {
                onChange(tab.id)
              }}
            >
              {tab.label}
            </button>
          )
        })}
      </div>
      <div role="tabpanel" id={panelId(value)} aria-labelledby={tabId(value)} className="flex flex-col gap-4">
        {children}
      </div>
    </div>
  )
}
