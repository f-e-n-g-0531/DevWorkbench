import { describe, expect, it } from 'vitest'
import type { GitReference } from './protocol'
import { reconcileHistoryBranches, referenceRows } from './referenceTree'

function ref(name: string, pinned = false): GitReference {
  return { name, pinned, hidden: false, revision: 'a'.repeat(40), symbolic: false, annotated: false, upstream: '', upstream_distance: null }
}

const pinned = ref('refs/remotes/origin/release/main', true)
const refs = [ref('refs/tags/release/v1'), ref('refs/remotes/origin/feature/login'),
  ref('refs/heads/main'), ref('refs/heads/feature/login'), ref('refs/heads/Feature/login'), pinned]

function names(search: string, pinnedOnly: boolean, ...toggled: string[]) {
  return referenceRows(refs, search, pinnedOnly, new Set(toggled), 150).rows.map(row =>
    row.kind === 'folder' ? row.key : row.item.name)
}

describe('History selection after a Git preference import', () => {
  const local = ref('refs/heads/topic')
  const remote = ref('refs/remotes/origin/topic')
  const selected = [local, remote].map(({ name, revision }) => ({ name, revision }))
  const hidden = { ...remote, hidden: true }

  it('retains the original branch snapshots and order, even when tips coincide', () => {
    expect(reconcileHistoryBranches(selected, [remote, local])).toStrictEqual(selected)
    expect(reconcileHistoryBranches(selected, [hidden, local])).toStrictEqual([selected[0]])
    expect(reconcileHistoryBranches(selected, [hidden, { ...local, hidden: true }])).toEqual([])
  })

  it('pauses on missing, renamed, moved or symbolic tips before dropping hidden branches', () => {
    for (const snapshot of [[], [local], [local, { ...hidden, name: remote.name.toUpperCase() }],
      [local, { ...hidden, revision: 'b'.repeat(40) }], [local, { ...remote, symbolic: true }]]) {
      expect(reconcileHistoryBranches(selected, snapshot)).toEqual([])
    }
  })
})

describe('Git reference folders', () => {
  it('moves pinned branches to one flat section and defers closed sections', () => {
    expect(names('', false)).toEqual(['pinned', pinned.name, 'refs/heads/', 'refs/remotes/', 'refs/tags/'])
    expect(names('', true)).toEqual(['pinned', pinned.name])
    expect(names('login', true)).toEqual([])
  })

  it('keeps case-distinct folders separate, orders folders before leaves and preserves identities', () => {
    expect(names('', false, 'pinned', 'refs/heads/', 'refs/heads/feature/')).toEqual([
      'pinned', 'refs/heads/', 'refs/heads/Feature/', 'refs/heads/feature/', 'refs/heads/feature/login',
      'refs/heads/main', 'refs/remotes/', 'refs/tags/',
    ])
    expect(names('login', false, 'refs/heads/Feature/')).toEqual([
      'refs/heads/', 'refs/heads/Feature/', 'refs/heads/feature/', 'refs/heads/feature/login',
      'refs/remotes/', 'refs/remotes/origin/', 'refs/remotes/origin/feature/', 'refs/remotes/origin/feature/login',
    ])
    expect(names('v1', false)).toEqual(['refs/tags/', 'refs/tags/release/', 'refs/tags/release/v1'])
  })

  it('pages only visible rows without losing the last item or mutating input order', () => {
    const items = Array.from({ length: 150 }, (_, i) => ref(`refs/heads/${150 - i}`))
    const first = referenceRows(items, '', false, new Set(['refs/heads/']), 150)
    const all = referenceRows(items, '', false, new Set(['refs/heads/']), 300)
    expect(first.more).toBe(true)
    expect(first.rows).toEqual(all.rows.slice(0, 150))
    expect(all.more).toBe(false)
    expect(all.rows).toHaveLength(151)
    expect(items[0].name).toBe('refs/heads/150')
  })

  it('bounds folder depth but retains the full original reference', () => {
    const item = ref(`refs/heads/${'x/'.repeat(1000)}end`)
    const result = referenceRows([item], 'end', false, new Set(), 150)
    expect(result.rows.length).toBeLessThan(20)
    expect(result.rows.at(-1)).toMatchObject({ kind: 'reference', item })
    expect(result.more).toBe(false)
  })

  it('keeps upstream details attached to the full reference when pinned or filtered', () => {
    const item: GitReference = {
      ...ref('refs/heads/feature/login', true),
      upstream: 'refs/remotes/origin/feature/login',
      upstream_distance: { status: 'known', ahead: 2, behind: 3 },
    }
    for (const [search, pinnedOnly] of [['', true], ['login', false]] as const) {
      const { rows } = referenceRows([item], search, pinnedOnly, new Set(), 150)
      const leaf = rows.at(-1)
      expect(leaf?.kind === 'reference' && leaf.item).toBe(item)
    }
  })
})
