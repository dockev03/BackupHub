import { motion, type HTMLMotionProps } from 'framer-motion'
import type { ComponentProps, ReactNode } from 'react'
import { cardEnter, cardStagger, easeOutSoft } from '@/lib/motion'
import { cn } from '@/lib/utils'

export interface CardProps extends HTMLMotionProps<'article'> {
  /** Position in the bento grid, used to stagger the entrance animation. */
  index?: number
}

/** Bento card: surface, 26 px radius, 22 px padding, soft shadow, lifts 5 px on hover. */
export function Card({ className, index = 0, ...props }: CardProps) {
  return (
    <motion.article
      initial={cardEnter.initial}
      animate={cardEnter.animate}
      transition={{ duration: 0.6, ease: easeOutSoft, delay: index * cardStagger }}
      whileHover={{ y: -5, transition: { duration: 0.25, ease: easeOutSoft } }}
      className={cn(
        'bg-card text-card-foreground relative overflow-hidden rounded-card p-[22px] shadow-card transition-shadow duration-250 hover:shadow-hover',
        className,
      )}
      {...props}
    />
  )
}

export function CardHeader({
  title,
  action,
  className,
}: {
  title: ReactNode
  action?: ReactNode
  className?: string
}) {
  return (
    <div className={cn('mb-3.5 flex items-start justify-between gap-2.5', className)}>
      <h3 className="text-base leading-tight font-semibold tracking-[-0.01em]">{title}</h3>
      {action}
    </div>
  )
}

export function CardContent({ className, ...props }: ComponentProps<'div'>) {
  return <div className={cn(className)} {...props} />
}
