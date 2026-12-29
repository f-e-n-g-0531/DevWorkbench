import { useRef, useState } from 'react'
import { DirectoryPicker } from './DirectoryPicker'
import {
  api, type GitCloneSourceChoice, type GitCreation, type GitCreationReview,
  type PickerPage, type WorkspaceState,
} from './protocol'

type Translate = (chinese: string, english: string) => string
type Operation = GitCreationReview['operation']

export function gitCreationTitle(operation: Operation, t: Translate) {
  return operation === 'init' ? t('初始化 Git 仓库', 'Initialize Git repository') : t('克隆 Git 仓库', 'Clone Git repository')
}

export function gitCreationLogLabel(action: string, t: Translate) {
  switch (action) {
    case 'gitInit': return gitCreationTitle('init', t)
    case 'gitClone': return gitCreationTitle('clone', t)
    case 'gitInitTimedOut': return t('初始化 Git 仓库超时', 'Git initialization timed out')
    case 'gitCloneTimedOut': return t('克隆 Git 仓库超时', 'Git clone timed out')
    default: return action
  }
}

function creationError(reason: unknown, t: Translate) {
  const message = reason instanceof Error ? reason.message : String(reason)
  switch (message) {
    case 'Git creation confirmation expired':
      return t('确认已过期，请重新选择并审阅。', 'Confirmation expired. Select and review the operation again.')
    case 'Git destination is unavailable or has changed':
      return t('目标目录不可用或已变化，请重新选择。', 'The destination is unavailable or has changed. Select it again.')
    case 'Git creation inside an existing repository is unavailable':
      return t('请选择现有仓库以外的目录。', 'Choose a directory outside an existing repository.')
    case 'The selected Git directory is reserved':
    case 'This data directory is reserved':
      return t('该目录是保留位置，请重新选择。', 'This is a reserved location. Choose another directory.')
    case 'Choose an empty directory for Git initialization':
      return t('请选择一个空目录来初始化 Git。', message)
    case 'Choose a new Git destination folder name':
      return t('请输入有效且尚不存在的目标文件夹名称。', 'Enter a valid folder name that does not already exist.')
    case 'The selected local Git source changed':
    case 'The local Git source selection expired':
    case 'Choose a standard local bare Git repository within the supported limits':
      return t('本地来源不可用、已变化或超出支持范围。请重新选择标准 bare Git 仓库。', 'The local source is unavailable, has changed, or is unsupported. Select a standard bare Git repository again.')
    case 'Enter a credential-free HTTPS Git URL':
      return t('请输入不含凭据、查询参数或片段的 HTTPS Git 地址。', 'Enter an HTTPS Git URL without credentials, a query, or a fragment.')
    case 'Git creation timed out before publishing':
      return t('Git 操作在发布前超时。请检查所选目录后重新审阅。', 'Git timed out before publishing. Check the selected directory before reviewing again.')
    case 'The Git checkout contains unsupported or aliased paths':
      return t('Git 检出内容包含链接、子模块或不支持的路径。', 'The Git checkout contains links, submodules, or unsupported paths.')
    case 'Git could not publish the repository without replacing files. Choose a directory on the application data volume':
      return t('无法安全发布仓库。请选择与应用数据在同一卷且支持排他移动的目录。', 'The repository could not be published safely. Choose a directory on the application data volume that supports exclusive moves.')
    case 'Git created the repository, but the workspace could not be opened':
      return t('仓库已创建。请检查所选目录，再从工作区菜单打开。', 'The repository was created. Check the selected directory and open it from the Workspace menu.')
    case 'The Git operation log could not be saved. Check the selected destination':
      return t('无法保存 Git 操作记录。请核对所选目标目录。', message)
    default:
      return t('无法完成 Git 操作。请核对所选目录和来源后重新审阅。', 'Git could not complete the operation. Check the selected directory and source before reviewing again.')
  }
}

function suggestName(source: string) {
  return source.replace(/[\/\\]+$/u, '').split(/[\/\\]/u).at(-1)?.replace(/\.git$/iu, '') ?? ''
}

function httpsUrl(value: string) {
  const authority = value.match(/^https:\/\/([^/]+)/u)?.[1]
  if (!authority || authority.includes('@') || /[\s\\?#]/u.test(value)) return null
  try { return new URL(value) }
  catch { return null }
}

export function GitCreationConfirmation({ review, busy, onBack, onConfirm, t }: {
  review: GitCreationReview
  busy: boolean
  onBack: () => void
  onConfirm: () => void
  t: Translate
}) {
  return <>
    <p className="field">{t('目标目录', 'Destination')}<strong>{review.destination}</strong></p>
    {review.source && <p className="field">{review.source.type === 'https' ? t('HTTPS 来源', 'HTTPS source') : t('本地 bare 来源', 'Local bare source')}
      <strong>{review.source.type === 'https' ? review.source.url : review.source.path}</strong></p>}
    <p className="field">{review.operation === 'init'
      ? t('将在所列空目录下创建 .git。', 'Create .git in the listed empty directory.')
      : t('将在所列新目录中克隆并检出默认分支。', 'Clone into the listed new directory and check out the default branch.')}
      {review.source?.type === 'https' && <> {t('确认后将连接所列 HTTPS 地址。', 'Confirming connects to the listed HTTPS URL.')}</>}</p>
    <p className="field muted">{t(`确认仅可使用一次，有效期 ${review.expiresInSeconds} 秒。`, `This confirmation is single use and expires in ${review.expiresInSeconds} seconds.`)}</p>
    <div className="dialog-actions">
      <button disabled={busy} onClick={onBack}>{t('返回', 'Back')}</button>
      <button className="primary" disabled={busy} onClick={onConfirm}>
        {review.operation === 'init' ? t('确认初始化', 'Confirm initialization') : t('确认克隆', 'Confirm clone')}
      </button>
    </div>
  </>
}

export function GitCreationPanel({ operation, busy, onBusy, onClose, onCreated, t }: {
  operation: Operation
  busy: boolean
  onBusy: (busy: boolean) => void
  onClose: () => void
  onCreated: (workspace: WorkspaceState) => void
  t: Translate
}) {
  const [type, setType] = useState<'https' | 'local'>('https')
  const [url, setUrl] = useState('')
  const [local, setLocal] = useState<GitCloneSourceChoice | null>(null)
  const [name, setName] = useState('')
  const [nameEdited, setNameEdited] = useState(false)
  const [purpose, setPurpose] = useState<'source' | 'target' | null>(null)
  const [page, setPage] = useState<PickerPage | null>(null)
  const [review, setReview] = useState<GitCreationReview | null>(null)
  const [error, setError] = useState('')
  const inFlight = useRef(false)
  const endpoint = httpsUrl(url.trim())
  const source: Extract<GitCreation, { type: 'clone' }>['source'] | null =
    type === 'local' ? local && { type, id: local.id } : endpoint && { type, url: endpoint.href }

  async function run(action: () => Promise<void>) {
    if (busy || inFlight.current) return
    inFlight.current = true
    onBusy(true)
    setError('')
    try { await action() }
    catch (reason) { setError(creationError(reason, t)) }
    finally { inFlight.current = false; onBusy(false) }
  }

  function browse(next: 'source' | 'target') {
    void run(async () => {
      setPage(null)
      setPurpose(next)
      setPage(await api.browse({ action: 'start' }))
    })
  }

  function acceptDirectory() {
    if (!page?.location) return
    const pageId = page.id
    void run(async () => {
      setPage(null)
      setPurpose(null)
      if (purpose === 'source') {
        const choice = await api.selectGitCloneSource(pageId)
        setLocal(choice)
        if (!nameEdited) setName(suggestName(choice.path))
      } else {
        const action: GitCreation | null = operation === 'init' ? { type: 'init' }
          : source && { type: 'clone', name: name.trim(), source }
        if (action) setReview(await api.prepareGitCreation(pageId, action))
      }
    })
  }

  function confirm() {
    if (!review) return
    void run(async () => {
      setReview(null)
      onCreated(await api.executeGitCreation(review.id))
    })
  }

  return <>
    {error && <p className="error-text" role="alert">{error}</p>}
    {busy && <p className="field muted" role="status">{t('正在处理 Git 请求…', 'Working on the Git request…')}</p>}
    {review ? <GitCreationConfirmation review={review} busy={busy} onBack={() => setReview(null)} onConfirm={confirm} t={t}/>
      : purpose ? <>
        <p className="field">{purpose === 'source' ? t('选择本地 bare Git 来源。', 'Choose the local bare Git source.')
          : operation === 'init' ? t('选择要初始化的空目录。', 'Choose the empty directory to initialize.')
          : t('选择新仓库的父目录。', 'Choose the new repository’s parent directory.')}</p>
        <DirectoryPicker page={page} busy={busy} t={t} onNavigate={id => page && void run(async () =>
          setPage(await api.browse(id ? { action: 'enter', pageId: page.id, id } : { action: 'parent', pageId: page.id })))}/>
        <div className="dialog-actions">
          <button disabled={busy} onClick={() => setPurpose(null)}>{t('返回', 'Back')}</button>
          <button className="primary" disabled={busy || !page?.location} onClick={acceptDirectory}>
            {purpose === 'source' ? t('选择此来源', 'Use this source') : t('审阅此目标', 'Review this destination')}
          </button>
        </div>
      </> : <>
        {operation === 'clone' && <>
          <fieldset disabled={busy}><legend>{t('克隆来源', 'Clone source')}</legend>
            <label><input type="radio" name="git-clone-source" checked={type === 'https'} onChange={() => {
              setType('https')
              if (!nameEdited) setName(suggestName(endpoint?.pathname ?? ''))
            }}/>{t('无凭据 HTTPS', 'Credential-free HTTPS')}</label>
            <label><input type="radio" name="git-clone-source" checked={type === 'local'} onChange={() => {
              setType('local')
              if (!nameEdited) setName(suggestName(local?.path ?? ''))
            }}/>{t('本地 bare 仓库', 'Local bare repository')}</label>
          </fieldset>
          {type === 'https' ? <label className="field">{t('HTTPS Git 地址', 'HTTPS Git URL')}
            <input type="url" value={url} autoComplete="off" spellCheck={false} disabled={busy} maxLength={8192}
              onChange={event => {
                const next = event.target.value
                setUrl(next)
                if (!nameEdited) {
                  const path = httpsUrl(next.trim())?.pathname ?? ''
                  try { setName(suggestName(decodeURIComponent(path))) }
                  catch { setName(suggestName(path)) }
                }
              }}/>
          </label> : <div className="field">
            {local && <strong>{local.path}</strong>}
            <button disabled={busy} onClick={() => browse('source')}>{t('选择本地来源…', 'Choose local source…')}</button>
          </div>}
          <label className="field">{t('新文件夹名称', 'New folder name')}
            <input value={name} disabled={busy} maxLength={255} onChange={event => {
              setName(event.target.value)
              setNameEdited(true)
            }}/>
          </label>
        </>}
        {operation === 'init' && <p className="field">{t('初始化需要一个空目录。', 'Initialization requires an empty directory.')}</p>}
        <div className="dialog-actions">
          <button disabled={busy} onClick={onClose}>{t('取消', 'Cancel')}</button>
          <button className="primary" disabled={busy || (operation === 'clone' && (!source || !name.trim()))}
            onClick={() => browse('target')}>{operation === 'init' ? t('选择目录…', 'Choose directory…') : t('选择父目录…', 'Choose parent directory…')}</button>
        </div>
      </>}
  </>
}
