import { isWithin, samePath, type PathStyle } from '../paths'

export type SelectionItemType = 'file' | 'directory' | 'symlink' | 'other'

/** One selected source: an absolute path on the agent. */
export interface SelectedItem {
  path: string
  name: string
  type: SelectionItemType
}

export type SelectionState = 'selected' | 'covered' | 'none'

/** The selected folder that contains `path` (or is `path`): a folder stands for everything below it. */
function coverOf(items: readonly SelectedItem[], path: string, style: PathStyle): SelectedItem | undefined {
  return items.find((item) => item.type === 'directory' && isWithin(path, item.path, style))
}

/** `selected` for a path chosen itself, `covered` for one included by a selected folder above it. */
export function stateOf(items: readonly SelectedItem[], path: string, style: PathStyle): SelectionState {
  if (items.some((item) => samePath(item.path, path, style))) return 'selected'
  return coverOf(items, path, style) === undefined ? 'none' : 'covered'
}

/**
 * Adds an item. Nothing changes when it is already selected or covered; adding a folder absorbs the items below it, so the
 * selection never lists a path twice (once alone and once through its folder).
 */
export function addItem(
  items: readonly SelectedItem[],
  item: SelectedItem,
  style: PathStyle,
): readonly SelectedItem[] {
  if (stateOf(items, item.path, style) !== 'none') return items
  const kept =
    item.type === 'directory' ? items.filter((other) => !isWithin(other.path, item.path, style)) : items
  return [...kept, item]
}

export function removeItem(
  items: readonly SelectedItem[],
  path: string,
  style: PathStyle,
): readonly SelectedItem[] {
  return items.filter((item) => !samePath(item.path, path, style))
}
