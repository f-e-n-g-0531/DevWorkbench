import { expect, test } from 'vitest'
import { buildCommitGraph } from './CommitGraph'
import type { HistoryItem } from './protocol'

function commit(id: string, ...parents: string[]): HistoryItem {
  return { id, parents, author: '', date: '', message: '', revision_lookup: false }
}

test('a later page connects loaded parents and joins the two sides of a merge', () => {
  const first = [commit('merge', 'main', 'topic'), commit('main', 'base')]
  const partial = buildCommitGraph(first)
  expect(partial.rows[0].merge).toBe(true)
  expect(partial.rows[0].edges.map(edge => edge.to)).toEqual([0])
  expect(partial.rows[1].edges).toMatchObject([{ incoming: true, from: 0 }])

  const full = buildCommitGraph([...first, commit('topic', 'base'), commit('base', 'outside')])
  expect(full.rows.map(row => row.node.column)).toEqual([0, 0, 1, 0])
  expect(full.rows[0].edges.map(edge => edge.to)).toEqual([0, 1])
  expect(full.rows[2].edges.at(-1)).toMatchObject({ from: 1, to: 0, joins: true })
  expect(full.rows[3].edges).toMatchObject([{ incoming: true, from: 0 }])
})
