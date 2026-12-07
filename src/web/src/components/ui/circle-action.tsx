import type { ComponentProps } from 'react'
import { cn } from '@/lib/utils'

/** 32 px outlined round button (+, ↗) used in card headers. Inverts to ink on hover. */
export function CircleAction({ className, type = 'button', ...props }: ComponentProps<'button'>) {
  return (
    <button
      type={type}
      className={cn(
        'text-muted-foreground grid size-8 flex-none place-items-center rounded-pill border transition-colors duration-200',
        'hover:border-ink hover:bg-ink hover:text-ink-foreground',
        className,
      )}
      {...props}
    />
  )
}
