import { useEffect, useState } from 'react'
import { api, type DiffSource } from './protocol'
import type { PdfText } from './pdfText'

export function PdfComparison({ id, source, left, right, leftTitle, rightTitle, t }: {
  id: string; source: DiffSource; left?: string; right?: string
  leftTitle: string; rightTitle: string; t: (zh: string, en: string) => string
}) {
  const [results, setResults] = useState<[PdfText | null, PdfText | null] | null>(null)
  const [failure, setFailure] = useState(false)
  const [selected, setSelected] = useState(0)
  const [changedOnly, setChangedOnly] = useState(true)

  useEffect(() => {
    const controller = new AbortController()
    async function read() {
      const { readPdfText } = await import('./pdfText')
      const load = async (version: 'left' | 'right', sha256: string) => {
        controller.signal.throwIfAborted()
        return readPdfText(await api.readPreviewPdf(id, source, version, sha256), controller.signal)
      }
      const base = left ? await load('left', left) : null
      const target = left === right ? base : right ? await load('right', right) : null
      if (!controller.signal.aborted) setResults([base, target])
    }
    void read().catch(() => {
      if (!controller.signal.aborted) setFailure(true)
    })
    return () => controller.abort()
  }, [id, source, left, right])

  if (failure) return <p role="alert" className="error-text">
    {t('无法提取 PDF 正文。文件可能已变更、不受支持、加密或处理超时。',
      'Could not extract PDF text. The file may have changed, be unsupported, require a password, or exceed the processing time limit.')}
  </p>
  if (!results) return <p role="status">{t('正在提取各页 PDF 正文…', 'Extracting PDF text by page…')}</p>

  const [base, target] = results
  const truncated = Boolean(base?.truncated || target?.truncated)
  const count = Math.max(base?.pages.length ?? 0, target?.pages.length ?? 0)
  const comparing = Boolean(left && right)
  const rows = Array.from({ length: count }, (_, index) => {
    const before = base?.pages[index]
    const after = target?.pages[index]
    const unknown = (before === undefined && index < (base?.count ?? 0))
      || (after === undefined && index < (target?.count ?? 0))
    return { index, before, after, unknown, changed: before !== after && !unknown }
  })
  const visible = comparing && changedOnly ? rows.filter(row => row.changed || row.unknown) : rows
  const row = visible.find(item => item.index === selected) ?? visible[0]
  const position = row ? visible.indexOf(row) : -1
  const pageLabel = (index: number) => t(`第 ${index + 1} 页`, `Page ${index + 1}`)
  return <section aria-label={t('PDF 正文比较', 'PDF text comparison')} className="pdf-comparison">
    <div className="preview-toolbar">
      {comparing && <label><input type="checkbox" checked={changedOnly}
        onChange={event => {
          if (row) setSelected(row.index)
          setChangedOnly(event.currentTarget.checked)
        }} />
        {t('仅显示变化页', 'Changed pages only')}</label>}
      {row && <>
        <button disabled={position <= 0} onClick={() => setSelected(visible[position - 1].index)}>
          {t('上一页', 'Previous page')}</button>
        <select aria-label={t('页码', 'Page')} value={row.index}
          onChange={event => setSelected(Number(event.currentTarget.value))}>
          {visible.map(item => <option key={item.index} value={item.index}>
            {pageLabel(item.index)}{comparing && item.changed ? t(' · 有变化', ' · Changed') : ''}
          </option>)}
        </select>
        <button disabled={position + 1 >= visible.length} onClick={() => setSelected(visible[position + 1].index)}>
          {t('下一页', 'Next page')}</button>
      </>}
    </div>
    {truncated && <p role="status">{t('部分页面或正文超出预览上限。', 'Some pages or text exceeded the preview limits.')}</p>}
    {!row ? <p>{t('已提取的页面正文无差异。', 'The extracted page text is identical.')}</p>
      : <div className="file-preview-columns">
        {[[base, leftTitle, row.before], [target, rightTitle, row.after]].map(([document, title, text], index) =>
          <article className={`file-preview-side${comparing && row.changed ? index === 0 ? ' pdf-before' : ' pdf-after' : ''}`}
            key={index}>
            <header><strong>{String(title)}</strong><small>{pageLabel(row.index)}</small></header>
            <div className="file-preview-scroll">
              <pre>{typeof text === 'string' ? text || t('此页没有可提取的正文。', 'This page has no extractable text.')
                : document && typeof document === 'object' && row.index < document.count
                  ? t('此页超出预览范围。', 'This page is outside the preview limits.')
                  : t('此版本没有该页。', 'This version has no such page.')}</pre>
            </div>
          </article>)}
      </div>}
  </section>
}
