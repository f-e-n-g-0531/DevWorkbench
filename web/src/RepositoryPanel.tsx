import { useEffect, useState, type FormEvent } from 'react'
import { api, type GitReference, type RefKind, type SvnPathInfo, type WriteAction } from './protocol'

type Translate = (zh: string, en: string) => string
type Common = { id: string; t: Translate; onError: (reason: unknown) => void; onPrepare: (action: WriteAction) => void }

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
