import { useEffect, useState } from 'react'
import { api, type DiffSource, type ExportSource, type FilePreview, type FileSide, type TextEncoding } from './protocol'
import { DiffView } from './DiffView'

type Translate = (zh: string, en: string) => string
type ImageMode = 'sideBySide' | 'overlay' | 'wipe' | 'difference'

const encodings: [TextEncoding, string][] = [
  ['auto', 'Auto'], ['utf8', 'UTF-8'], ['utf16Le', 'UTF-16LE'], ['utf16Be', 'UTF-16BE'],
  ['utf32Le', 'UTF-32LE'], ['utf32Be', 'UTF-32BE'], ['gb18030', 'GBK / GB18030'],
]

function imageUrl(data: string) {
  return 'data:image/png;base64,' + data
}

export function FilePreviewSide({ side, title, t }: { side: FileSide | null; title: string; t: Translate }) {
  const content = side?.content
  return <article className="file-preview-side">
    <header><strong>{title}</strong>{side && <small title={side.sha256}>
      {side.bytes.toLocaleString()} B · SHA-256 {side.sha256.slice(0, 12)}
    </small>}</header>
    {!content && <p className="muted">{t('此版本没有文件。', 'This version has no file.')}</p>}
    {content?.kind === 'text' && <DiffView diff={content} layout="unified"/>}
    {content?.kind === 'image' && <img src={imageUrl(content.png)}
      alt={title + ' · ' + content.width + ' × ' + content.height} draggable={false}/>}
    {content?.kind === 'binary' && <div className="file-preview-scroll">
      {content.truncated && <p>{t('显示开头 4 KiB。', 'Showing the first 4 KiB.')}</p>}
      <pre>{content.hex}</pre>
    </div>}
    {content?.kind === 'archive' && <div className="file-preview-scroll">
      {content.document && <pre className="document-preview">{content.document}</pre>}
      {content.truncated && <p>{t('只显示前 1024 个条目。', 'Showing the first 1,024 entries.')}</p>}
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

export function FilePreviewView({ id, source, t, onExport }: {
  id: string; source: DiffSource; t: Translate; onExport?: (source: ExportSource) => void
}) {
  const [encoding, setEncoding] = useState<TextEncoding>('auto')
  const [preview, setPreview] = useState<FilePreview | null>(null)
  const [error, setError] = useState('')
  const [imageMode, setImageMode] = useState<ImageMode>('sideBySide')
  const [amount, setAmount] = useState(50)
  useEffect(() => {
    let current = true
    void api.preview(id, source, encoding).then(
      result => { if (current) setPreview(result) },
      cause => { if (current) setError(String(cause)) },
    )
    return () => { current = false }
  }, [id, source, encoding])

  const [left, right] = preview?.sides ?? [null, null]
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
    ? [{ side: left, revision: source.base, title: t('另存基线 A…', 'Save base A as…') },
      { side: right, revision: source.target, title: t('另存目标 B…', 'Save target B as…') }]
      .flatMap(({ side, revision, title }) => side && source.path ? [{
        title, source: { type: 'gitFile', repositoryId: id, revision, path: source.path, sha256: side.sha256 } as const,
      }] : [])
    : []

  return <>
    <div className="preview-toolbar">
      <label>{t('文本编码', 'Text encoding')} <select value={encoding} onChange={event => {
        setPreview(null)
        setError('')
        setEncoding(event.target.value as TextEncoding)
      }}>{encodings.map(([value, label]) => <option key={value} value={value}>{label}</option>)}</select></label>
      {historicalFiles.map(file => <button key={file.title} onClick={() => onExport?.(file.source)}>{file.title}</button>)}
      {images && modes.map(([mode, label]) =>
        <button key={mode} aria-pressed={imageMode === mode} onClick={() => setImageMode(mode)}>{label}</button>)}
      {images && (imageMode === 'overlay' || imageMode === 'wipe') &&
        <input type="range" min={0} max={100} value={amount} aria-label={t('叠加量', 'Overlay amount')}
          onChange={event => setAmount(Number(event.target.value))}/>}
    </div>
    {error ? <p className="error" role="alert">{error}</p> : !preview ? <p className="muted">
      {t('正在读取文件预览…', 'Loading the file preview…')}
    </p> : images && imageMode !== 'sideBySide' ?
      <div className="image-comparison">
        <img src={imageUrl(images[0])} draggable={false} alt={leftTitle}/>
        <img src={imageUrl(images[1])} draggable={false} alt={rightTitle} style={{
          opacity: imageMode === 'overlay' ? amount / 100 : 1,
          clipPath: imageMode === 'wipe' ? 'inset(0 ' + (100 - amount) + '% 0 0)' : undefined,
          mixBlendMode: imageMode === 'difference' ? 'difference' : undefined,
        }}/>
      </div> : <div className="file-preview-columns">
        <FilePreviewSide side={left} title={leftTitle} t={t}/>
        <FilePreviewSide side={right} title={rightTitle} t={t}/>
      </div>}
  </>
}
