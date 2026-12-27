import { describe, expect, it } from 'vitest'
import { diffRows, findHunk, patchChoices } from './diff'

describe('diff rows', () => {
  const patch = '--- a/sample\n+++ b/sample\n@@ -1,2 +1,2 @@\n-old\n+new\n same\n@@ -15 +15 @@\n-x\n+y'
  it('aligns additions and removals after a hunk header', () => {
    const rows = diffRows(patch, 'split')
    expect(rows[1]).toMatchObject({ kind: 'plain', left: '+++ b/sample' })
    expect(rows[3]).toMatchObject({ kind: 'removed', left: 'old', right: 'new' })
    expect(rows[4]).toMatchObject({ kind: 'context', left: 'same', right: 'same' })
  })
  it('jumps between hunks in both directions', () => {
    const rows = diffRows(patch, 'unified')
    expect(findHunk(rows, 2, false)).toBe(6)
    expect(findHunk(rows, 6, true)).toBe(2)
    expect(findHunk(rows, 2, true)).toBe(-1)
  })
  it('preserves raw content and file headers', () => {
    const rows = diffRows(patch, 'raw')
    expect(rows.map(row => row.raw).join('\n')).toBe(patch)
  })
  it('identifies exact changed lines across hunks without selecting headers', () => {
    expect(patchChoices(patch, true).map(choice => choice.id)).toEqual([4, 5, 8, 9])
    expect(patchChoices(patch, false).map(choice => choice.id)).toEqual([1, 2])
  })
})
