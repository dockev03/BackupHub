import type { ReactNode } from 'react'
import { cn } from '@/lib/utils'

export interface PillNavItem {
  id: string
  label: ReactNode
  href: string
}

export interface PillNavProps {
  items: readonly PillNavItem[]
  activeId: string
  label: string
  className?: string
  /** Client-side navigation; without it the links are plain anchors. A modified click keeps its browser behavior. */
  onNavigate?: ((href: string) => void) | undefined
}

/** White pill container; the active item is an ink pill. */
export function PillNav({ items, activeId, label, className, onNavigate }: PillNavProps) {
  return (
    <nav
      aria-label={label}
      className={cn('bg-surface flex gap-1 overflow-x-auto rounded-pill p-1.5 shadow-card', className)}
    >
      {items.map((item) => {
        const active = item.id === activeId
        return (
          <a
            key={item.id}
            href={item.href}
            aria-current={active ? 'page' : undefined}
            onClick={(event) => {
              if (
                onNavigate &&
                event.button === 0 &&
                !event.metaKey &&
                !event.ctrlKey &&
                !event.shiftKey &&
                !event.altKey
              ) {
                event.preventDefault()
                onNavigate(item.href)
              }
            }}
            className={cn(
              'rounded-pill px-4 py-[9px] text-[13.5px] font-medium whitespace-nowrap transition-colors duration-200',
              active ? 'bg-ink text-ink-foreground' : 'text-muted-foreground hover:text-foreground',
            )}
          >
            {item.label}
          </a>
        )
      })}
    </nav>
  )
}
