import { useEffect, useId, useRef, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { cn } from '@/lib/utils'

const focusable =
  'a[href], button:not([disabled]), textarea:not([disabled]), input:not([disabled]), select:not([disabled]), [tabindex]:not([tabindex="-1"])'

/**
 * Modal dialog (no dependency): focus moves in and stays in (Tab wraps), Escape and the backdrop close it unless
 * `busy`, and focus goes back to what opened it. The page behind is hidden from screen readers while it is open.
 */
export function Dialog({
  title,
  onClose,
  busy = false,
  children,
  className,
}: {
  title: string
  onClose: () => void
  busy?: boolean
  children: ReactNode
  className?: string
}) {
  const titleId = useId()
  const panel = useRef<HTMLDivElement>(null)

  useEffect(() => {
    const opener = document.activeElement instanceof HTMLElement ? document.activeElement : null
    const first = panel.current?.querySelector<HTMLElement>(focusable)
    ;(first ?? panel.current)?.focus()
    return () => {
      opener?.focus()
    }
  }, [])

  function onKeyDown(event: React.KeyboardEvent) {
    if (event.key === 'Escape' && !busy) {
      event.stopPropagation()
      onClose()
      return
    }
    if (event.key !== 'Tab' || panel.current === null) return
    const items = [...panel.current.querySelectorAll<HTMLElement>(focusable)]
    const firstItem = items[0]
    const lastItem = items[items.length - 1]
    if (firstItem === undefined || lastItem === undefined) {
      event.preventDefault()
    } else if (event.shiftKey && document.activeElement === firstItem) {
      event.preventDefault()
      lastItem.focus()
    } else if (!event.shiftKey && document.activeElement === lastItem) {
      event.preventDefault()
      firstItem.focus()
    }
  }

  return createPortal(
    <div
      className="fixed inset-0 z-50 grid place-items-center bg-black/50 p-4"
      onMouseDown={(event) => {
        if (event.target === event.currentTarget && !busy) onClose()
      }}
    >
      <div
        ref={panel}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        tabIndex={-1}
        onKeyDown={onKeyDown}
        className={cn(
          'bg-card text-card-foreground rounded-card shadow-hover max-h-[90vh] w-full max-w-[640px] overflow-y-auto p-[22px] outline-none',
          className,
        )}
      >
        <h2 id={titleId} className="mb-3 text-lg font-bold tracking-tight">
          {title}
        </h2>
        {children}
      </div>
    </div>,
    document.body,
  )
}
