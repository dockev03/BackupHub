import { describe, expect, it } from 'vitest'
import { addItem, removeItem, stateOf, type SelectedItem } from './selection'

const dir = (path: string): SelectedItem => ({
  path,
  name: path.split(/[\\/]/).pop() ?? path,
  type: 'directory',
})
const file = (path: string): SelectedItem => ({ path, name: path.split(/[\\/]/).pop() ?? path, type: 'file' })

describe('selection', () => {
  it('adds an item once and tells it is selected', () => {
    const items = addItem(addItem([], file('/srv/a.txt'), 'posix'), file('/srv/a.txt'), 'posix')

    expect(items).toHaveLength(1)
    expect(stateOf(items, '/srv/a.txt', 'posix')).toBe('selected')
    expect(stateOf(items, '/srv/b.txt', 'posix')).toBe('none')
  })

  it('lets a selected folder cover everything below it, and leaves the list as it was when adding a covered path', () => {
    const items = addItem([], dir('/srv/data'), 'posix')

    expect(stateOf(items, '/srv/data/logs/a.log', 'posix')).toBe('covered')
    expect(stateOf(items, '/srv/database', 'posix')).toBe('none')
    expect(addItem(items, file('/srv/data/a.txt'), 'posix')).toBe(items)
  })

  it('absorbs the items below a folder that is selected afterwards', () => {
    let items = addItem([], file('/srv/data/a.txt'), 'posix')
    items = addItem(items, file('/srv/other.txt'), 'posix')
    items = addItem(items, dir('/srv/data'), 'posix')

    expect(items.map((item) => item.path)).toEqual(['/srv/other.txt', '/srv/data'])
  })

  it('does not let a link stand for what is below it (it is never followed)', () => {
    const link: SelectedItem = { path: '/srv/link', name: 'link', type: 'symlink' }

    expect(stateOf([link], '/srv/link/x', 'posix')).toBe('none')
  })

  it('removes one item', () => {
    const items = addItem(addItem([], file('/srv/a'), 'posix'), file('/srv/b'), 'posix')

    expect(removeItem(items, '/srv/a', 'posix').map((item) => item.path)).toEqual(['/srv/b'])
  })

  it('ignores case on Windows only', () => {
    const items = addItem([], dir('C:\\Data'), 'windows')

    expect(stateOf(items, 'c:\\data\\X.txt', 'windows')).toBe('covered')
    expect(stateOf(addItem([], dir('/Data'), 'posix'), '/data/x', 'posix')).toBe('none')
    expect(removeItem(items, 'c:\\DATA', 'windows')).toHaveLength(0)
  })
})
