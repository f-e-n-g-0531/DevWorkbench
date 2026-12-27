import { useEffect, useMemo, useRef, useState } from 'react'
import { diffRows, findHunk, type DiffLayout } from './diff'
import type { Diff } from './protocol'

const lineHeight = 20
const buffer = 15

export function DiffView({ diff, layout }: { diff: Diff; layout: DiffLayout }) {
  const view = useRef<HTMLDivElement>(null)
  const [range, setRange] = useState({ first: 0, count: 40 })
  const rows = useMemo(() => diffRows(diff.text, layout), [diff.text, layout])
  useEffect(() => {
    const element = view.current
    if (!element) return
    const update = () => setRange({
      first: Math.max(0, Math.floor(element.scrollTop / lineHeight) - buffer),
      count: Math.ceil(element.clientHeight / lineHeight) + buffer * 2,
    })
    element.scrollTop = 0
    element.addEventListener('scroll', update, { passive: true })
    const observer = new ResizeObserver(update)
    observer.observe(element)
    update()
    return () => {
      observer.disconnect()
      element.removeEventListener('scroll', update)
    }
  }, [rows])
  useEffect(() => {
    const jump = (event: KeyboardEvent) => {
      if (event.key !== 'F7' || document.querySelector('dialog[open]') || !view.current) return
      event.preventDefault()
      const line = Math.floor(view.current.scrollTop / lineHeight)
      const next = findHunk(rows, line, event.shiftKey)
      if (next >= 0) view.current.scrollTop = next * lineHeight
    }
    window.addEventListener('keydown', jump)
    return () => window.removeEventListener('keydown', jump)
  }, [rows])
  if (layout === 'raw') return <pre className="raw-diff">{diff.text}</pre>
  return <div className="diff-scroll" tabIndex={0} ref={view} aria-label={diff.encoding}>
    <div className="diff-spacer" style={{ height: rows.length * lineHeight }}>
      <div className="diff-lines" style={{ top: range.first * lineHeight }}>
        {rows.slice(range.first, range.first + range.count).map((row, index) =>
          <div className={'diff-line ' + (layout === 'split' ? 'split ' : '') + row.kind}
            key={range.first + index}>
            <span className="line-number">{range.first + index + 1}</span>
            {layout === 'split' ? <><code>{row.left}</code><code>{row.right}</code></>
              : <code>{row.raw}</code>}
          </div>)}
      </div>
    </div>
  </div>
}
