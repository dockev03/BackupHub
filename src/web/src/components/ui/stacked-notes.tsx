import { Clock } from 'lucide-react'
import type { ReactNode } from 'react'
import { cn } from '@/lib/utils'

export interface StackedNote {
  id: string
  title: ReactNode
  when?: ReactNode
  tag?: ReactNode
}

const layers = [
  'top-[22px] -translate-y-2.5 scale-92 opacity-60 group-hover:-translate-y-[62px]',
  'top-[30px] -translate-y-[5px] scale-96 opacity-85 group-hover:-translate-y-8',
  'top-10',
] as const

/** Three cards stacked in perspective; the back ones unfold on hover. Shows the last three notes. */
export function StackedNotes({ notes }: { notes: readonly StackedNote[] }) {
  const visible = notes.slice(-3)
  const offset = layers.length - visible.length
  return (
    <div className="group relative mt-1.5 h-[150px]">
      {visible.map((note, i) => {
        const front = i === visible.length - 1
        return (
          <div
            key={note.id}
            className={cn(
              'bg-surface absolute inset-x-0 rounded-[18px] border px-3.5 py-3 shadow-card transition-all duration-300',
              layers[i + offset],
            )}
          >
            {front && note.when !== undefined && (
              <span className="text-muted-foreground inline-flex items-center gap-1.5 rounded-pill border px-2 py-0.5 text-[10.5px]">
                <Clock aria-hidden className="size-3" />
                {note.when}
              </span>
            )}
            <b
              className={cn(
                'my-2 block text-[13px] leading-snug transition-opacity duration-300',
                !front && 'opacity-0 group-hover:opacity-100',
              )}
            >
              {note.title}
            </b>
            {front && note.tag !== undefined && (
              <span className="text-muted-foreground flex items-center gap-1.5 text-[11px] before:size-[7px] before:rounded-full before:bg-warning before:content-['']">
                {note.tag}
              </span>
            )}
          </div>
        )
      })}
    </div>
  )
}
