import { useEffect, useState } from 'react'
import { api, type Diff, type DiffSource, type ExportSource, type FilePreview, type FileSide, type TextEncoding } from './protocol'
import { DiffView, EncodingSelect } from './DiffView'
import { PdfComparison } from './PdfComparison'

type Translate = (zh: string, en: string) => string
type ImageMode = 'sideBySide' | 'overlay' | 'wipe' | 'difference'

let pendingPreview: Promise<void> = Promise.resolve()

function imageUrl(data: string) {
  return 'data:image/png;base64,' + data
}

export function FilePreviewSide({ side, title, t, openPdf }: {
  side: FileSide | null; title: string; t: Translate; openPdf?: () => Promise<void>
}) {
  const content = side?.content
  const [opening, setOpening] = useState(false)
  const [openError, setOpenError] = useState('')

  async function launch() {
    if (!openPdf) return
    setOpening(true)
    setOpenError('')
    try {
      await openPdf()
    } catch (cause) {
      setOpenError(String(cause))
    } finally {
      setOpening(false)
    }
  }

  return <article className="file-preview-side">
    <header><strong>{title}</strong>{side && <small title={side.sha256}>
      {side.bytes.toLocaleString()} B · SHA-256 {side.sha256.slice(0, 12)}
    </small>}</header>
    {!content && <p className="muted">{t('此版本没有文件。', 'This version has no file.')}</p>}
    {content?.kind === 'text' && <DiffView diff={content} layout="unified" t={t} patch={false}/>}
    {content?.kind === 'image' && <img src={imageUrl(content.png)}
      alt={title + ' · ' + content.width + ' × ' + content.height} draggable={false}/>}
    {content?.kind === 'binary' && <div className="file-preview-scroll">
      {content.truncated && <p>{t('显示开头 4 KiB。', 'Showing the first 4 KiB.')}</p>}
      <pre>{content.hex}</pre>
    </div>}
    {content?.kind === 'pdf' && <div className="file-preview-scroll">
      {openPdf ? <p><button disabled={opening} onClick={() => void launch()}>
        {opening ? t('正在打开 PDF…', 'Opening PDF…') : t('在系统应用中打开 PDF', 'Open PDF in system application')}
      </button></p> : <p>{t('PDF · 可另存后查看。', 'PDF · Save a copy to view it.')}</p>}
      {openError && <p className="error" role="alert">{openError}</p>}
    </div>}
    {content?.kind === 'archive' && <div className="file-preview-scroll">
      {content.document?.truncated && <p>{t('文档超出预览范围，部分内容已省略。', 'Some document content exceeded the preview limits.')}</p>}
      {content.document?.sections.map((section, index) => <section key={index} aria-label={section.name}>
        <h4>{section.name}</h4>
        {section.kind === 'paragraphs' ? <div className="document-preview">
          {section.paragraphs.map((paragraph, index) => <p key={index}>{paragraph || '\u00a0'}</p>)}
        </div> : <table>
          <thead><tr><th scope="col">{t('行', 'Row')}</th>
            {Array.from({ length: section.columns }, (_, column) => {
              const letter = String.fromCharCode(65 + column % 26)
              return <th scope="col" key={column}>{column >= 26 ? 'A' + letter : letter}</th>
            })}
          </tr></thead>
          <tbody>{section.rows.map((row, index) => <tr key={index}>
            <th scope="row">{row.number}</th>
            {Array.from({ length: section.columns }, (_, column) => <td key={column}>{row.cells[column]}</td>)}
          </tr>)}</tbody>
        </table>}
      </section>)}
      {content.truncated && <p>{t('归档目录仅显示预览范围内的条目（最多 1024 条）。',
        'The preview shows a limited directory listing (up to 1,024 entries).')}</p>}
      <table>
        <thead><tr><th>{t('条目', 'Entry')}</th><th>{t('大小', 'Bytes')}</th>
          <th>{t('压缩后', 'Packed')}</th><th>{t('校验', 'Digest')}</th></tr></thead>
        <tbody>{content.entries.map((item, index) => <tr key={index}>
          <td>{item.name}</td><td>{item.bytes}</td><td>{item.packed ?? '—'}</td>
          <td title={item.sha256 ?? undefined}>{item.crc ? 'CRC32 ' + item.crc : item.sha256 ? 'SHA-256 ' + item.sha256 : '—'}</td>
        </tr>)}</tbody>
      </table>
    </div>}
  </article>
}

export function FilePreviewView({ id, source, t, onExport, onRestore }: {
  id: string; source: DiffSource; t: Translate; onExport?: (source: ExportSource) => void
  onRestore?: (path: string, revision: string, sha256: string) => void
}) {
  const [encoding, setEncoding] = useState<TextEncoding>('auto')
  const [preview, setPreview] = useState<FilePreview | null>(null)
  const [error, setError] = useState('')
  const [imageMode, setImageMode] = useState<ImageMode>('sideBySide')
  const [amount, setAmount] = useState(50)
  const [traceRevision, setTraceRevision] = useState<string | null>(null)
  const [trace, setTrace] = useState<Diff | null>(null)
  const [traceError, setTraceError] = useState('')
  const [pdfText, setPdfText] = useState(false)
  useEffect(() => {
    let current = true
    pendingPreview = pendingPreview.then(async () => {
      if (!current) return
      try {
        const result = await api.preview(id, source, encoding)
        if (current) setPreview(result)
      } catch (cause) {
        if (current) setError(String(cause))
      }
    })
    return () => { current = false }
  }, [id, source, encoding])
  useEffect(() => {
    if (!traceRevision || !source.path) return
    let current = true
    void api.gitFileBlame(id, traceRevision, source.path).then(
      result => { if (current) setTrace(result) },
      cause => { if (current) setTraceError(String(cause)) },
    )
    return () => { current = false }
  }, [id, source, traceRevision])

  function toggleTrace(revision: string) {
    setTrace(null)
    setTraceError('')
    setTraceRevision(current => current === revision ? null : revision)
  }

  const [left, right] = preview?.sides ?? [null, null]
  const leftPdf = left?.content.kind === 'pdf' ? left.sha256 : undefined
  const rightPdf = right?.content.kind === 'pdf' ? right.sha256 : undefined
  const hasPdfText = Boolean(leftPdf || rightPdf) && (!left || leftPdf) && (!right || rightPdf)
  const openPdf = (side: FileSide | null, version: 'left' | 'right') => side?.content.kind === 'pdf'
    ? () => api.openPreviewPdf(id, source, version, side.sha256) : undefined
  const leftTitle = source.type === 'worktree' ? t('暂存区或 SVN 基线', 'Index or SVN base')
    : source.type === 'index' ? 'HEAD' : t('基线 A', 'Base A')
  const rightTitle = source.type === 'worktree' ? t('工作文件', 'Working file')
    : source.type === 'index' ? t('暂存区', 'Index') : t('目标 B', 'Target B')
  const images = left?.content.kind === 'image' && right?.content.kind === 'image'
    ? [left.content.png, right.content.png] : null
  const modes: [ImageMode, string][] = [
    ['sideBySide', t('并排', 'Side by side')], ['overlay', t('叠加', 'Overlay')],
    ['wipe', t('擦拭', 'Wipe')], ['difference', t('差异高亮', 'Highlight differences')],
  ]
  const historicalFiles = onExport && source.type === 'compare' && source.path && preview
    ? [{ side: left, revision: source.base, key: 'A' }, { side: right, revision: source.target, key: 'B' }]
      .flatMap(({ side, revision, key }) => side && source.path ? [{
        key, side, source: { type: 'gitFile', repositoryId: id, revision, path: source.path, sha256: side.sha256 } as const,
      }] : [])
    : []

  return <>
    <div className="preview-toolbar">
      <EncodingSelect value={encoding} t={t} disabled={Boolean(traceRevision)} onChange={value => {
        setPreview(null)
        setError('')
        setEncoding(value)
      }}/>
      {historicalFiles.map(file => <button key={file.key} onClick={() => onExport?.(file.source)}>
        {t('另存', 'Save')} {file.key}…
      </button>)}
      {onRestore && historicalFiles.map(file =>
        <button key={'restore' + file.key}
          onClick={() => onRestore(file.source.path, file.source.revision, file.source.sha256)}>
          {t('恢复到工作区（含已删除文件）', 'Restore to worktree, including deleted files')} {file.key}…
        </button>)}
      {historicalFiles.filter(file => file.side.content.kind === 'text').map(file =>
        <button key={'trace' + file.key} aria-pressed={traceRevision === file.source.revision}
          onClick={() => toggleTrace(file.source.revision)}>{t('逐行追踪', 'Line history')} {file.key}</button>)}
      {!traceRevision && images && modes.map(([mode, label]) =>
        <button key={mode} aria-pressed={imageMode === mode} onClick={() => setImageMode(mode)}>{label}</button>)}
      {!traceRevision && hasPdfText && <button aria-pressed={pdfText} onClick={() => setPdfText(open => !open)}>
        {t('逐页比较 PDF 正文', 'Compare PDF text by page')}</button>}
      {!traceRevision && images && (imageMode === 'overlay' || imageMode === 'wipe') &&
        <input type="range" min={0} max={100} value={amount} aria-label={t('叠加量', 'Overlay amount')}
          onChange={event => setAmount(Number(event.target.value))}/>}
    </div>
    {traceRevision ? (traceError ? <p className="error" role="alert">{traceError}</p>
      : trace ? <DiffView diff={trace} layout="unified" t={t} patch={false}/>
        : <p role="status">{t('正在读取逐行追踪…', 'Loading line history…')}</p>)
      : error ? <p className="error" role="alert">{error}</p> : !preview ? <p className="muted">
      {t('正在读取文件预览…', 'Loading the file preview…')}
    </p> : pdfText && hasPdfText ? <PdfComparison key={leftPdf + ':' + rightPdf}
      id={id} source={source} left={leftPdf} right={rightPdf} leftTitle={leftTitle} rightTitle={rightTitle} t={t}/>
      : images && imageMode !== 'sideBySide' ?
      <div className="image-comparison">
        <img src={imageUrl(images[0])} draggable={false} alt={leftTitle}/>
        <img src={imageUrl(images[1])} draggable={false} alt={rightTitle} style={{
          opacity: imageMode === 'overlay' ? amount / 100 : 1,
          clipPath: imageMode === 'wipe' ? 'inset(0 ' + (100 - amount) + '% 0 0)' : undefined,
          mixBlendMode: imageMode === 'difference' ? 'difference' : undefined,
        }}/>
      </div> : <div className="file-preview-columns">
        <FilePreviewSide key={'left:' + left?.sha256} side={left} title={leftTitle} t={t} openPdf={openPdf(left, 'left')}/>
        <FilePreviewSide key={'right:' + right?.sha256} side={right} title={rightTitle} t={t} openPdf={openPdf(right, 'right')}/>
      </div>}
  </>
}
