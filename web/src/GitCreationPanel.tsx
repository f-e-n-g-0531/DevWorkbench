import { useRef, useState } from 'react'
import { DirectoryPicker } from './DirectoryPicker'
import {
  api, type GitCloneSourceChoice, type GitCreation, type GitCreationReview,
  type PickerPage, type WorkspaceState,
} from './protocol'

type Translate = (chinese: string, english: string) => string
type Operation = GitCreationReview['operation']

export function gitCreationTitle(operation: Operation, t: Translate) {
  if (operation === 'svnCheckout') return t('检出 SVN 工作副本', 'Check out SVN working copy')
  if (operation === 'worktree') return t('检出为 Git 工作树', 'Check out as Git worktree')
  return operation === 'init' ? t('初始化 Git 仓库', 'Initialize Git repository') : t('克隆 Git 仓库', 'Clone Git repository')
}

export function gitCreationLogLabel(action: string, t: Translate) {
  switch (action) {
    case 'gitInit': return gitCreationTitle('init', t)
    case 'gitClone': return gitCreationTitle('clone', t)
    case 'gitCreateWorktree': return gitCreationTitle('worktree', t)
    case 'svnCheckout': return gitCreationTitle('svnCheckout', t)
    case 'svnCheckoutSaveAccount': return t('保存 SVN 检出账号', 'Save SVN checkout account')
    case 'gitInitTimedOut': return t('初始化 Git 仓库超时', 'Git initialization timed out')
    case 'gitCloneTimedOut': return t('克隆 Git 仓库超时', 'Git clone timed out')
    default: return action
  }
}

function creationError(reason: unknown, t: Translate, operation: Operation) {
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
      if (operation === 'worktree') return t('请选择一个空目录作为工作树。', 'Choose an empty directory for the Git worktree.')
      return t('请选择一个空目录来初始化 Git。', message)
    case 'Choose an empty directory for the Git worktree':
      return t('请选择一个空目录作为工作树。', message)
    case 'The selected Git worktree source changed. Review it again':
      return t('所选 Git 工作树来源已变化，请重新审阅。', message)
    case 'Git could not finish the worktree checkout. Inspect the destination and worktree list':
      return t('Git 未能完成工作树检出。请检查目标目录和工作树列表。', message)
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
    case 'SVN checkout connection timed out':
      return t('SVN 连接超时。', message)
    case 'The SVN checkout source or account changed. Review it again':
      return t('SVN 来源或账号已变化，请重新审阅。', message)
    case 'The SVN checkout contains a linked, reserved or aliased entry':
      return t('SVN 工作副本包含链接、保留名称或同名路径。', message)
    default:
      if (operation === 'svnCheckout') return t('SVN 检出请求失败。请检查仓库目录、认证和目标路径。', message)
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

function checkoutUrl(value: string) {
  if (/[\s\\?#]/u.test(value)) return null
  try {
    const url = new URL(value)
    return ['https:', 'http:', 'svn:', 'file:'].includes(url.protocol) && !url.username && !url.password
      && (url.protocol === 'file:' ? !url.host : !!url.host) ? url : null
  } catch { return null }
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
    {review.source && <p className="field">{review.source.type === 'local' ? t('本地 bare 来源', 'Local bare source') : t('来源', 'Source')}
      <strong>{'path' in review.source ? review.source.path : review.source.url}</strong></p>}
    {review.source?.type === 'worktree' && <p className="field">{review.source.detached
      ? t('分离 HEAD', 'Detached HEAD') : t('附加到分支', 'Attach to branch')}
      <code>{review.source.reference} · {review.source.revision}</code></p>}
    {review.source?.type === 'svn' && <>
      <p>{t('检出修订', 'Checkout revision')} <code>r{review.source.revision}</code></p>
      {review.source.authenticated && <p>{review.source.remember ? t('检出后将保存此工作副本的账号。', 'Save the account for this working copy after checkout.')
        : t('检出会使用所选 SVN 账号。', 'Use the selected SVN account for checkout.')}</p>}
    </>}
    <p className="field">{review.operation === 'init'
      ? t('将在所列空目录下创建 .git。', 'Create .git in the listed empty directory.')
      : review.operation === 'svnCheckout' ? t('检出到所列新目录，并忽略外部项。', 'Check out into the listed new directory and ignore externals.')
      : review.operation === 'worktree' ? t('将所列提交检出到目标空目录。', 'Check out the listed commit into the empty destination.')
      : t('将在所列新目录中克隆并检出默认分支。', 'Clone into the listed new directory and check out the default branch.')}
      {review.source?.type === 'https' && <> {t('确认后将连接所列 HTTPS 地址。', 'Confirming connects to the listed HTTPS URL.')}</>}</p>
    <p className="field muted">{t(`确认仅可使用一次，有效期 ${review.expiresInSeconds} 秒。`, `This confirmation is single use and expires in ${review.expiresInSeconds} seconds.`)}</p>
    <div className="dialog-actions">
      <button disabled={busy} onClick={onBack}>{t('返回', 'Back')}</button>
      <button className="primary" disabled={busy} onClick={onConfirm}>
        {review.operation === 'init' ? t('确认初始化', 'Confirm initialization')
          : review.operation === 'clone' ? t('确认克隆', 'Confirm clone') : t('确认检出', 'Confirm checkout')}
      </button>
    </div>
  </>
}

export function GitCreationPanel({ operation, busy, onBusy, onClose, onCreated, worktree, t }: {
  operation: Operation
  busy: boolean
  onBusy: (busy: boolean) => void
  onClose: () => void
  onCreated: (workspace: WorkspaceState, accountSaveFailed: boolean, createdWorktree: string | null) => void
  worktree?: Extract<GitCreation, { type: 'worktree' }>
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
  const [authenticate, setAuthenticate] = useState(false)
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [remember, setRemember] = useState(false)
  const [connection, setConnection] = useState('')
  const inFlight = useRef(false)
  const endpoint = httpsUrl(url.trim())
  const source: Extract<GitCreation, { type: 'clone' }>['source'] | null =
    type === 'local' ? local && { type, id: local.id } : endpoint && { type, url: endpoint.href }
  const svnEndpoint = operation === 'svnCheckout' ? checkoutUrl(url.trim()) : null
  const svnLogin = authenticate && svnEndpoint?.protocol === 'https:' ? { username: username.trim(), password } : null
  const canCheckout = !!svnEndpoint && (!svnLogin || !!svnLogin.username)

  async function run(action: () => Promise<void>) {
    if (busy || inFlight.current) return
    inFlight.current = true
    onBusy(true)
    setError('')
    setConnection('')
    try { await action() }
    catch (reason) { setError(creationError(reason, t, operation)) }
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
          : operation === 'worktree' ? worktree ?? null
          : operation === 'svnCheckout' ? svnEndpoint && canCheckout && name.trim()
            ? { type: 'svnCheckout', name: name.trim(), url: svnEndpoint.href, login: svnLogin, remember } : null
          : source && { type: 'clone', name: name.trim(), source }
        if (action) setReview(await api.prepareGitCreation(pageId, action))
      }
    })
  }

  function confirm() {
    if (!review) return
    void run(async () => {
      setReview(null)
      const { workspace, accountSaveFailed, createdWorktree } = await api.executeGitCreation(review.id)
      onCreated(workspace, accountSaveFailed, createdWorktree)
    })
  }

  return <>
    {error && <p className="error-text" role="alert">{error}</p>}
    {busy && <p className="field muted" role="status">{operation === 'svnCheckout'
      ? t('正在处理 SVN 请求…', 'Working on the SVN request…') : t('正在处理 Git 请求…', 'Working on the Git request…')}</p>}
    {review ? <GitCreationConfirmation review={review} busy={busy} onBack={() => setReview(null)} onConfirm={confirm} t={t}/>
      : purpose ? <>
        <p className="field">{purpose === 'source' ? t('选择本地 bare Git 来源。', 'Choose the local bare Git source.')
          : operation === 'init' ? t('选择要初始化的空目录。', 'Choose the empty directory to initialize.')
          : operation === 'worktree' ? t('选择用作工作树的空目录。', 'Choose the empty directory for the worktree.')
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
        {operation === 'svnCheckout' && <>
          <label className="field">{t('SVN 仓库目录地址', 'SVN repository directory URL')}
            <input type="url" value={url} autoComplete="off" spellCheck={false} disabled={busy} maxLength={8192}
              onChange={event => {
                const next = event.target.value
                setUrl(next)
                setConnection('')
                const path = checkoutUrl(next.trim())?.pathname ?? ''
                if (!nameEdited) {
                  try { setName(suggestName(decodeURIComponent(path))) }
                  catch { setName(suggestName(path)) }
                }
              }}/>
          </label>
          <label className="field">{t('新文件夹名称', 'New folder name')}
            <input value={name} disabled={busy} maxLength={255} onChange={event => {
              setName(event.target.value)
              setNameEdited(true)
            }}/>
          </label>
          {svnEndpoint?.protocol === 'https:' && <fieldset disabled={busy}>
            <legend>{t('认证', 'Authentication')}</legend>
            <label><input type="checkbox" checked={authenticate} onChange={event => {
              setAuthenticate(event.target.checked)
              setConnection('')
              if (!event.target.checked) { setPassword(''); setRemember(false) }
            }}/>{t('指定账号（默认使用匹配的已保存账号）', 'Specify an account (otherwise use the matching saved account)')}</label>
            {authenticate && <>
              <label className="field">{t('用户名', 'Username')}<input value={username} maxLength={1024}
                autoComplete="off" onChange={event => { setUsername(event.target.value); setConnection('') }}/></label>
              <label className="field">{t('密码', 'Password')}<input type="password" value={password} maxLength={1024}
                autoComplete="off" onChange={event => { setPassword(event.target.value); setConnection('') }}/></label>
              <label><input type="checkbox" checked={remember} onChange={event => setRemember(event.target.checked)}/>
                {t('为检出的工作副本保存账号', 'Save account for the checked-out working copy')}</label>
            </>}
          </fieldset>}
          <div className="field">
            <button disabled={busy || !canCheckout} onClick={() => svnEndpoint && void run(async () => {
              const status = await api.testSvnCheckout(svnEndpoint.href, svnLogin)
              setConnection(t(`连接成功 · r${status.revision}`, `Connected · r${status.revision}`))
            })}>{t('测试连接', 'Test connection')}</button>
            {connection && <span role="status">{connection}</span>}
          </div>
        </>}
        {operation === 'init' && <p className="field">{t('初始化需要一个空目录。', 'Initialization requires an empty directory.')}</p>}
        {worktree && <p className="field">{t('检出来源', 'Checkout source')} <code>{worktree.reference.name} · {worktree.reference.revision}</code></p>}
        <div className="dialog-actions">
          <button disabled={busy} onClick={onClose}>{t('取消', 'Cancel')}</button>
          <button className="primary" disabled={busy || (operation === 'clone' && (!source || !name.trim()))
            || (operation === 'svnCheckout' && (!canCheckout || !name.trim()))}
            onClick={() => browse('target')}>{operation === 'init' || operation === 'worktree'
              ? t('选择目录…', 'Choose directory…') : t('选择父目录…', 'Choose parent directory…')}</button>
        </div>
      </>}
  </>
}
