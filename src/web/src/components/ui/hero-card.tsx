import type { ComponentProps, ReactNode } from 'react'
import { cn } from '@/lib/utils'
import { Card, CardHeader, type CardProps } from './card'

export interface HeroCardProps extends Omit<CardProps, 'title' | 'children'> {
  title: ReactNode
  action?: ReactNode
  /** Primary call to action rendered as a white pill. */
  cta?: ReactNode
  value: ReactNode
  caption?: ReactNode
}

/** The single accent card of a screen: gradient, white text, big figure at the bottom, translucent disc. */
export function HeroCard({ title, action, cta, value, caption, className, ...props }: HeroCardProps) {
  return (
    <Card
      className={cn(
        'from-accent-2 to-accent text-accent-foreground flex flex-col bg-linear-160/srgb [&_h3]:text-accent-foreground',
        'after:bg-accent-foreground/12 after:absolute after:-right-10 after:-bottom-15 after:size-45 after:rounded-full after:content-[""]',
        className,
      )}
      {...props}
    >
      <CardHeader title={title} action={action} />
      {cta}
      <div className="relative z-10 mt-auto flex items-end gap-2">
        <span className="text-[54px] leading-none font-medium tracking-[-0.04em] tabular-nums">{value}</span>
        {caption !== undefined && (
          <small className="max-w-[12ch] pb-1.5 text-[11px] leading-snug opacity-85">{caption}</small>
        )}
      </div>
    </Card>
  )
}

/** White pill button for the hero card. */
export function HeroAction({ className, type = 'button', ...props }: ComponentProps<'button'>) {
  return (
    <button
      type={type}
      className={cn(
        'bg-accent-foreground text-accent mt-3 inline-flex items-center gap-1.5 self-start rounded-pill px-3.5 py-2 text-[12.5px] font-semibold transition-transform duration-200 hover:scale-104',
        className,
      )}
      {...props}
    />
  )
}
