import { useEffect, useState, type FormEvent } from 'react'
import { api, type GitReference, type HistoryItem, type Kind, type RefKind, type RevisionDetails,
  type SvnPathInfo, type WriteAction } from './protocol'

type Translate = (zh: string, en: string) => string
type Common = { id: string; t: Translate; onError: (reason: unknown) => void; onPrepare: (action: WriteAction) => void }

export function RevisionPanel({ id, item, kind, t, onError, onCompare }: {
  id: string; item: HistoryItem; kind: Kind; t: Translate
  onError: (reason: unknown) => void; onCompare: (base: string, target: string, path?: string) => void
}) {
  const [data, setData] = useState<RevisionDetails | null>(null)
  const [parent, setParent] = useState<string>()
  const [loading, setLoading] = useState(true)
  const [limit, setLimit] = useState(150)
  useEffect(() => {
    let current = true
    void api.revisionDetails(id, item.id, parent).then(
      details => { if (current) { setData(details); setLoading(false) } },
      error => { if (current) { setLoading(false); onError(error) } },
    )
    return () => { current = false }
  }, [id, item.id, parent])
  const base = kind === 'svn' && /^\d+$/.test(item.id) && BigInt(item.id) > 0n
    ? String(BigInt(item.id) - 1n) : parent ?? data?.parents[0]
  return <div className="repository-panel">
    <p><code>{item.id}</code> · {item.author} · {item.date}</p>
    <pre>{item.message}</pre>
    {data && data.parents.length > 1 && <label className="field">{t('对比父提交', 'Compare parent')}
      <select value={base} onChange={event => { setLoading(true); setLimit(150); setParent(event.target.value) }}>
        {data.parents.map((value, index) => <option key={value} value={value}>{index + 1} · {value}</option>)}
      </select>
    </label>}
    {loading && <p role="status">{t('正在读取…', 'Reading…')}</p>}
    {data && !loading && <>
      {base && <button onClick={() => onCompare(base, item.id)}>{t('比较修订', 'Compare revisions')}</button>}
      <div className="scroll-list">
        {data.files.slice(0, limit).map(file => <div key={file.path} className="reference-row">
          <code>{file.action}</code><span>{file.path}</span>
          {base && file.path !== '.' && <button onClick={() => onCompare(base, item.id, file.path)}>
            {t('文件差异', 'File diff')}</button>}
        </div>)}
        {!data.files.length && <p>{t('当前范围没有路径变更', 'No changed paths in this scope')}</p>}
        {data.files.length > limit && <button onClick={() => setLimit(limit + 150)}>{t('加载更多', 'Load more')}</button>}
      </div>
    </>}
  </div>
}

export function GitReferences({ id, t, onError, onPrepare, branch, version }: Common & {
  branch: string; version: string
}) {
  const [items, setItems] = useState<GitReference[] | null>(null)
  const [filter, setFilter] = useState('')
  const [limit, setLimit] = useState(150)
  useEffect(() => {
    let current = true
    void api.gitReferences(id).then(
      data => { if (current) setItems(data) },
      error => { if (current) { setItems([]); onError(error) } },
    )
    return () => { current = false }
  }, [id])

  function create(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const fields = new FormData(event.currentTarget)
    onPrepare({
      type: 'createReference', kind: fields.get('kind') as RefKind,
      name: String(fields.get('name')), revision: String(fields.get('revision')),
    })
  }

  const matches = items?.filter(item => item.name.toLowerCase().includes(filter.toLowerCase())) ?? []
  return <div className="repository-panel">
    <label className="field">{t('筛选引用', 'Filter references')}
      <input type="search" value={filter} onChange={event => { setFilter(event.target.value); setLimit(150) }}/>
    </label>
    <div className="scroll-list">
      {items === null && <p role="status">{t('正在读取…', 'Reading…')}</p>}
      {items !== null && !matches.length && <p>{t('没有匹配的引用', 'No matching references')}</p>}
      {matches.slice(0, limit).map(item => {
        const local = item.name.startsWith('refs/heads/')
        const tag = item.name.startsWith('refs/tags/')
        const name = item.name.slice(local ? 'refs/heads/'.length : 'refs/tags/'.length)
        const active = local && name === branch
        return <div key={item.name} className="reference-row">
          <code title={item.revision}>{item.name}</code>
          {active && <span>{t('当前', 'Current')}</span>}
          {item.upstream && <span title={item.upstream}>→ {item.upstream}</span>}
          {!active && !item.symbolic && local && <button onClick={() => onPrepare({
            type: 'switchBranch', name, revision: item.revision,
          })}>{t('切换…', 'Switch…')}</button>}
          {!active && !item.symbolic && (local || tag) && <button onClick={() => onPrepare({
            type: 'deleteReference', kind: local ? 'branch' : 'tag', name, revision: item.revision,
          })}>{t('删除…', 'Delete…')}</button>}
        </div>
      })}
      {matches.length > limit && <button onClick={() => setLimit(limit + 150)}>{t('加载更多', 'Load more')}</button>}
    </div>
    <form onSubmit={create}>
      <label className="field">{t('引用类型', 'Reference type')}<select name="kind">
        <option value="branch">{t('本地分支', 'Local branch')}</option>
        <option value="tag">{t('轻量标签', 'Lightweight tag')}</option>
      </select></label>
      <label className="field">{t('新引用名称', 'New reference name')}<input name="name" required maxLength={255}/></label>
      <label className="field">{t('完整提交 ID', 'Full commit ID')}<input name="revision" required maxLength={64} defaultValue={version}/></label>
      <div className="dialog-actions"><button type="submit">{t('核对新引用…', 'Review new reference…')}</button></div>
    </form>
  </div>
}

export function SvnProperties({ id, t, onError, onPrepare, path }: Common & { path: string }) {
  const [info, setInfo] = useState<SvnPathInfo | null>(null)
  const [loading, setLoading] = useState(true)
  useEffect(() => {
    let current = true
    void api.svnPathInfo(id, path).then(
      data => { if (current) { setInfo(data); setLoading(false) } },
      error => { if (current) { setLoading(false); onError(error) } },
    )
    return () => { current = false }
  }, [id, path])
  const ignore = info?.properties.find(property => property.name === 'svn:ignore')
  return <div className="repository-panel">
    <p><code>{path}</code></p>
    {loading && <p role="status">{t('正在读取…', 'Reading…')}</p>}
    {info && <>
      <p><code>{info.relativeUrl}</code> · r{info.revision} · {info.kind}</p>
      <div className="scroll-list">
        {info.properties.map(property => <div key={property.name}>
          <strong>{property.name}{property.encoding ? ` (${property.encoding})` : ''}</strong>
          <pre>{property.value}</pre>
        </div>)}
        {!info.properties.length && <p>{t('没有属性', 'No properties')}</p>}
      </div>
      {path === '.' && <form onSubmit={event => {
        event.preventDefault()
        const value = String(new FormData(event.currentTarget).get('ignore'))
        onPrepare({ type: 'svnIgnore', value })
      }}>
        <label className="field">svn:ignore<textarea name="ignore" maxLength={65536} required rows={4}
          defaultValue={ignore?.encoding ? '' : ignore?.value}/></label>
        <div className="dialog-actions">
          {ignore && <button type="button" onClick={() => onPrepare({ type: 'svnIgnore', value: null })}>
            {t('删除忽略属性…', 'Remove ignore property…')}
          </button>}
          <button type="submit">{t('核对忽略属性…', 'Review ignore property…')}</button>
        </div>
      </form>}
      {path === '.' && <form onSubmit={event => {
        event.preventDefault()
        const message = String(new FormData(event.currentTarget).get('message'))
        onPrepare({ type: 'commit', paths: ['.'], message })
      }}>
        <label className="field">{t('根目录属性提交说明', 'Root property commit message')}
          <input name="message" maxLength={16384} required/>
        </label>
        <div className="dialog-actions">
          <button type="submit">{t('核对根目录属性提交…', 'Review root property commit…')}</button>
        </div>
      </form>}
    </>}
  </div>
}
