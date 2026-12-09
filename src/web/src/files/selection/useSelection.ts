import { useCallback, useMemo, useState } from 'react'
import type { PathStyle } from '../paths'
import { addItem, removeItem, stateOf, type SelectedItem, type SelectionState } from './selection'

export interface Selection {
  items: readonly SelectedItem[]
  /** Selects the item, or unselects it when it was selected itself; an item covered by a folder is left alone. */
  toggle: (item: SelectedItem) => void
  remove: (path: string) => void
  clear: () => void
  stateOf: (path: string) => SelectionState
}

/** The selection of a browsing session: lives as long as its owner, whatever folder is shown. */
export function useSelection(style: PathStyle): Selection {
  const [items, setItems] = useState<readonly SelectedItem[]>([])
  const toggle = useCallback(
    (item: SelectedItem) => {
      setItems((current) =>
        stateOf(current, item.path, style) === 'selected'
          ? removeItem(current, item.path, style)
          : addItem(current, item, style),
      )
    },
    [style],
  )
  const remove = useCallback(
    (path: string) => {
      setItems((current) => removeItem(current, path, style))
    },
    [style],
  )
  const clear = useCallback(() => {
    setItems([])
  }, [])
  return useMemo(
    () => ({ items, toggle, remove, clear, stateOf: (path: string) => stateOf(items, path, style) }),
    [items, toggle, remove, clear, style],
  )
}
