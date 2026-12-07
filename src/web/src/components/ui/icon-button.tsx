import type { ComponentProps } from 'react'
import { cn } from '@/lib/utils'

export interface IconButtonProps extends ComponentProps<'button'> {
  /** Shows the accent alert dot (e.g. unread notifications). */
  alert?: boolean
}

/** 42 px round surface button with shadow and an optional accent alert dot. */
export function IconButton({
  className,
  alert = false,
  children,
  type = 'button',
  ...props
}: IconButtonProps) {
  return (
    <button
      type={type}
      className={cn(
        'bg-surface relative grid size-[42px] place-items-center rounded-pill shadow-card transition-transform duration-200 hover:-translate-y-0.5',
        className,
      )}
      {...props}
    >
      {children}
      {alert && (
        <span
          data-testid="icon-button-alert"
          className="bg-accent border-surface absolute top-2.5 right-[11px] size-2 rounded-full border-2"
        />
      )}
    </button>
  )
}
