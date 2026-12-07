/** Shared motion settings (docs/DESIGN-SYSTEM.md, section Mouvement). */
export const easeOutSoft = [0.2, 0.8, 0.2, 1] as const

export const cardEnter = {
  initial: { opacity: 0, y: 14 },
  animate: { opacity: 1, y: 0 },
}

export const cardStagger = 0.05
