import { useEffect, useRef, useState, type ReactNode } from 'react'
import { clipboardPaths } from './paths'

export function PathRow({ root, path, selection, children, className, t }: {
  root: string; path: string; selection?: string[]; children: ReactNode; className: string
  t: (zh: string, en: string) => string
}) {
  const [open, setOpen] = useState(false)
  const [error, setError] = useState('')
  const dialog = useRef<HTMLDialogElement>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  const paths = selection ?? [path]
  const label = t('复制路径', 'Copy paths')
  useEffect(() => { if (open) dialog.current?.showModal() }, [open])

  const request = useRef(0)
  function show() {
    request.current++
    setError('')
    setOpen(true)
  }
  function close() {
    request.current++
    dialog.current?.close()
    setOpen(false)
    setError('')
    trigger.current?.focus({ preventScroll: true })
  }
  async function copy(full: boolean) {
    const id = ++request.current
    const text = clipboardPaths(root, paths, full)
    if (!text) {
      setError(t('选中项含有无效路径或换行符，未复制。', 'Selection contains invalid paths or line breaks. Nothing was copied.'))
      setOpen(true)
      return
    }
    try {
      await navigator.clipboard.writeText(text)
      if (open && id === request.current) close()
    } catch {
      if (id !== request.current) return
      setError(t('无法写入剪贴板。', 'Could not write to the clipboard.'))
      setOpen(true)
    }
  }
  return <>
    <div className={className} onContextMenu={event => { event.preventDefault(); show() }}
      onKeyDown={event => {
        if ((event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === 'c' && !window.getSelection()?.toString()) {
          event.preventDefault()
          if (!event.repeat) void copy(event.shiftKey)
        }
      }}>
      {children}
      <button ref={trigger} className="path-trigger" aria-label={`${label}: ${path}`} title={label}
        aria-haspopup="dialog" onClick={show}>…</button>
    </div>
    {open && <dialog ref={dialog} className="path-dialog" aria-label={label}
      onKeyDown={event => {
        // Escape must dismiss only this dialog, even when opened inside revision details.
        if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); close() }
      }}
      onCancel={event => { event.stopPropagation(); event.preventDefault(); close() }}>
      <header><strong>{label} ({paths.length})</strong><button onClick={close} aria-label={t('关闭', 'Close')}>×</button></header>
      <pre tabIndex={0}>{paths.join('\n')}</pre>
      {error && <p role="alert" className="error-text">{error}</p>}
      <div className="dialog-actions">
        <button onClick={() => void copy(false)}>{t('复制相对路径', 'Copy relative paths')}</button>
        <button onClick={() => void copy(true)}>{t('复制完整路径', 'Copy full paths')}</button>
      </div>
    </dialog>}
  </>
}
