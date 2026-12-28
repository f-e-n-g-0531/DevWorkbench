import { useEffect, useMemo, useRef, useState } from 'react'
import { copyDiffRows, diffRows, findHunk, type DiffLayout } from './diff'
import { api, type Diff, type DiffSource, type TextEncoding } from './protocol'

const lineHeight = 20
const buffer = 15
const encodings: [TextEncoding, string][] = [
  ['auto', 'Auto'], ['utf8', 'UTF-8'], ['utf16Le', 'UTF-16LE'], ['utf16Be', 'UTF-16BE'],
  ['utf32Le', 'UTF-32LE'], ['utf32Be', 'UTF-32BE'], ['gb18030', 'GBK / GB18030'],
]

type Translate = (zh: string, en: string) => string
const english: Translate = (_zh, en) => en

export function EncodingSelect({ value, onChange, disabled, t }: {
  value: TextEncoding; onChange: (encoding: TextEncoding) => void; disabled?: boolean; t: Translate
}) {
  return <label>{t('文本编码', 'Text encoding')} <select value={value} disabled={disabled}
    onChange={event => onChange(event.target.value as TextEncoding)}>
    {encodings.map(([value, label]) => <option key={value} value={value}>
      {value === 'auto' ? t('自动', label) : label}
    </option>)}
  </select></label>
}

export function DiffView({ diff, layout, t = english, patch = true, repositoryId, source }: {
  diff: Diff; layout: DiffLayout; t?: Translate; patch?: boolean; repositoryId?: string; source?: DiffSource
}) {
  const view = useRef<HTMLDivElement>(null)
  const [range, setRange] = useState({ first: 0, count: 40 })
  const [encoding, setEncoding] = useState<TextEncoding>('auto')
  const [decoded, setDecoded] = useState<{ diff?: Diff; error?: string } | null>(null)
  const [selection, setSelection] = useState<{ start: number; end: number } | null>(null)
  const [copyStatus, setCopyStatus] = useState('')
  const canDecode = Boolean(repositoryId && source && diff.sha256)
  const display = encoding === 'auto' ? diff : decoded?.diff
  const rows = useMemo(() => display && layout !== 'raw' ? diffRows(display.text, layout, patch) : [],
    [display, layout, patch])
  useEffect(() => {
    if (encoding === 'auto' || !repositoryId || !source || !diff.sha256) return
    let active = true
    void api.diff(repositoryId, source, encoding, diff.sha256).then(
      value => { if (active) setDecoded({ diff: value }) },
      cause => { if (active) setDecoded({ error: String(cause) }) },
    )
    return () => { active = false }
  }, [repositoryId, source, diff.sha256, encoding])
  useEffect(() => {
    setSelection(null)
    setCopyStatus('')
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
    if (!patch || layout === 'raw') return
    const jump = (event: KeyboardEvent) => {
      if (event.key !== 'F7' || document.querySelector('dialog[open]') || !view.current) return
      event.preventDefault()
      const line = Math.floor(view.current.scrollTop / lineHeight)
      const next = findHunk(rows, line, event.shiftKey)
      if (next >= 0) view.current.scrollTop = next * lineHeight
    }
    window.addEventListener('keydown', jump)
    return () => window.removeEventListener('keydown', jump)
  }, [rows, layout, patch])

  async function copy(text: string) {
    try {
      await navigator.clipboard.writeText(text)
      setCopyStatus(t('已复制', 'Copied'))
    } catch {
      setCopyStatus(t('剪贴板写入失败', 'Could not write to the clipboard'))
    }
  }

  return <>
    <div className="preview-toolbar">
      {canDecode && <EncodingSelect value={encoding} t={t} onChange={value => {
        setDecoded(null)
        setEncoding(value)
      }}/>}
      {display && <small>{display.encoding}</small>}
      <button disabled={!display?.text} onClick={() => display && void copy(display.text)}>
        {t('复制全部', 'Copy all')}
      </button>
      {selection && layout !== 'raw' && (layout === 'split' ? <>
        <button onClick={() => void copy(copyDiffRows(rows, selection.start, selection.end, 'left'))}>{t('复制左侧选中行', 'Copy selected left lines')}</button>
        <button onClick={() => void copy(copyDiffRows(rows, selection.start, selection.end, 'right'))}>{t('复制右侧选中行', 'Copy selected right lines')}</button>
      </> : <button onClick={() => void copy(copyDiffRows(rows, selection.start, selection.end, 'raw'))}>
        {t('复制选中行', 'Copy selected lines')}
      </button>)}
      {copyStatus && <small role="status">{copyStatus}</small>}
    </div>
    {!display ? decoded?.error ? <p className="error" role="alert">{decoded.error}</p>
      : <p role="status">{t('正在读取所选编码…', 'Reading with the selected encoding…')}</p>
      : layout === 'raw' ? <pre className="raw-diff">{display.text}</pre>
      : <div className="diff-scroll" tabIndex={0} ref={view} aria-label={display.encoding}>
        <div className="diff-spacer" style={{ height: rows.length * lineHeight }}>
          <div className="diff-lines" style={{ top: range.first * lineHeight }}>
            {rows.slice(range.first, range.first + range.count).map((row, index) => {
              const number = range.first + index
              const selected = selection !== null && number >= Math.min(selection.start, selection.end)
                && number <= Math.max(selection.start, selection.end)
              return <div className={'diff-line ' + (layout === 'split' ? 'split ' : '') + row.kind} key={number}>
                <button className="line-number" aria-pressed={selected}
                  title={t('点击选择行，按住 Shift 点击扩展选择', 'Click to select, Shift-click to extend')}
                  onClick={event => setSelection(previous => ({
                    start: event.shiftKey && previous ? previous.start : number, end: number,
                  }))}>{number + 1}</button>
                {layout === 'split' ? <><code>{row.left}</code><code>{row.right}</code></>
                  : <code>{row.raw}</code>}
              </div>
            })}
          </div>
        </div>
      </div>
    }
  </>
}
