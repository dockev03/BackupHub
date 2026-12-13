/** The item at `index`; the test fails with a clear message when the list is shorter. */
export function at<T>(items: readonly T[], index: number): T {
  const item = items[index]
  if (item === undefined) throw new Error(`No item at ${String(index)} in a list of ${String(items.length)}`)
  return item
}
