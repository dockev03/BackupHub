/** The closed palette of the API (`AgentLabel.Colors`), each a `--label-<key>` design token. */
export const labelColors = ['gray', 'orange', 'red', 'green', 'teal', 'blue', 'violet', 'pink'] as const

export type LabelColor = (typeof labelColors)[number]

/** The CSS colour of a label; a key this front does not know (newer server) falls back to gray. */
export function labelColorVar(color: string): string {
  return `var(--label-${(labelColors as readonly string[]).includes(color) ? color : 'gray'})`
}
