export type DiffLayout = 'unified' | 'split' | 'raw'
export type RowKind = 'plain' | 'context' | 'added' | 'removed' | 'header'
export interface Row { kind: RowKind; left: string | null; right: string | null; raw: string }

export function patchChoices(text: string, lines: boolean): { id: number; label: string }[] {
  const choices: { id: number; label: string }[] = []
  let hunk = 0
  for (const [index, label] of text.split('\n').entries()) {
    if (label.startsWith('@@ -')) {
      hunk += 1
      if (!lines) choices.push({ id: hunk, label })
    } else if (hunk && lines && /^[+-]/.test(label)) {
      choices.push({ id: index + 1, label })
    }
  }
  return choices
}

export function diffRows(text: string, layout: DiffLayout, patch = true): Row[] {
  const lines = text.split('\n')
  const rows: Row[] = []
  let inHunk = false
  for (let index = 0; index < lines.length; index += 1) {
    const line = lines[index]
    if (line.startsWith('diff --git ') || line.startsWith('Index: ')) inHunk = false
    if (patch && line.startsWith('@@ ')) {
      inHunk = true
      rows.push({ kind: 'header', left: line, right: null, raw: line })
      continue
    }
    if (inHunk && line.startsWith('-') && layout === 'split') {
      const deleted: string[] = []
      const added: string[] = []
      while (index < lines.length && lines[index].startsWith('-')) deleted.push(lines[index++])
      while (index < lines.length && lines[index].startsWith('+')) added.push(lines[index++])
      for (let pair = 0; pair < Math.max(deleted.length, added.length); pair += 1) {
        rows.push({
          kind: deleted[pair] ? 'removed' : 'added',
          left: deleted[pair]?.slice(1) ?? null,
          right: added[pair]?.slice(1) ?? null,
          raw: '',
        })
      }
      index -= 1
      continue
    }
    const kind = !inHunk ? 'plain' : line.startsWith('+') ? 'added'
      : line.startsWith('-') ? 'removed' : line.startsWith(' ') ? 'context' : 'plain'
    const content = ['added', 'removed', 'context'].includes(kind) ? line.slice(1) : line
    rows.push({ kind, raw: line, left: kind === 'added' ? null : content,
      right: kind === 'removed' || kind === 'plain' ? null : content })
  }
  return rows
}

export function copyDiffRows(rows: Row[], start: number, end: number, side: 'raw' | 'left' | 'right'): string {
  const selected = rows.slice(Math.min(start, end), Math.max(start, end) + 1)
  return selected.flatMap(row => {
    if (side === 'raw') return [row.raw]
    if (row.kind === 'plain' || row.kind === 'header') return []
    const line = row[side]
    return line === null ? [] : [line]
  }).join('\n')
}

export function findHunk(rows: Row[], current: number, backwards: boolean): number {
  if (backwards) {
    for (let index = current - 1; index >= 0; index -= 1) {
      if (rows[index]?.kind === 'header') return index
    }
    return -1
  }
  return rows.findIndex((row, index) => index > current && row.kind === 'header')
}
