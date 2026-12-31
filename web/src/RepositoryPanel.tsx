import { useEffect, useMemo, useState, type FormEvent } from 'react'
import { referenceRows } from './referenceTree'
import { api, type BranchReference, type ConflictSide, type GitOperationKind, type GitReference, type GitRemoteConfiguration, type GitRemoteStatus, type GitSyncOperation, type HistoryItem, type Kind, type RevisionDetails,
  type SvnPathInfo, type WriteAction, type FileSide, type SvnListing, type SvnRemotePath, type SvnRemoteStatus, type SvnAccountStatus, type ExportSource,
  type GitRebaseStep, type GitWorktree, type StashTarget, type SvnChangelist, type SvnWorkingCopyPlan } from './protocol'
import { PathRow } from './PathRow'
import { FilePreviewSide } from './FilePreviewView'

type Translate = (zh: string, en: string) => string
type Common = { id: string; t: Translate; onError: (reason: unknown) => void; onPrepare: (action: WriteAction) => void }

export function gitOperationTitle(kind: GitOperationKind, t: Translate) {
  switch (kind) {
    case 'rebase': return t('变基', 'Rebase')
    case 'merge': return t('合并', 'Merge')
    case 'cherryPick': return t('拣选', 'Cherry-pick')
    case 'revert': return t('反转提交', 'Revert commit')
  }
}

export function rebaseStepLabels(t: Translate): Record<GitRebaseStep['action'], string> {
  return {
    pick: t('保留', 'Pick'), reword: t('改写说明', 'Reword'),
    edit: t('暂停编辑', 'Edit'), squash: t('合并并保留说明', 'Squash'),
    fixup: t('合并并采用前一说明', 'Fixup'), drop: t('丢弃', 'Drop'),
  }
}

export function GitRebase({ id, base, target, head, branch, t, busy, onPrepare }: {
  id: string; base: string; target: string; head: string; branch: string; t: Translate; busy: boolean
  onPrepare: (action: WriteAction) => void
}) {
  const [onto, setOnto] = useState(base ? target || base : '')
  const [rows, setRows] = useState<{ commit: HistoryItem; step: GitRebaseStep }[] | null>(null)
  const [error, setError] = useState('')
  useEffect(() => {
    let active = true
    void api.gitRebaseCommits(id, base, head, branch).then(commits => {
      if (active) setRows(commits.map(commit => ({ commit, step: { commit: commit.id, action: 'pick', message: null } })))
    }, reason => { if (active) setError(String(reason)) })
    return () => { active = false }
  }, [id, base, head, branch])
  const destination = onto.trim().toLowerCase()
  const labels = rebaseStepLabels(t)
  const first = rows?.find(row => row.step.action !== 'drop')?.step.action
  const valid = rows?.length && (base || first) && first !== 'squash' && first !== 'fixup'
    && rows.every(({ step }) => step.action !== 'reword' || !!step.message?.trim())
    && (!base || /^([a-f0-9]{40}|[a-f0-9]{64})$/.test(destination))
  return <form className="repository-panel" onSubmit={event => {
    event.preventDefault()
    if (valid && rows) onPrepare({ type: 'startGitRebase', base, onto: destination, head, branch, steps: rows.map(row => row.step) })
  }}>
    <p>{t('当前分支', 'Current branch')} <code>{branch} · {head}</code></p>
    <p>{t('范围基线', 'Range base')} <code>{base || t('根提交', 'Root commit')}</code></p>
    {base && <label className="field">{t('目标提交（完整对象 ID）', 'Target commit (full object ID)')}
      <input value={onto} onChange={event => setOnto(event.target.value)} maxLength={64} required spellCheck={false}/>
    </label>}
    {error && <p role="alert" className="error-text">{error}</p>}
    {!rows && !error && <p role="status">{t('正在读取提交…', 'Reading commits…')}</p>}
    {rows && <ol className="picker-items">{rows.map(({ commit, step }, index) => {
      function move(delta: number) {
        setRows(current => {
          if (!current) return current
          const next = [...current]
          const destination = index + delta
          if (destination < 0 || destination >= next.length) return current
          const moved = next[index]
          next[index] = next[destination]
          next[destination] = moved
          return next
        })
      }
      function update(next: GitRebaseStep) {
        setRows(current => current?.map(row => row.commit.id === commit.id ? { ...row, step: next } : row) ?? null)
      }
      return <li className="field" key={commit.id}>
        <div><code>{commit.id.slice(0, 12)}</code> {commit.message}</div>
        <div className="actions compact">
          <label>{t('动作', 'Action')} <select value={step.action} disabled={busy} onChange={event => {
            const action = event.target.value as GitRebaseStep['action']
            update({ ...step, action, message: action === 'reword' ? commit.message : null })
          }}>{Object.entries(labels).map(([action, label]) => <option key={action} value={action}>{label}</option>)}</select></label>
          <button type="button" disabled={busy || index === 0} onClick={() => move(-1)}>{t('上移', 'Move up')}</button>
          <button type="button" disabled={busy || index + 1 === rows.length} onClick={() => move(1)}>{t('下移', 'Move down')}</button>
        </div>
        {step.action === 'reword' && <label className="field">{t('新提交说明', 'New commit message')}
          <textarea value={step.message ?? ''} maxLength={16384} required disabled={busy}
            onChange={event => update({ ...step, message: event.target.value })} />
        </label>}
      </li>
    })}</ol>}
    {(first === 'fixup' || first === 'squash') && <p role="status">{t('合并操作需要前一条保留的提交。', 'Squash and fixup require a preceding retained commit.')}</p>}
    <div className="dialog-actions"><button className="primary" disabled={busy || !valid}>
      {t('审阅变基计划', 'Review rebase plan')}
    </button></div>
  </form>
}

export function gitSyncTitle(operation: GitSyncOperation, t: Translate) {
  switch (operation) {
    case 'fetch': return t('获取远端分支', 'Fetch remote branch')
    case 'pullFastForward': return t('快进拉取', 'Fast-forward pull')
    case 'pullMerge': return t('合并拉取', 'Merge pull')
    case 'pullRebase': return t('变基拉取', 'Rebase pull')
    case 'push': return t('推送当前分支', 'Push current branch')
  }
}

export function GitRemoteDetails({ state, t }: { state: GitRemoteStatus; t: Translate }) {
  const relationship = {
    unfetched: t('远端提交尚未获取', 'Remote commit not fetched'),
    equal: t('本地和远端一致', 'Local and remote match'),
    behind: t('本地落后', 'Local is behind'),
    ahead: t('本地领先', 'Local is ahead'),
    diverged: t('本地和远端已分叉', 'Local and remote have diverged'),
    unrelated: t('历史不相关', 'Unrelated histories'),
  }
  return <>
    <p>{t('本地分支', 'Local branch')} <code>{state.branch} · {state.head}</code></p>
    <p>{t('远端', 'Remote')} <code>{state.remote} · {state.endpoint}</code></p>
    <p>{t('远端分支', 'Remote branch')} <code>{state.remoteRef} · {state.remoteHead}</code></p>
    <p>{t('本地跟踪引用', 'Local tracking ref')} <code>{state.trackingRef} · {state.trackingHead ?? t('尚未获取', 'Not fetched')}</code></p>
    {state.mergeBase && <p>{t('共同祖先', 'Common ancestor')} <code>{state.mergeBase}</code></p>}
    <p>{relationship[state.relationship]}</p>
  </>
}

export function GitRemote({ id, t, onPrepare }: Pick<Common, 'id' | 't' | 'onPrepare'>) {
  const [state, setState] = useState<GitRemoteStatus | null>(null)
  const [error, setError] = useState('')
  const [attempt, setAttempt] = useState(0)
  useEffect(() => {
    let current = true
    void api.gitRemoteStatus(id).then(
      result => { if (current) setState(result) },
      reason => { if (current) setError(String(reason)) },
    )
    return () => { current = false }
  }, [id, attempt])
  const fetched = state?.trackingHead === state?.remoteHead
  const operations: GitSyncOperation[] = ['fetch', 'pullFastForward', 'pullMerge', 'pullRebase', 'push']
  const enabled = state && {
    fetch: true,
    pullFastForward: fetched && state.relationship === 'behind',
    pullMerge: fetched && state.relationship === 'diverged',
    pullRebase: fetched && state.relationship === 'diverged',
    push: state.relationship === 'ahead',
  }
  return <div className="confirmation">
    {error && <p className="error-text" role="alert">{error}</p>}
    {!state && !error && <p role="status">{t('正在检查远端…', 'Checking remote…')}</p>}
    {state && <GitRemoteDetails state={state} t={t}/>}
    <div className="dialog-actions">
      <button disabled={!state && !error} onClick={() => {
        setState(null); setError(''); setAttempt(previous => previous + 1)
      }}>{t('重新检查', 'Check again')}</button>
      {state && enabled && operations.map(operation => <button key={operation} disabled={!enabled[operation]}
        onClick={() => onPrepare({ type: 'gitSync', operation, state })}>{gitSyncTitle(operation, t)}…</button>)}
    </div>
    {state && !fetched && <p>{t('拉取前先获取当前远端提交。', 'Fetch the current remote commit before pulling.')}</p>}
  </div>
}

export function SvnAccount({ id, t, onSaved }: { id?: string; t: Translate; onSaved: () => void }) {
  const [status, setStatus] = useState<SvnAccountStatus | null>(null)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  useEffect(() => {
    let current = true
    void api.svnAccount(id).then(
      value => { if (current) setStatus(value) },
      reason => { if (current) setError(String(reason)) },
    )
    return () => { current = false }
  }, [id])
  async function save(form?: HTMLFormElement) {
    if (busy) return
    setBusy(true); setError('')
    const fields = form && new FormData(form)
    const endpoint = fields?.get('origin')?.toString()
    const login = fields ? { username: String(fields.get('username')), password: String(fields.get('password')) } : null
    form?.reset()
    try { await api.saveSvnAccount(id, endpoint, login); onSaved() }
    catch (reason) { setError(String(reason)); setBusy(false) }
  }
  return <>
    {error && <p className="error-text" role="alert">{error}</p>}
    {status && <form onSubmit={event => { event.preventDefault(); void save(event.currentTarget) }}>
      {id ? <p>{t('工作副本服务器', 'Working copy server')} <code>{status.origin ?? t('没有 HTTPS 地址', 'No HTTPS origin')}</code></p>
        : <label className="field">{t('服务器 HTTPS 源', 'HTTPS server origin')}
          <input name="origin" type="url" required defaultValue={status.origin ?? ''} placeholder="https://svn.example.org"/></label>}
      <label className="field">{t('用户名', 'Username')}<input name="username" required autoComplete="off" maxLength={1024}/></label>
      <label className="field">{t('密码', 'Password')}<input name="password" type="password" autoComplete="new-password" maxLength={1024}/></label>
      <div className="dialog-actions">
        {status.configured && <button type="button" disabled={busy} onClick={() => void save()}>{t('清除已保存账号', 'Clear saved account')}</button>}
        <button type="submit" className="primary" disabled={busy || (!!id && !status.origin)}>{t('保存', 'Save')}</button>
      </div>
    </form>}
  </>
}

export function SvnChangelists({ id, root, t }: Pick<Common, 'id' | 't'> & { root: string }) {
  const [lists, setLists] = useState<SvnChangelist[]>()
  const [failed, setFailed] = useState(false)
  const [selected, setSelected] = useState(0)
  const [filter, setFilter] = useState('')
  const [limit, setLimit] = useState(150)
  useEffect(() => {
    let current = true
    void api.svnChangelists(id).then(
      data => { if (current) setLists(data) },
      () => { if (current) setFailed(true) },
    )
    return () => { current = false }
  }, [id])
  if (failed) return <p className="error-text" role="alert">{t('无法读取本地变更列表。请检查工作副本，详细状态输出不能超过 6 MiB。',
    'Cannot read local changelists. Check the working copy. Verbose status must not exceed 6 MiB.')}</p>
  if (!lists) return <p role="status">{t('正在读取本地变更列表…', 'Reading local changelists…')}</p>
  const group = lists[selected]
  if (!group) return <p>{t('当前工作副本没有变更列表。', 'No changelists in this working copy.')}</p>
  const query = filter.toLowerCase()
  const paths = group.paths.filter(path => path.toLowerCase().includes(query))
  return <section className="repository-panel svn-lists">
    <label className="field">{t('变更列表', 'Changelist')}
      <select value={selected} onChange={event => {
        setSelected(event.currentTarget.selectedIndex); setFilter(''); setLimit(150)
      }}>
        {lists.map((list, i) => <option key={i} value={i}>{list.name} ({list.paths.length})</option>)}
      </select>
    </label>
    <label className="field">{t('筛选路径', 'Filter paths')}
      <input type="search" value={filter} onChange={event => { setFilter(event.target.value); setLimit(150) }}/>
    </label>
    <p className="muted" role="status">{paths.length} / {group.paths.length} · {t('包含未修改的文件', 'Includes unchanged files')}</p>
    <div className="scroll-list">
      {paths.length === 0 && <p>{t('没有匹配的路径。', 'No matching paths.')}</p>}
      {paths.slice(0, limit).map(path => <PathRow key={path} className="reference-row" root={root} path={path} t={t}>
        <code>{path}</code>
      </PathRow>)}
      {paths.length > limit && <button onClick={() => setLimit(limit + 150)}>{t('显示更多', 'Show more')}</button>}
    </div>
  </section>
}

export function SvnUpdates({ id, t, busy, onPrepare }: Pick<Common, 'id' | 't' | 'onPrepare'> & { busy: boolean }) {
  const [status, setStatus] = useState<SvnRemoteStatus | null>(null)
  const [error, setError] = useState('')
  const [limit, setLimit] = useState(150)
  useEffect(() => {
    let current = true
    void api.svnRemoteStatus(id).then(
      data => { if (current) setStatus(data) },
      reason => { if (current) setError(String(reason)) },
    )
    return () => { current = false }
  }, [id])
  if (error) return <p className="error-text" role="alert">{error}</p>
  if (!status) return <p role="status">{t('正在检查远端修订…', 'Checking remote revision…')}</p>
  return <>
    <p>{t('远端修订', 'Remote revision')} <code>r{status.revision}</code></p>
    <button disabled={busy} onClick={() => onPrepare({ type: 'svnUpdateWorkingCopy', target: status.revision })}>
      {t('审阅整个工作副本的更新…', 'Review entire working copy update…')}
    </button>
    {status.changes.length === 0 && <p>{t('当前工作副本没有待更新路径。', 'No incoming changes for this working copy.')}</p>}
    <ul className="picker-items">{status.changes.slice(0, limit).map(change => <li key={change.path}>
      <code>{change.path}</code> · {change.item} · {t('属性', 'Properties')} {change.properties}
      {change.localChange && <strong className="warning"> · {t('有本地变更', 'Local changes')}</strong>}
    </li>)}</ul>
    {status.changes.length > limit && <button onClick={() => setLimit(limit + 150)}>{t('显示更多', 'Show more')}</button>}
  </>
}

export function SvnWorkingCopyReview({ plan, reverse = false, t }: { plan: SvnWorkingCopyPlan; reverse?: boolean; t: Translate }) {
  const operation = {
    added: t('新增', 'Add'),
    deleted: t('删除', 'Delete'),
    modified: t('修改', 'Modify'),
  }
  return <div className="svn-working-copy-review">
    <dl>
      <dt>{t('当前目录与修订', 'Current directory and revision')}</dt>
      <dd><code>{plan.currentUrl}</code> · r{plan.currentRevision}</dd>
      <dt>{reverse ? t('反向合并的固定修订', 'Revision to reverse') : t('目标目录与固定修订', 'Target directory and fixed revision')}</dt>
      <dd><code>{plan.targetUrl}</code> · r{plan.targetRevision}</dd>
    </dl>
    <p className="warning">{reverse ? t(
      '将此修订的反向变更应用到整个本地工作副本。提交需另行确认。',
      'Apply the inverse of this revision throughout the local working copy. Committing it requires a separate confirmation.',
    ) : t(
      '操作会改写整个本地工作副本的 SVN 元数据，并应用下列文件和属性变更。已跟踪的删除项会从磁盘移除。外部项会被忽略。',
      'This changes SVN metadata throughout the local working copy and applies the file and property changes below. Listed tracked deletions are removed from disk. Externals are ignored.',
    )}</p>
    {plan.changes.length > 0
      ? <ul>{plan.changes.map(change => <li key={change.path}>
        {operation[change.operation]} · <code>{change.path}{change.kind === 'dir' && change.path !== '.' ? '/' : ''}</code>
        {change.properties && <> · {t('属性', 'Properties')}</>}
      </li>)}</ul>
      : <p>{t('工作文件与属性没有差异。', 'Working files and properties have no differences.')}</p>}
  </div>
}

export function IgnoredPaths({ id, t }: { id: string; t: Translate }) {
  const [listing, setListing] = useState<{ paths: string[]; truncated: boolean } | null>(null)
  const [error, setError] = useState('')
  const [query, setQuery] = useState('')
  const [limit, setLimit] = useState(150)
  useEffect(() => {
    let current = true
    void api.ignoredPaths(id).then(
      data => { if (current) setListing(data) },
      reason => { if (current) setError(String(reason)) },
    )
    return () => { current = false }
  }, [id])
  if (error) return <p className="error-text" role="alert">{error}</p>
  if (!listing) return <p role="status">{t('正在读取…', 'Reading…')}</p>
  if (!listing.paths.length) return <p>{t('没有忽略项', 'No ignored paths')}</p>
  const matches = listing.paths.filter(path => path.toLowerCase().includes(query.toLowerCase()))
  return <div className="repository-panel">
    <label className="field">{t('筛选忽略路径', 'Filter ignored paths')}
      <input type="search" value={query} onChange={event => { setQuery(event.target.value); setLimit(150) }}/>
    </label>
    {listing.truncated && <p role="status">{t('仅显示前 2,048 项。', 'The first 2,048 paths are available.')}</p>}
    <div className="scroll-list">
      {matches.slice(0, limit).map(path => <div key={path} className="reference-row"><code>{path}</code></div>)}
      {!matches.length && <p>{t('没有匹配路径', 'No matching paths')}</p>}
      {matches.length > limit && <button onClick={() => setLimit(limit + 150)}>{t('加载更多', 'Load more')}</button>}
    </div>
  </div>
}

export function GitStashes({ id, t, paths, canStashAll, onPrepare, onCompare, onHistory }: {
  id: string; t: Translate; paths: string[]; canStashAll: boolean; onPrepare: (action: WriteAction) => void
  onCompare: (base: string, target: string) => void
  onHistory: (stash: StashTarget) => void
}) {
  const [items, setItems] = useState<Awaited<ReturnType<typeof api.gitStashes>> | null>(null)
  const [error, setError] = useState('')
  const [entry, setEntry] = useState(0)
  const [restoreIndex, setRestoreIndex] = useState(false)
  const [scope, setScope] = useState(paths.length ? 'selected' : 'all')
  const selected = items?.find(item => item.entry === entry)
  useEffect(() => {
    let current = true
    void api.gitStashes(id).then(
      data => { if (current) setItems(data) },
      reason => { if (current) setError(String(reason)) },
    )
    return () => { current = false }
  }, [id])
  return <div className="repository-panel stash-panel">
    {error && <p className="error-text" role="alert">{error}</p>}
    {!error && !items && <p role="status">{t('正在读取…', 'Reading…')}</p>}
    {items && !items.length && <p>{t('没有贮藏', 'No stashes')}</p>}
    {selected && <fieldset>
      <legend>{t('现有贮藏', 'Existing stashes')}</legend>
      <label className="field">{t('贮藏条目', 'Stash entry')}
        <select value={entry} onChange={event => setEntry(Number(event.target.value))}>
          {items?.map(item => <option key={item.entry} value={item.entry}>
            {`stash@{${item.entry}} · ${item.revision.slice(0, 12)} · ${item.subject}`}
          </option>)}
        </select>
      </label>
      <label><input type="checkbox" checked={restoreIndex} onChange={event => setRestoreIndex(event.target.checked)}/>
        {t('恢复原暂存区状态', 'Restore the original index state')}
      </label>
      <p>{t('暂存内容与贮藏的工作树内容不同时，可使用「应用」保留条目，或勾选恢复暂存区后再弹出。',
        'If staged changes differ from the stashed working tree, apply to keep the entry or enable Restore index before popping.')}</p>
      <div className="dialog-actions">
        <button onClick={() => onCompare(selected.base, selected.revision)}>{t('查看差异', 'View diff')}</button>
        <button onClick={() => onHistory(selected)}>{t('查看贮藏历史', 'View stash history')}</button>
        <button onClick={() => onPrepare({ type: 'applyStash', stash: selected, restoreIndex })}>{t('应用…', 'Apply…')}</button>
        <button onClick={() => onPrepare({ type: 'popStash', stash: selected, restoreIndex })}>{t('弹出…', 'Pop…')}</button>
        <button onClick={() => onPrepare({ type: 'dropStash', stash: selected })}>{t('删除…', 'Drop…')}</button>
      </div>
      <form key={entry} onSubmit={event => {
        event.preventDefault()
        const message = String(new FormData(event.currentTarget).get('message')).trim()
        onPrepare({ type: 'renameStash', stash: selected, message })
      }}>
        <label className="field">{t('新贮藏说明', 'New stash message')}<input name="message" required maxLength={256}/></label>
        <div className="dialog-actions"><button type="submit">{t('重命名…', 'Rename…')}</button></div>
      </form>
    </fieldset>}
    {(paths.length > 0 || canStashAll) && <form onSubmit={event => {
      event.preventDefault()
      const fields = new FormData(event.currentTarget)
      const message = String(fields.get('message')).trim()
      if (scope === 'all') onPrepare({ type: 'stashAll', message, includeUntracked: fields.has('includeUntracked') })
      else onPrepare({ type: 'stashSelected', paths, message })
    }}>
      <fieldset>
        <legend>{t('新建贮藏', 'New stash')}</legend>
        <label className="field">{t('贮藏范围', 'Stash scope')}
          <select value={scope} onChange={event => setScope(event.target.value)}>
            {paths.length > 0 && <option value="selected">{t('所选未暂存文件', 'Selected unstaged files')} · {paths.length}</option>}
            {canStashAll && <option value="all">{t('所有已跟踪改动', 'All tracked changes')}</option>}
          </select>
        </label>
        {scope === 'all' && <label><input name="includeUntracked" type="checkbox"/>
          {t('包含未跟踪文件', 'Include untracked files')}
        </label>}
        <label className="field">{t('贮藏说明', 'Stash message')}<input name="message" required maxLength={256}/></label>
        <div className="dialog-actions"><button type="submit">{t('核对贮藏范围…', 'Review stash scope…')}</button></div>
      </fieldset>
    </form>}
  </div>
}

export function GitWorktrees({ id, t }: Pick<Common, 'id' | 't'>) {
  const [items, setItems] = useState<GitWorktree[]>()
  const [error, setError] = useState(false)
  useEffect(() => {
    let current = true
    void api.gitWorktrees(id).then(
      data => { if (current) setItems(data) },
      () => { if (current) setError(true) },
    )
    return () => { current = false }
  }, [id])
  if (error) return <p className="error-text" role="alert">{t('无法读取 Git 工作树登记。', 'Could not read the Git worktree registry.')}</p>
  if (!items) return <p role="status">{t('正在读取…', 'Reading…')}</p>
  return <ul className="repository-panel git-worktrees">
    {items.map((item, index) => <li key={item.path + '/' + index}>
      <code className="worktree-path"><bdi>{item.path}</bdi></code>
      <div>
        {item.main ? t('主工作树', 'Main worktree') : t('附加工作树', 'Linked worktree')}
        {' · '}
        {item.branch ? <bdi>{item.branch}</bdi> : <>{t('分离 HEAD', 'Detached HEAD')} <code>{item.revision}</code></>}
      </div>
      {item.lock !== null && <div>
        {t('已锁定', 'Locked')}{item.lock && <> · <bdi>{item.lock}</bdi></>}
      </div>}
    </li>)}
  </ul>
}

export function GitHeadLog({ id, t, onPrepare }: Pick<Common, 'id' | 't' | 'onPrepare'>) {
  const [items, setItems] = useState<Awaited<ReturnType<typeof api.gitHeadLog>> | null>(null)
  const [error, setError] = useState('')
  const [revision, setRevision] = useState('')
  useEffect(() => {
    let current = true
    void api.gitHeadLog(id).then(
      data => { if (current) setItems(data) },
      reason => { if (current) setError(String(reason)) },
    )
    return () => { current = false }
  }, [id])
  if (error) return <p className="error-text" role="alert">{error}</p>
  if (!items) return <p role="status">{t('正在读取…', 'Reading…')}</p>
  if (!items.length) return <p>{t('没有 HEAD 引用日志', 'No HEAD reflog entries')}</p>
  return <div className="repository-panel">
    <div className="scroll-list">
      {items.map((item, index) => <div className="reference-row" key={item.revision + '/' + index}>
        <code title={item.revision}>{item.revision.slice(0, 12)}</code>
        <span>{item.selector} · {item.action}</span>
        <button type="button" aria-pressed={revision === item.revision} onClick={() => setRevision(item.revision)}>
          {t('选作恢复点', 'Select recovery point')}
        </button>
      </div>)}
    </div>
    {revision && <form onSubmit={event => {
      event.preventDefault()
      const name = String(new FormData(event.currentTarget).get('branch'))
      onPrepare({ type: 'createReference', kind: 'branch', name, revision })
    }}>
      <p><code>{revision}</code></p>
      <label className="field">{t('恢复分支名称', 'Recovery branch name')}
        <input name="branch" required maxLength={255}/>
      </label>
      <div className="dialog-actions"><button type="submit">{t('核对恢复分支…', 'Review recovery branch…')}</button></div>
    </form>}
  </div>
}

export function GitConflict({ id, path, t, onPrepare, busy, rebasing }: Pick<Common, 'id' | 't' | 'onPrepare'> & {
  path: string; busy: boolean; rebasing: boolean
}) {
  const [side, setSide] = useState<ConflictSide>('ours')
  const [preview, setPreview] = useState<Awaited<ReturnType<typeof api.gitConflictPreview>>>()
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(true)
  const [editor, setEditor] = useState<Awaited<ReturnType<typeof api.gitConflictEditor>>>()
  const [editorError, setEditorError] = useState('')
  const [editing, setEditing] = useState(false)
  const [text, setText] = useState('')
  const labels = {
    base: t('共同基线', 'Common base'),
    ours: rebasing ? t('目标侧（含已重放提交）', 'Target side (with replayed commits)') : t('当前侧', 'Current side'),
    theirs: rebasing ? t('正在重放的提交', 'Commit being replayed') : t('传入侧', 'Incoming side'),
  }
  useEffect(() => {
    let current = true
    void api.gitConflictPreview(id, path, side).then(
      data => { if (current) { setPreview(data); setLoading(false) } },
      reason => { if (current) { setError(String(reason)); setLoading(false) } },
    )
    return () => { current = false }
  }, [id, path, side])
  useEffect(() => {
    let current = true
    void api.gitConflictEditor(id, path).then(data => {
      if (current) { setEditor(data); setText(data.editable?.text ?? '') }
    }, reason => { if (current) setEditorError(String(reason)) })
    return () => { current = false }
  }, [id, path])
  const editable = editor?.editable
  return <div className="repository-panel">
    <p><code>{path}</code></p>
    <div className="actions">
      {(Object.keys(labels) as ConflictSide[]).map(option =>
        <button key={option} disabled={busy || loading} aria-pressed={!editing && option === side} onClick={() => {
          setEditing(false)
          if (option === side) return
          setError(''); setPreview(undefined); setLoading(true); setSide(option)
        }}>{labels[option]}</button>)}
      {editable && <button disabled={busy} aria-pressed={editing} onClick={() => setEditing(true)}>{t('编辑工作文件', 'Edit working file')}</button>}
    </div>
    {editorError && <p className="error-text" role="alert">{editorError}</p>}
    {editor && !editable && <p>{editor.workingSha256 === null
      ? t('工作文件已不存在。可以单独暂存该路径，记录删除。', 'The working file is absent. Stage this path separately to record the deletion.')
      : t('此工作文件的编码或换行格式不支持安全编辑。', 'The working file encoding or line endings prevent safe editing.')}</p>}
    {!editing && loading && <p role="status">{t('正在读取…', 'Reading…')}</p>}
    {!editing && error && <p className="error-text" role="alert">{error}</p>}
    {!editing && preview !== undefined && <FilePreviewSide side={preview?.file ?? null} title={labels[side]} t={t}/>}
    {!editing && preview && side !== 'base' && <div className="dialog-actions">
      <button disabled={busy} onClick={() => onPrepare({ type: 'chooseConflictSide', path, side, object: preview.object })}>
        {t('核对所选版本…', 'Review selected side…')}
      </button>
    </div>}
    {!editing && editor && editor.workingSha256 && editor.deletedSide === side && <div className="dialog-actions">
      <button disabled={busy} onClick={() => onPrepare({ type: 'resolveGitConflict', path, snapshot: editor.snapshot,
        resolution: { type: 'delete', side } })}>{t('核对删除工作文件…', 'Review working-file deletion…')}</button>
    </div>}
    {editing && editable && editor && <>
      <label className="field">{t('工作文件内容', 'Working file content')}
        <textarea className="conflict-editor" rows={12} spellCheck={false} maxLength={2 * 1024 * 1024}
          value={text} onChange={event => setText(event.target.value)}/>
      </label>
      <p>{editable.format.encoding} · {editable.format.lineEnding}</p>
      <p>{t('保存只写入工作区。核对结果后，请单独暂存该文件以解决冲突。', 'Saving writes to the working tree. Review the result and stage the file separately to resolve the conflict.')}</p>
      <div className="dialog-actions"><button disabled={busy || text === editable.text}
        onClick={() => onPrepare({ type: 'resolveGitConflict', path, snapshot: editor.snapshot, resolution: { type: 'edit', text } })}>
        {t('核对编辑结果…', 'Review edited result…')}</button></div>
    </>}
  </div>
}

export function GitTree({ id, revision, t, onExport }: {
  id: string; revision: string; t: Translate; onExport: (source: ExportSource) => void
}) {
  const [directory, setDirectory] = useState('')
  const [listing, setListing] = useState<Awaited<ReturnType<typeof api.gitTree>>>()
  const [path, setPath] = useState('')
  const [file, setFile] = useState<FileSide>()
  const [error, setError] = useState('')
  const [filter, setFilter] = useState('')
  const [limit, setLimit] = useState(150)
  useEffect(() => {
    let current = true
    void api.gitTree(id, revision, directory).then(
      data => { if (current) setListing(data) },
      reason => { if (current) setError(String(reason)) },
    )
    return () => { current = false }
  }, [id, revision, directory])
  useEffect(() => {
    if (!path) return
    let current = true
    void api.gitTreePreview(id, revision, path).then(
      data => { if (current) setFile(data) },
      reason => { if (current) setError(String(reason)) },
    )
    return () => { current = false }
  }, [id, revision, path])

  function navigate(next: string) {
    setDirectory(next); setListing(undefined); setPath(''); setFile(undefined); setError('')
    setFilter(''); setLimit(150)
  }

  const matches = listing?.entries.filter(entry => entry.name.toLowerCase().includes(filter.toLowerCase())) ?? []
  const loading = !error && (!listing || (path !== '' && !file))
  return <div className="repository-panel">
    <p><code title={revision}>{revision.slice(0, 12)}</code> · <code>/{directory}</code></p>
    <button disabled={!directory || loading} onClick={() => navigate(directory.split('/').slice(0, -1).join('/'))}>
      {t('上一级', 'Parent directory')}
    </button>
    {listing && <>
      <label className="field">{t('筛选目录条目', 'Filter directory entries')}
        <input type="search" value={filter} onChange={event => { setFilter(event.target.value); setLimit(150) }}/>
      </label>
      <div className="scroll-list">
        {matches.slice(0, limit).map(entry => <div key={entry.name} className="reference-row">
          {entry.kind === 'file' || entry.kind === 'directory' ? <button disabled={loading} onClick={() => {
            const next = directory ? directory + '/' + entry.name : entry.name
            if (entry.kind === 'directory') navigate(next)
            else if (next !== path) { setPath(next); setFile(undefined); setError('') }
          }}>{entry.name}{entry.kind === 'directory' ? '/' : ''}</button> :
            <span>{entry.name} · {entry.kind === 'link' ? t('符号链接', 'Symbolic link') : t('子模块', 'Submodule')}</span>}
        </div>)}
        {!matches.length && <p>{t('没有匹配条目', 'No matching entries')}</p>}
        {matches.length > limit && <button onClick={() => setLimit(limit + 150)}>{t('加载更多', 'Load more')}</button>}
        {listing.truncated && <p>{t('目录超过显示上限。', 'This directory exceeds the display limit.')}</p>}
      </div>
    </>}
    {loading && <p role="status">{t('正在读取…', 'Reading…')}</p>}
    {error && <p className="error-text" role="alert">{error}</p>}
    {file && <>
      <button onClick={() => onExport({ type: 'gitFile', repositoryId: id, revision, path, sha256: file.sha256 })}>
        {t('另存选中文件…', 'Save selected file as…')}
      </button>
      <FilePreviewSide title={path} side={file} t={t}/>
    </>}
  </div>
}

export function RevisionPanel({ root, id, item, kind, t, onError, onCompare, onBrowseTree, onReverseFile, onReverseRevision }: {
  root: string; id: string; item: HistoryItem; kind: Kind; t: Translate
  onError: (reason: unknown) => void; onCompare: (base: string, target: string, path?: string) => void
  onBrowseTree: () => void
  onReverseFile: (path: string, change: string) => void
  onReverseRevision: (change: string) => void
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
    {kind === 'git' && <button onClick={onBrowseTree}>{t('浏览文件树…', 'Browse file tree…')}</button>}
    {data && data.parents.length > 1 && <label className="field">{t('对比父提交', 'Compare parent')}
      <select value={base} onChange={event => { setLoading(true); setLimit(150); setParent(event.target.value) }}>
        {data.parents.map((value, index) => <option key={value} value={value}>{index + 1} · {value}</option>)}
      </select>
    </label>}
    {loading && <p role="status">{t('正在读取…', 'Reading…')}</p>}
    {data && !loading && <>
      {base && <button onClick={() => onCompare(base, item.id)}>{t('比较修订', 'Compare revisions')}</button>}
      {kind === 'svn' && base && data.files.length > 0 && <button onClick={() => onReverseRevision(item.id)}>
        {t('预览整修订反向合并…', 'Preview whole revision reverse merge…')}
      </button>}
      <div className="scroll-list">
        {data.files.slice(0, limit).map(file => <PathRow key={file.path} root={root} path={file.path} t={t} className="reference-row">
          <code>{file.action}</code><span>{file.path}</span>
          {base && file.path !== '.' && <button onClick={() => onCompare(base, item.id, file.path)}>
            {t('文件差异', 'File diff')}</button>}
          {kind === 'svn' && base && file.path !== '.' && file.action === 'M' &&
            <button onClick={() => onReverseFile(file.path, item.id)}>{t('预览反向合并…', 'Preview reverse merge…')}</button>}
        </PathRow>)}
        {!data.files.length && <p>{t('当前范围没有路径变更', 'No changed paths in this scope')}</p>}
        {data.files.length > limit && <button onClick={() => setLimit(limit + 150)}>{t('加载更多', 'Load more')}</button>}
      </div>
    </>}
  </div>
}

const defaultFolders: ReadonlySet<string> = new Set()

const historyBranchLimit = 64

export function GitReferences({ id, t, onError, onPrepare, historyBranches, onHistory, branch, version, busy, onVisibility, onWorktree }: Common & {
  branch: string; version: string; historyBranches?: BranchReference[]; busy: boolean
  onHistory: (branches: BranchReference[], direct?: boolean) => void
  onWorktree: (branch: BranchReference) => void
  onVisibility: (branch: BranchReference, hidden: boolean) => Promise<boolean>
}) {
  const [selected, setSelected] = useState<BranchReference[]>(() => historyBranches ?? [])
  const [folders, setFolders] = useState(defaultFolders)
  const [folderError, setFolderError] = useState<'read' | 'write' | null>(null)
  const [items, setItems] = useState<GitReference[] | null>(null)
  const [rename, setRename] = useState<{ name: string; revision: string } | null>(null)
  const [tracking, setTracking] = useState<GitReference | null>(null)
  const [checkout, setCheckout] = useState<GitReference | null>(null)
  const [filter, setFilter] = useState('')
  const [pinnedOnly, setPinnedOnly] = useState(false)
  const [limit, setLimit] = useState(150)
  const [createKind, setCreateKind] = useState('branch')
  useEffect(() => {
    let current = true
    void Promise.all([api.gitReferences(id), api.gitReferenceFolders(id).catch(() => null)]).then(
      ([data, saved]) => {
        if (!current) return
        if (saved === null) setFolderError('read')
        else setFolders(new Set(saved))
        // A hidden branch may have been opened directly, without joining the filter.
        const hidden = new Set(data.filter(item => item.hidden).map(item => item.name))
        setSelected(previous => previous.filter(item => !hidden.has(item.name)))
        setItems(data)
      },
      error => { if (current) { setItems([]); onError(error) } },
    )
    return () => { current = false }
  }, [id])

  function create(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const fields = new FormData(event.currentTarget)
    const name = String(fields.get('name'))
    const revision = String(fields.get('revision'))
    if (createKind === 'annotated') {
      onPrepare({ type: 'createAnnotatedTag', name, revision, message: String(fields.get('message')) })
    } else if (createKind === 'checkout') {
      onPrepare({ type: 'createBranchAndSwitch', name, revision })
    } else {
      onPrepare({ type: 'createReference', kind: createKind === 'tag' ? 'tag' : 'branch', name, revision })
    }
  }

  // Keep the original tips across filtering and reopening. Never silently rebind a moved branch.
  const tips = useMemo(() => {
    const result = new Map<string, string>()
    for (const item of items ?? []) {
      if (!item.symbolic && (item.name.startsWith('refs/heads/') || item.name.startsWith('refs/remotes/'))) {
        result.set(item.name, item.revision)
      }
    }
    return result
  }, [items])
  const stale = items !== null && selected.some(item => tips.get(item.name) !== item.revision)
  function toggleBranch(reference: BranchReference) {
    setSelected(previous => {
      const remaining = previous.filter(item => item.name !== reference.name)
      if (remaining.length !== previous.length) return remaining
      return previous.length < historyBranchLimit ? [...previous, reference] : previous
    })
  }
  async function changeVisibility(reference: BranchReference, hidden: boolean, select = false) {
    if (!await onVisibility(reference, hidden)) return
    setItems(previous => previous?.map(item => item.name === reference.name ? { ...item, hidden } : item) ?? null)
    if (hidden) setSelected(previous => previous.filter(item => item.name !== reference.name))
    else if (select) toggleBranch(reference)
  }
  const [filteredFolders, setFilteredFolders] = useState(defaultFolders)
  const search = filter.trim().toLowerCase()
  const filtering = !!search || pinnedOnly
  const toggled = filtering ? filteredFolders : folders
  const { rows, more } = useMemo(() => referenceRows(items ?? [], search, pinnedOnly, toggled, limit),
    [items, search, pinnedOnly, toggled, limit])
  const titles = {
    pinned: t('已固定分支', 'Pinned branches'), local: t('分支列表', 'Local branches'),
    remote: t('远端仓库', 'Remotes'), tags: t('标签', 'Tags'),
  }
  function saveFolders(next: ReadonlySet<string>) {
    setFolders(next)
    void api.saveGitReferenceFolders(id, [...next]).then(
      () => setFolderError(null), () => setFolderError('write'),
    )
  }
  function toggleFolder(key: string) {
    const next = new Set(toggled)
    if (!next.delete(key)) next.add(key)
    if (filtering) setFilteredFolders(next)
    else if (folderError === 'read') setFolders(next)
    else saveFolders(next)
  }
  function resetResults() {
    setFilteredFolders(defaultFolders)
    setLimit(150)
  }
  const remotes = items?.filter(item => item.name.startsWith('refs/remotes/') && !item.symbolic) ?? []
  return <div className="repository-panel git-references" inert={busy} aria-busy={busy}>
    <label className="field">{t('筛选引用', 'Filter references')}
      <input type="search" value={filter} onChange={event => { setFilter(event.target.value); resetResults() }}/>
    </label>
    <label><input type="checkbox" checked={pinnedOnly}
      onChange={event => { setPinnedOnly(event.target.checked); resetResults() }}/> {t('仅固定分支', 'Pinned branches only')}</label>
    <div className="actions history-selection">
      <span role="status">{t('已选分支', 'Selected branches')}: {selected.length}/{historyBranchLimit}</span>
      <button className="primary" disabled={!items || !selected.length || stale} onClick={() => onHistory([...selected])}>
        {t('查看所选分支历史', 'View selected branch history')}</button>
      <button disabled={!selected.length} onClick={() => setSelected([])}>{t('清除选择', 'Clear selection')}</button>
    </div>
    {stale && <p role="alert" className="warning">{t('所选分支已变化或不可用，请移除后重新选择。',
      'A selected branch changed or is unavailable. Remove it and select again.')}</p>}
    {selected.length > 0 && <div className="actions compact history-scope">
      {selected.map(item => <button key={item.name} title={item.revision} onClick={() => toggleBranch(item)}
        className={items && tips.get(item.name) !== item.revision ? 'warning' : undefined}
        aria-label={t(`移除 ${item.name}`, `Remove ${item.name}`)}>{item.name} ×</button>)}
    </div>}
    {folderError === 'read' && <p role="status">{t('无法读取展开偏好。本次展开或折叠不会保存。',
      'Could not load folder preferences. Changes will not be saved in this dialog.')}</p>}
    {folderError === 'write' && <p role="status">{t('未能保存展开偏好。', 'Could not save folder preferences.')} {' '}
      <button onClick={() => saveFolders(defaultFolders)}>{t('恢复默认展开状态', 'Reset folder expansion')}</button></p>}
    <div className="scroll-list">
      {items === null && <p role="status">{t('正在读取…', 'Reading…')}</p>}
      {items !== null && !rows.length && <p>{t('没有匹配的引用', 'No matching references')}</p>}
      {rows.map(row => {
        const style = { paddingInlineStart: `${Math.min(row.depth, 8) * 1.1 + 0.4}rem` }
        if (row.kind === 'folder') return <button key={row.key} className="reference-folder" style={style}
          aria-expanded={row.expanded} onClick={() => toggleFolder(row.key)}>
          {row.label || titles[row.section]}</button>
        const item = row.item
        const local = item.name.startsWith('refs/heads/')
        const tag = item.name.startsWith('refs/tags/')
        const remote = !local && !tag
        const name = item.name.slice(local ? 'refs/heads/'.length : tag ? 'refs/tags/'.length : 'refs/remotes/'.length)
        const active = local && name === branch
        const reference = { name: item.name, revision: item.revision }
        const distance = item.upstream_distance
        let upstreamHint: string | undefined
        let upstreamBadge = ''
        if (local && !item.symbolic) {
          if (distance?.status === 'known') {
            const { ahead, behind } = distance
            if (ahead && behind) {
              upstreamBadge = `${ahead}↑ ${behind}↓`
              upstreamHint = t(`领先上游 ${ahead} 个提交，落后 ${behind} 个提交`,
                `Upstream difference: ${ahead} ahead, ${behind} behind`)
            } else if (ahead) {
              upstreamBadge = `${ahead}↑`
              upstreamHint = t(`领先上游 ${ahead} 个提交`, `Commits ahead of upstream: ${ahead}`)
            } else if (behind) {
              upstreamBadge = `${behind}↓`
              upstreamHint = t(`落后上游 ${behind} 个提交`, `Commits behind upstream: ${behind}`)
            } else {
              upstreamHint = t('与上游同步', 'In sync with upstream')
            }
          } else if (distance?.status === 'gone') {
            upstreamHint = t('上游引用已失效', 'Upstream reference is gone')
            upstreamBadge = upstreamHint
          } else if (distance?.status === 'unknown' || item.upstream) {
            upstreamHint = t('无法确定上游差异', 'Upstream difference unavailable')
            upstreamBadge = upstreamHint
          } else {
            upstreamHint = t('无上游', 'No upstream')
          }
        }
        const checked = selected.some(entry => entry.name === item.name)
        const historyLabel = item.hidden
          ? t(`取消隐藏并选择 ${item.name} 查看历史`, `Unhide and select ${item.name} for history`)
          : t(`选择 ${item.name} 查看历史`, `Select ${item.name} for history`)
        const visibilityLabel = item.hidden
          ? t(`在提交列表中显示 ${item.name}`, `Show ${item.name} in history`)
          : t(`在提交列表中隐藏 ${item.name}`, `Hide ${item.name} from history`)
        return <div key={item.name} className="reference-row" style={style} role={upstreamHint ? 'group' : undefined}
          aria-label={upstreamHint ? item.name : undefined} aria-description={upstreamHint}>
          {tips.has(item.name) && <input type="checkbox" aria-label={historyLabel} title={historyLabel}
            checked={checked} disabled={busy || (!checked && selected.length >= historyBranchLimit)}
            onChange={() => item.hidden ? void changeVisibility(reference, false, true) : toggleBranch(reference)}/>}
          <code title={upstreamHint ? `${item.revision}\n${upstreamHint}` : item.revision}>{item.name}</code>
          {active && <span>{t('当前', 'Current')}</span>}
          {item.annotated && <span>{t('附注标签', 'Annotated tag')}</span>}
          {item.upstream && <span title={item.upstream}>→ {item.upstream}</span>}
          {upstreamBadge && <span className="muted" aria-hidden="true" title={upstreamHint}>{upstreamBadge}</span>}
          {tag && !item.symbolic && <button onClick={() => onHistory([reference], true)}>
            {t('标签历史', 'Tag history')}</button>}
          {!tag && !item.symbolic && <>
            {item.hidden && <span className="muted">{t('历史中已隐藏', 'Hidden from history')}</span>}
            <button onClick={() => onHistory([reference], true)}>{t('分支历史', 'Branch history')}</button>
            <button onClick={() => onWorktree(reference)}>{t('检出为工作树…', 'Check out as worktree…')}</button>
            <button className="branch-visibility" aria-label={visibilityLabel} title={visibilityLabel} disabled={busy}
              onClick={() => void changeVisibility(reference, !item.hidden)}>
              {item.hidden ? t('取消隐藏', 'Unhide') : t('从历史隐藏', 'Hide from history')}</button>
            <button onClick={() => onPrepare({ type: 'pinBranch', reference, pinned: !item.pinned })}>
              {item.pinned ? t('取消固定…', 'Unpin…') : t('固定…', 'Pin…')}</button>
          </>}
          {!active && !item.symbolic && local && <button onClick={() => onPrepare({
            type: 'switchBranch', name, revision: item.revision,
          })}>{t('切换…', 'Switch…')}</button>}
          {!item.symbolic && local && <button onClick={() => { setTracking(null); setCheckout(null); setRename({ name, revision: item.revision }) }}>
            {t('重命名…', 'Rename…')}</button>}
          {!item.symbolic && local && (remotes.length > 0 || item.upstream) &&
            <button onClick={() => { setRename(null); setCheckout(null); setTracking(item) }}>{t('上游…', 'Upstream…')}</button>}
          {remote && !item.symbolic && <>
            <button onClick={() => { setRename(null); setTracking(null); setCheckout(item) }}>
              {t('检出并跟踪…', 'Check out and track…')}</button>
            {branch && version && version !== item.revision && <button onClick={() => onPrepare({
              type: 'fastForwardBranch', upstream: reference,
            })}>{t('快进当前分支…', 'Fast-forward current branch…')}</button>}
          </>}
          {!active && !item.symbolic && (local || tag) && <button onClick={() => onPrepare({
            type: 'deleteReference', kind: local ? 'branch' : 'tag', name, revision: item.revision,
          })}>{t('删除…', 'Delete…')}</button>}
        </div>
      })}
      {more && <button onClick={() => setLimit(limit + 150)}>{t('加载更多', 'Load more')}</button>}
    </div>
    {checkout && <form key={checkout.name} onSubmit={event => {
      event.preventDefault()
      const name = String(new FormData(event.currentTarget).get('name'))
      onPrepare({ type: 'trackBranch', name, upstream: { name: checkout.name, revision: checkout.revision } })
    }}>
      <p>{t('检出并跟踪', 'Check out and track')} <code>{checkout.name}</code></p>
      <label className="field">{t('新本地分支名', 'New local branch name')} <input name="name" required maxLength={255}
        defaultValue={checkout.name.slice(checkout.name.indexOf('/', 'refs/remotes/'.length) + 1)}/></label>
      <div className="dialog-actions">
        <button type="button" onClick={() => setCheckout(null)}>{t('取消', 'Cancel')}</button>
        <button type="submit">{t('核对检出范围…', 'Review checkout scope…')}</button>
      </div>
    </form>}
    {rename && <form key={rename.name} onSubmit={event => {
      event.preventDefault()
      const newName = String(new FormData(event.currentTarget).get('newName'))
      onPrepare({ type: 'renameBranch', ...rename, newName })
    }}>
      <p>{t('重命名本地分支', 'Rename local branch')} <code>{rename.name}</code></p>
      <label className="field">{t('新分支名', 'New branch name')}
        <input name="newName" required maxLength={255}/>
      </label>
      <div className="dialog-actions">
        <button type="button" onClick={() => setRename(null)}>{t('取消', 'Cancel')}</button>
        <button type="submit">{t('核对重命名…', 'Review rename…')}</button>
      </div>
    </form>}
    {tracking && <form key={tracking.name} onSubmit={event => {
      event.preventDefault()
      const selection = new FormData(event.currentTarget).get('upstream')
      const remote = remotes.find(item => item.name === selection)
      if (remote || (selection === '' && tracking.upstream)) {
        onPrepare({
          type: 'setUpstream', name: tracking.name.slice('refs/heads/'.length), revision: tracking.revision,
          upstream: remote ? { name: remote.name, revision: remote.revision } : null,
        })
      }
    }}>
      <p>{t('设置分支上游', 'Configure branch upstream')} <code>{tracking.name}</code></p>
      {tracking.upstream && <p>{t('当前上游', 'Current upstream')} <code>{tracking.upstream}</code></p>}
      <label className="field">{t('新上游', 'New upstream')}
        <select name="upstream" defaultValue={remotes.some(remote => remote.name === tracking.upstream)
          ? tracking.upstream : remotes[0]?.name ?? ''}>
          {tracking.upstream && <option value="">{t('移除上游', 'Remove upstream')}</option>}
          {remotes.map(remote => <option key={remote.name} value={remote.name}>{remote.name}</option>)}
        </select>
      </label>
      <div className="dialog-actions">
        <button type="button" onClick={() => setTracking(null)}>{t('取消', 'Cancel')}</button>
        <button type="submit">{t('核对上游设置…', 'Review upstream settings…')}</button>
      </div>
    </form>}
    <form onSubmit={create}>
      <label className="field">{t('引用类型', 'Reference type')}<select value={createKind} onChange={event => setCreateKind(event.target.value)}>
        <option value="branch">{t('本地分支', 'Local branch')}</option>
        <option value="checkout">{t('本地分支并切换', 'Local branch and switch')}</option>
        <option value="tag">{t('轻量标签', 'Lightweight tag')}</option>
        <option value="annotated">{t('附注标签', 'Annotated tag')}</option>
      </select></label>
      <label className="field">{t('新引用名称', 'New reference name')}<input name="name" required maxLength={255}/></label>
      <label className="field">{t('完整提交 ID', 'Full commit ID')}<input name="revision" required maxLength={64} defaultValue={version}/></label>
      {createKind === 'annotated' && <label className="field">{t('标签附注', 'Tag annotation')}
        <textarea name="message" required maxLength={8192} rows={4}/></label>}
      <div className="dialog-actions"><button type="submit">{t('核对新引用…', 'Review new reference…')}</button></div>
    </form>
  </div>
}

export function GitRemoteSettings({ id, t, onError, onPrepare }: Common) {
  const [settings, setSettings] = useState<GitRemoteConfiguration | null>(null)
  const [rename, setRename] = useState('')
  useEffect(() => {
    let current = true
    void api.gitRemoteConfiguration(id).then(
      data => { if (current) setSettings(data) },
      error => { if (current) onError(error) },
    )
    return () => { current = false }
  }, [id])
  return <div className="repository-panel">
    <p>{t('此处只修改本地 Git 配置。已有跟踪引用或分支上游的远端需先解除相应关系。',
      'These actions edit local Git configuration. Resolve existing tracking references or branch upstreams before editing a remote.')}</p>
    {settings && <>
      <div className="scroll-list">
        {settings.remotes.length === 0 && <p>{t('尚无远端配置', 'No configured remotes')}</p>}
        {settings.remotes.map(remote => <div key={remote.name} className="reference-row">
          <strong>{remote.name}</strong>
          <code>{remote.endpoint ?? t('地址未显示', 'Address hidden')}</code>
          <button onClick={() => setRename(remote.name)}>{t('重命名…', 'Rename…')}</button>
          <button onClick={() => onPrepare({
            type: 'configureRemote', configuration: settings.configuration, edit: { type: 'remove', name: remote.name },
          })}>{t('删除…', 'Remove…')}</button>
        </div>)}
      </div>
      {rename && <form key={rename} onSubmit={event => {
        event.preventDefault()
        const newName = String(new FormData(event.currentTarget).get('newName'))
        onPrepare({ type: 'configureRemote', configuration: settings.configuration, edit: { type: 'rename', name: rename, newName } })
      }}>
        <p>{t('重命名远端', 'Rename remote')} <code>{rename}</code></p>
        <label className="field">{t('新远端名称', 'New remote name')}<input name="newName" required maxLength={128}/></label>
        <div className="dialog-actions">
          <button type="button" onClick={() => setRename('')}>{t('取消', 'Cancel')}</button>
          <button type="submit">{t('核对重命名…', 'Review rename…')}</button>
        </div>
      </form>}
      <form onSubmit={event => {
        event.preventDefault()
        const fields = new FormData(event.currentTarget)
        onPrepare({
          type: 'configureRemote', configuration: settings.configuration,
          edit: { type: 'add', name: String(fields.get('name')), endpoint: String(fields.get('endpoint')) },
        })
      }}>
        <label className="field">{t('远端名称', 'Remote name')}<input name="name" required maxLength={128}/></label>
        <label className="field">{t('无凭据 HTTPS 地址或本地绝对路径', 'Credential-free HTTPS URL or absolute local path')}
          <input name="endpoint" required maxLength={4096}/></label>
        <div className="dialog-actions"><button type="submit">{t('核对新增远端…', 'Review new remote…')}</button></div>
      </form>
    </>}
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
      {info.kind === 'file' && <div className="actions">
        <button onClick={() => onPrepare({
          type: 'svnLock', paths: [path], workingRevision: info.revision, unlock: info.hasLock,
        })}>{info.hasLock ? t('核对解锁…', 'Review unlock…') : t('核对锁定…', 'Review lock…')}</button>
      </div>}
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

export function SvnWorkingFile({ path, ...props }: Common & { path: string }) {
  const [selectedPath, setSelectedPath] = useState(path)
  return <div className="repository-panel">
    <form onSubmit={event => {
      event.preventDefault()
      setSelectedPath(String(new FormData(event.currentTarget).get('file')))
    }}>
      <label className="field">{props.t('工作副本内的文件路径', 'File path in the working copy')}
        <input name="file" required maxLength={8192} defaultValue={path} placeholder="src/file.txt"/>
      </label>
      <div className="dialog-actions">
        <button type="submit">{props.t('读取文件信息', 'Read file information')}</button>
      </div>
    </form>
    {selectedPath && selectedPath !== '.' &&
      <SvnProperties key={selectedPath} {...props} path={selectedPath}/>}
  </div>
}

export function SvnBrowser({ id, t, busy, onExport, onPrepare }: {
  id: string; t: Translate; busy: boolean; onExport: (source: ExportSource) => void; onPrepare: (action: WriteAction) => void
}) {
  const [directory, setDirectory] = useState<SvnRemotePath>()
  const [listing, setListing] = useState<SvnListing>()
  const [selected, setSelected] = useState<SvnRemotePath>()
  const [preview, setPreview] = useState<FileSide>()
  const [filter, setFilter] = useState('')
  const [limit, setLimit] = useState(150)
  const [error, setError] = useState('')
  const [reading, setReading] = useState(true)
  useEffect(() => {
    let active = true
    void api.svnList(id, directory).then(
      data => { if (active) { setListing(data); setReading(false) } },
      cause => { if (active) { setError(String(cause)); setReading(false) } },
    )
    return () => { active = false }
  }, [id, directory])
  useEffect(() => {
    if (!selected) return
    let active = true
    void api.svnFilePreview(id, selected, 'auto').then(
      data => { if (active) setPreview(data.sides[1] ?? undefined) },
      cause => { if (active) setError(String(cause)) },
    )
    return () => { active = false }
  }, [id, selected])

  function navigate(target: SvnRemotePath | undefined) {
    setListing(undefined); setSelected(undefined); setPreview(undefined); setError(''); setReading(true)
    setFilter(''); setLimit(150); setDirectory(target)
  }

  const current = listing?.location
  const matches = listing?.entries.filter(entry => entry.name.toLowerCase().includes(filter.toLowerCase())) ?? []
  return <div className="repository-panel">
    {listing && current && <>
      <p><code>{listing.url}</code> · r{current.revision}</p>
      <div className="dialog-actions">
        <button disabled={reading || !current.path} onClick={() =>
          navigate({ ...current, path: current.path.split('/').slice(0, -1).join('/') })
        }>{t('上一级', 'Parent directory')}</button>
        <button disabled={reading || !directory} onClick={() => navigate(undefined)}>
          {t('返回最新仓库根目录', 'Return to latest repository root')}
        </button>
        <button disabled={busy || reading || listing.truncated} onClick={() => onPrepare({ type: 'svnSwitch', location: current })}>
          {t('审阅切换到此目录…', 'Review switch to this directory…')}
        </button>
      </div>
      <label className="field">{t('筛选目录条目', 'Filter directory entries')}
        <input type="search" value={filter} onChange={event => { setFilter(event.target.value); setLimit(150) }}/>
      </label>
      <div className="scroll-list">
        {matches.slice(0, limit).map(entry => <div key={entry.name} className="reference-row">
          <button disabled={reading} onClick={() => {
            const target = { ...current, path: current.path ? current.path + '/' + entry.name : entry.name }
            if (entry.kind === 'dir') navigate(target)
            else { setPreview(undefined); setError(''); setSelected(target) }
          }}>{entry.name}{entry.kind === 'dir' ? '/' : ''}</button>
          {entry.size !== null && <small>{entry.size.toLocaleString()} B</small>}
        </div>)}
        {!matches.length && !reading && <p>{t('没有匹配条目', 'No matching entries')}</p>}
        {matches.length > limit && <button onClick={() => setLimit(limit + 150)}>{t('加载更多', 'Load more')}</button>}
        {listing.truncated && <p>{t('目录超过显示上限。', 'This directory exceeds the display limit.')}</p>}
      </div>
    </>}
    {(reading || selected && !preview && !error) && <p role="status">{t('正在读取…', 'Reading…')}</p>}
    {error && <p role="alert" className="error">{error}</p>}
    {selected && preview && <>
      <button onClick={() => onExport({ type: 'svnFile', repositoryId: id, location: selected, sha256: preview.sha256 })}>
        {t('另存选中文件…', 'Save selected file as…')}
      </button>
      <div className="svn-file-preview">
        <FilePreviewSide side={preview} title={selected.path} t={t}/>
      </div>
    </>}
  </div>
}
