import { expect, it } from 'vitest'
import { clipboardPaths } from './paths'

it('keeps repository-relative paths in selection order with platform line endings', () => {
  const paths = ['目录/a b.txt', 'z/@100%.txt']
  expect(clipboardPaths('D:/repo', paths, false)).toBe(paths.join('\r\n'))
  expect(clipboardPaths('/home/repo', paths, false)).toBe(paths.join('\n'))
})

it('formats drive paths, drive roots and network shares', () => {
  expect(clipboardPaths('C:/work/', ['文/件', 'z'], true)).toBe('C:\\work\\文\\件\r\nC:\\work\\z')
  expect(clipboardPaths('c:\\', ['a/b'], true)).toBe('c:\\a\\b')
  expect(clipboardPaths('\\\\server\\share', ['a/b'], true)).toBe('\\\\server\\share\\a\\b')
})

it('keeps POSIX file names and handles the root without doubling separators', () => {
  expect(clipboardPaths('/', ['a/b', 'a: b?'], true)).toBe('/a/b\n/a: b?')
  expect(clipboardPaths('/src/日本語/', ['a'], true)).toBe('/src/日本語/a')
})

it('maps the SVN working copy root only when the entire path is a dot', () => {
  expect(clipboardPaths('C:/repo', ['.'], false)).toBe('.')
  expect(clipboardPaths('C:/repo', ['.'], true)).toBe('C:\\repo')
  expect(clipboardPaths('/', ['.'], true)).toBe('/')
})

it('rejects the entire selection on ambiguous, absolute or multiline entries', () => {
  for (const full of [true, false]) {
    expect(clipboardPaths('/repo', [], full)).toBeNull()
    for (const path of ['', '/host', '..', 'a/../b', './a', 'a/.', 'a//b', 'a/', 'a\\b', 'a\rb', 'x\ny', '\x00', '\x85', '\u2028', '\u2029']) {
      expect(clipboardPaths('/repo', ['good', path], full)).toBeNull()
    }
    for (const path of ['C:/other', 'a:b', 'a./name', 'space ', 'a*', 'a?', 'a|b', '<x>', 'q"']) {
      expect(clipboardPaths('C:/repo', [path], full)).toBeNull()
    }
  }
})

it('does not build full paths from incomplete, unsafe or non-local roots', () => {
  for (const root of ['', 'relative', 'C:drive', 'https://example.test', '\\\\server', '/a/../b', '/a\nb']) {
    expect(clipboardPaths(root, ['a'], true)).toBeNull()
    expect(clipboardPaths(root, ['a'], false)).toBe('a')
  }
})
