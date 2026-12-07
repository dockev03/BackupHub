import type { ComponentProps, ReactNode } from 'react'
import { cn } from '@/lib/utils'

export const inputClass =
  'bg-surface text-foreground focus-visible:ring-ring w-full rounded-xl border px-3 py-2.5 text-base outline-none focus-visible:ring-2 sm:text-sm'

export function Field({ label, id, ...props }: { label: string; id: string } & ComponentProps<'input'>) {
  return (
    <div className="flex flex-col gap-1.5">
      <label htmlFor={id} className="text-sm font-medium">
        {label}
      </label>
      <input id={id} className={inputClass} {...props} />
    </div>
  )
}

export function PrimaryButton({ className, ...props }: ComponentProps<'button'>) {
  return (
    <button
      type="submit"
      className={cn(
        'bg-accent text-accent-foreground rounded-pill px-5 py-3 text-sm font-semibold transition-opacity disabled:opacity-60',
        className,
      )}
      {...props}
    />
  )
}

export function FormMessage({ tone, children }: { tone: 'error' | 'info'; children: ReactNode }) {
  return (
    <p
      role={tone === 'error' ? 'alert' : 'status'}
      className={cn(
        'rounded-xl px-3 py-2 text-sm',
        tone === 'error' ? 'bg-danger-soft text-danger' : 'bg-surface-2 text-foreground',
      )}
    >
      {children}
    </p>
  )
}
