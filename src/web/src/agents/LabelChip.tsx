import type { LabelRef } from './agentsApi'
import { labelColorVar } from './labelColors'

/** A group or a tag: its colour as a dot (design token), its name in the text colour. */
export function LabelChip({ label }: { label: Pick<LabelRef, 'name' | 'color'> }) {
  return (
    <span className="bg-surface-2 inline-flex max-w-full items-center gap-1.5 rounded-pill border px-2.5 py-0.5 text-xs">
      <span
        aria-hidden
        className="size-2 shrink-0 rounded-full"
        style={{ backgroundColor: labelColorVar(label.color) }}
      />
      <span className="truncate">{label.name}</span>
    </span>
  )
}
