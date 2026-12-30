import type { BranchReference, GitReference } from './protocol'

// Check every original tip, including those now hidden. An empty result pauses the
// existing selection; it must never be treated as an unrestricted history request.
export function reconcileHistoryBranches(selected: BranchReference[], refs: GitReference[]) {
  const live = new Map(refs.filter(item => !item.symbolic).map(item => [item.name, item]))
  const remaining: BranchReference[] = []
  for (const branch of selected) {
    const current = live.get(branch.name)
    if (!current || current.revision !== branch.revision) return []
    if (!current.hidden) remaining.push(branch)
  }
  return remaining
}

const sections = ['pinned', 'local', 'remote', 'tags'] as const
type Section = typeof sections[number]
export type ReferenceRow =
  | { kind: 'folder'; key: string; section: Section; label: string; depth: number; expanded: boolean }
  | { kind: 'reference'; item: GitReference; depth: number }

function compareNames(left: string, right: string) {
  const a = left.toLowerCase(), b = right.toLowerCase()
  return a < b ? -1 : a > b ? 1 : left < right ? -1 : left > right ? 1 : 0
}

// Only group the immediate children of open folders. Keep full, original refs for every action.
export function referenceRows(items: GitReference[], search: string, pinnedOnly: boolean,
  toggled: ReadonlySet<string>, limit: number) {
  const groups = new Map<Section, GitReference[]>()
  for (const item of items) {
    if (!item.name.toLowerCase().includes(search)) continue
    const section = item.pinned ? 'pinned' : item.name.startsWith('refs/heads/') ? 'local'
      : item.name.startsWith('refs/remotes/') ? 'remote' : 'tags'
    if (pinnedOnly && section !== 'pinned') continue
    const group = groups.get(section)
    if (group) group.push(item)
    else groups.set(section, [item])
  }

  const rows: ReferenceRow[] = []
  function folder(section: Section, prefix: string, label: string, depth: number, entries: GitReference[]) {
    const key = prefix || section
    const expanded = (search !== '' || pinnedOnly || section === 'pinned') !== toggled.has(key)
    rows.push({ kind: 'folder', key, section, label, depth, expanded })
    if (!expanded || rows.length > limit) return
    const children = new Map<string, GitReference[]>()
    const leaves: GitReference[] = []
    for (const entry of entries) {
      // Extremely deep ref names stay accessible as full leaves without unbounded recursion.
      const slash = section === 'pinned' || depth >= 16 ? -1 : entry.name.indexOf('/', prefix.length)
      if (slash < 0) {
        leaves.push(entry)
        continue
      }
      const part = entry.name.slice(prefix.length, slash)
      const child = children.get(part)
      if (child) child.push(entry)
      else children.set(part, [entry])
    }
    for (const part of [...children.keys()].sort(compareNames)) {
      folder(section, `${prefix}${part}/`, part, depth + 1, children.get(part)!)
      if (rows.length > limit) return
    }
    for (const item of leaves.sort((a, b) => compareNames(a.name, b.name))) {
      rows.push({ kind: 'reference', item, depth: depth + 1 })
      if (rows.length > limit) return
    }
  }
  const prefixes = { pinned: '', local: 'refs/heads/', remote: 'refs/remotes/', tags: 'refs/tags/' }
  for (const section of sections) {
    const entries = groups.get(section)
    if (entries) folder(section, prefixes[section], '', 0, entries)
    if (rows.length > limit) break
  }
  return { rows: rows.slice(0, limit), more: rows.length > limit }
}
