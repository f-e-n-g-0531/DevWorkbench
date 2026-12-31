import type { HistoryItem } from './protocol'

interface Lane {
  color: number
  column: number
}

interface Edge {
  from: number
  to: number
  color: number
  incoming: boolean
  joins?: boolean
}

interface GraphRow {
  node: Lane
  merge: boolean
  edges: Edge[]
}

const colors = [
  '#CF800B', '#BA9500', '#D2404B', '#629A27', '#268FBA', '#9E60B0', '#148F86',
  '#C84A81', '#5868CC', '#A27753', '#638D09', '#C66C3D', '#477BB7', '#7D8490',
]

export function buildCommitGraph(commits: HistoryItem[]) {
  const positions = new Map(commits.map((commit, index) => [commit.id, index]))
  const pending = new Map<string, Lane>()
  const occupied = new Set<number>()
  let nextColor = 0
  let lastColumn = 0

  function freeColumn(start: number) {
    let column = start
    while (occupied.has(column)) column++
    return column
  }

  const rows = commits.map((commit, index): GraphRow => {
    const node = pending.get(commit.id) ?? { column: freeColumn(0), color: nextColor++ }
    const edges: Edge[] = [...pending.values()].map(lane => ({
      from: lane.column, to: lane.column, color: lane.color, incoming: true,
    }))
    pending.delete(commit.id)
    occupied.delete(node.column)
    lastColumn = Math.max(lastColumn, node.column)
    const parents = commit.parents ?? []

    parents.forEach((parent, parentIndex) => {
      // A filtered or unfinished page can omit parents. A lane is only connected to a row we can identify.
      if ((positions.get(parent) ?? -1) <= index) return
      const existing = pending.get(parent)
      const lane = existing ?? {
        column: parentIndex === 0 ? node.column : freeColumn(node.column + 1),
        color: parentIndex === 0 ? node.color : nextColor++,
      }
      pending.set(parent, lane)
      occupied.add(lane.column)
      lastColumn = Math.max(lastColumn, lane.column)
      edges.push({
        from: node.column, to: lane.column, color: lane.color, incoming: false,
        joins: Boolean(existing),
      })
    })
    return { node, merge: parents.length > 1, edges }
  })

  const spacing = Math.min(12, 144 / Math.max(1, lastColumn))
  return { rows, spacing, width: 18 + lastColumn * spacing }
}

export function CommitGraph({ row, width, spacing }: { row: GraphRow; width: number; spacing: number }) {
  const x = (column: number) => 9 + column * spacing
  const paths = new Map<number, string>()
  for (const edge of row.edges) {
    const start = x(edge.from)
    const end = x(edge.to)
    const d = edge.incoming
      ? `M${start} 0V50`
      : start === end
        ? `M${start} 50V100`
        : `M${start} 50C${start} 50 ${end} 50 ${end} 65${edge.joins ? '' : 'V100'}`
    const color = edge.color % colors.length
    const continues = edge.incoming && edge.to !== row.node.column ? `M${end} 50V100` : ''
    paths.set(color, (paths.get(color) ?? '') + d + continues)
  }

  return <div className="commit-graph" aria-hidden="true" style={{ width }}>
    <svg viewBox={`0 0 ${width} 100`} preserveAspectRatio="none" focusable="false">
      {[...paths].map(([color, d]) => <path key={color} d={d} fill="none" stroke={colors[color]}
        strokeWidth="1.25" vectorEffect="non-scaling-stroke" />)}
    </svg>
    <span className={row.merge ? 'commit-graph-node merge' : 'commit-graph-node'}
      style={{ left: x(row.node.column), borderColor: colors[row.node.color % colors.length] }} />
  </div>
}
