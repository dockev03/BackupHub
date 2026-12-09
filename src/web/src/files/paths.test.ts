import { describe, expect, it } from 'vitest'
import { breadcrumb, isWithin, joinPath, parentPath, pathStyle, rootOf, samePath } from './paths'

describe('paths on Linux', () => {
  const roots = ['/srv', '/home/alice/docs']

  it('joins a name to a folder, to the filesystem root and to the list of roots', () => {
    expect(joinPath('/srv', 'data', 'posix')).toBe('/srv/data')
    expect(joinPath('/', 'srv', 'posix')).toBe('/srv')
    expect(joinPath('', '/srv', 'posix')).toBe('/srv')
  })

  it('tells what is inside a folder on a segment boundary and by exact case', () => {
    expect(isWithin('/srv/data', '/srv', 'posix')).toBe(true)
    expect(isWithin('/srv', '/srv/', 'posix')).toBe(true)
    expect(isWithin('/srv2', '/srv', 'posix')).toBe(false)
    expect(isWithin('/SRV/data', '/srv', 'posix')).toBe(false)
    expect(samePath('/srv/', '/srv', 'posix')).toBe(true)
  })

  it('finds the deepest root and the parent folder, which is the list of roots above a root', () => {
    expect(rootOf('/srv/a/b', ['/srv', '/srv/a'], 'posix')).toBe('/srv/a')
    expect(rootOf('/etc', roots, 'posix')).toBeUndefined()
    expect(parentPath('/srv/data/logs', roots, 'posix')).toBe('/srv/data')
    expect(parentPath('/srv/data', roots, 'posix')).toBe('/srv')
    expect(parentPath('/srv', roots, 'posix')).toBe('')
    expect(parentPath('', roots, 'posix')).toBe('')
    expect(parentPath('/etc/x', roots, 'posix')).toBe('')
    expect(parentPath('/x', ['/'], 'posix')).toBe('/')
  })

  it('builds the trail from the root down', () => {
    expect(breadcrumb('/srv/data/logs', roots, 'posix')).toEqual([
      { label: '/srv', path: '/srv' },
      { label: 'data', path: '/srv/data' },
      { label: 'logs', path: '/srv/data/logs' },
    ])
    expect(breadcrumb('/srv', roots, 'posix')).toEqual([{ label: '/srv', path: '/srv' }])
    expect(breadcrumb('', roots, 'posix')).toEqual([])
    expect(breadcrumb('/etc', roots, 'posix')).toEqual([{ label: '/etc', path: '/etc' }])
  })
})

describe('paths on Windows', () => {
  const roots = ['C:\\Users\\alice', 'D:\\']

  it('picks the style from the OS the agent reports', () => {
    expect(pathStyle('windows')).toBe('windows')
    expect(pathStyle('linux')).toBe('posix')
    expect(pathStyle('macos')).toBe('posix')
  })

  it('does not double the separator after a drive root', () => {
    expect(joinPath('D:\\', 'data', 'windows')).toBe('D:\\data')
    expect(joinPath('C:\\Users', 'alice', 'windows')).toBe('C:\\Users\\alice')
  })

  it('ignores case', () => {
    expect(isWithin('c:\\users\\ALICE\\Docs', 'C:\\Users\\alice', 'windows')).toBe(true)
    expect(isWithin('C:\\Users\\alice2', 'C:\\Users\\alice', 'windows')).toBe(false)
    expect(samePath('D:\\', 'd:', 'windows')).toBe(true)
  })

  it('walks up to a drive root and then to the list of roots', () => {
    expect(parentPath('D:\\data', roots, 'windows')).toBe('D:\\')
    expect(parentPath('D:\\', roots, 'windows')).toBe('')
    expect(parentPath('C:\\Users\\alice\\Docs\\x', roots, 'windows')).toBe('C:\\Users\\alice\\Docs')
  })

  it('builds the trail below a drive root', () => {
    expect(breadcrumb('D:\\data\\x', roots, 'windows')).toEqual([
      { label: 'D:\\', path: 'D:\\' },
      { label: 'data', path: 'D:\\data' },
      { label: 'x', path: 'D:\\data\\x' },
    ])
  })
})
