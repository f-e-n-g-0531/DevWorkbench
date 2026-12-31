import { useEffect, useMemo, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { api, type BranchReference, type Change, type ChangeSet, type DesktopTool, type Diff, type DiffSource, type HistoryItem, type Operation,
  type PickerPage, type Preferences, type Repository, type WorkspaceState, type WriteAction, type ImportMode, type ImportSummary,
  type WriteApproval, type TaskPage, type ExportSource, type SnapshotInfo, type GitHistorySearch, type StashTarget, type GitCreation } from './protocol'
import { DiffView } from './DiffView'
import { buildCommitGraph, CommitGraph } from './CommitGraph'
import { DirectoryPicker } from './DirectoryPicker'
import { GitCreationPanel, gitCreationLogLabel, gitCreationTitle } from './GitCreationPanel'
import { HistoricalRestoreConfirmation } from './HistoricalRestoreConfirmation'
import { PathRow } from './PathRow'
import { ImportResult, LegacyArchive } from './LegacyArchive'
import { FilePreviewView } from './FilePreviewView'
import { AiPanel } from './AiPanel'
import { UpdatePanel } from './UpdatePanel'
import { GitConflict, GitHeadLog, gitOperationTitle, GitRebase, GitReferences, GitRemote, GitRemoteDetails, GitRemoteSettings, gitSyncTitle, GitStashes, GitTree, GitWorktrees, IgnoredPaths, rebaseStepLabels, RevisionPanel, SvnAccount, SvnBrowser, SvnChangelists, SvnProperties, SvnUpdates, SvnWorkingCopyReview, SvnWorkingFile } from './RepositoryPanel'
import { patchChoices, type DiffLayout } from './diff'
import { reconcileHistoryBranches } from './referenceTree'

const initialWorkspace: WorkspaceState = { current: null, repositories: [], recent: [], scanLimited: false }
const initialPrefs: Preferences = { theme: 'system', language: 'zh-CN' }
const none: ChangeSet = { changes: [], version: '', branch: '' }

type ModalState = 'picker' | 'gitInit' | 'gitClone' | 'svnCheckout' | 'gitWorktreeCreate' | 'legacyArchive' | 'repositories' | 'preferences' | 'log' | 'commit' | 'amend' | 'hunks' | 'restoreHunks' | 'lines' | 'restoreLines' | 'compare' | 'tasks' | 'ai' | 'updates' | 'gitRefs' | 'gitRemote' | 'gitRemoteSettings' | 'gitStashes' | 'gitHeadLog' | 'gitConflict' | 'gitRebase' | 'gitTree' | 'gitWorktrees' | 'ignoredPaths' | 'svnProperties' | 'svnChangelist' | 'svnLists' | 'svnBrowser' | 'svnUpdate' | 'svnUpdateWorkingCopy' | 'svnRemoteStatus' | 'svnDefaultAccount' | 'svnRepositoryAccount' | 'revision' | null
type Pane = 'changes' | 'history'
type Translate = (chinese: string, english: string) => string

function CaptureSnapshotView({ workspaceId, id, t }: { workspaceId: string; id: string; t: Translate }) {
  const [snapshot, setSnapshot] = useState<SnapshotInfo | null>(null)
  const [error, setError] = useState('')
  useEffect(() => {
    let current = true
    void api.captureSnapshot(workspaceId, id).then(
      value => { if (current) setSnapshot(value) },
      reason => { if (current) setError(String(reason)) },
    )
    return () => { current = false }
  }, [workspaceId, id])
  if (error) return <p className="error-text" role="alert">{error}</p>
  if (!snapshot) return <p role="status">{t('正在校验快照…', 'Verifying snapshot…')}</p>
  return <div className="confirmation">
    <p>{t('基线 A', 'Base A')} <code>{snapshot.definition.base}</code></p>
    <p>{t('目标 B', 'Target B')} <code>{snapshot.definition.target}</code></p>
    <p>{t('路径范围', 'Path scope')} <code>{snapshot.definition.path ?? t('整个仓库', 'Entire repository')}</code></p>
    <p>{snapshot.length} {t('字节', 'bytes')}</p>
    <p>SHA-256 <code>{snapshot.sha256}</code></p>
  </div>
}

function TaskList({ workspaceId, t, onEvidence, onError }: {
  workspaceId: string; t: Translate; onEvidence: (id: string) => void; onError: (reason: unknown) => void
}) {
  const [page, setPage] = useState<TaskPage | null>(null)
  const [cursors, setCursors] = useState<string[]>([])
  const [snapshot, setSnapshot] = useState<string | null>(null)
  const [error, setError] = useState('')
  const before = cursors.at(-1)
  useEffect(() => {
    let live = true
    let timer: number | undefined
    const refresh = () => void api.tasks(workspaceId, before).then(
      data => {
        if (!live) return
        setPage(data)
        timer = window.setTimeout(refresh, 1000)
      },
      reason => { if (live) setError(String(reason)) },
    )
    refresh()
    return () => { live = false; window.clearTimeout(timer) }
  }, [workspaceId, before])

  function move(next?: string) {
    setPage(null)
    setSnapshot(null)
    setError('')
    setCursors(previous => next ? [...previous, next] : previous.slice(0, -1))
  }

  return <>
    <div className="log">
      {error && <p className="error-text" role="alert">{error}</p>}
      {!error && !page && <p role="status">{t('正在读取任务…', 'Reading tasks…')}</p>}
      {page && !page.tasks.length && <p className="muted">{t('没有差异采集任务', 'No evidence capture tasks')}</p>}
      {page?.tasks.map(task => <div className="history-row" key={task.id}>
        <strong>{task.id.slice(0, 12)} · {task.state} · {task.progress}%</strong>
        {task.resultUnknown && <span>{t('中断前结果未知', 'Outcome before interruption is unknown')}</span>}
        {task.message && <span>{task.message}</span>}
        <button aria-expanded={snapshot === task.id} onClick={() => setSnapshot(previous => previous === task.id ? null : task.id)}>
          {t('校验并查看快照', 'Verify and view snapshot')}</button>
        {snapshot === task.id && <CaptureSnapshotView workspaceId={workspaceId} id={task.id} t={t}/>}
        {task.evidenceId && <button onClick={() => { if (task.evidenceId) onEvidence(task.evidenceId) }}>
          {t('查看已校验的证据', 'View verified evidence')}</button>}
        {['queued', 'running'].includes(task.state) && <button onClick={() => void api.cancelCapture(workspaceId, task.id).catch(onError)}>
          {t('取消任务', 'Cancel task')}</button>}
      </div>)}
    </div>
    <div className="dialog-actions">
      {cursors.length > 0 && <button onClick={() => move()}>{t('较新任务', 'Newer tasks')}</button>}
      {page?.next && <button onClick={() => { if (page.next) move(page.next) }}>{t('较旧任务', 'Older tasks')}</button>}
    </div>
  </>
}

function Dialog({ title, children, onClose, closeLabel, closeDisabled }: {
  title: string; children: ReactNode; onClose: () => void; closeLabel: string; closeDisabled?: boolean
}) {
  const dialog = useRef<HTMLDialogElement>(null)
  useEffect(() => { dialog.current?.showModal() }, [])
  return <dialog ref={dialog} aria-label={title} onCancel={event => {
    event.preventDefault()
    if (!closeDisabled) onClose()
  }}>
    <header><strong>{title}</strong><button aria-label={closeLabel} disabled={closeDisabled} onClick={onClose}>×</button></header>
    {children}
  </dialog>
}

function ChangeList({ root, changes, selection, onSelect, onPreview, onActivate, onFolderHistory, onFolderReview, t }: {
  root: string; changes: Change[]; selection: string[]; onSelect: (path: string) => void;
  onPreview: (path: string) => void; onActivate?: (path: string) => void;
  onFolderHistory: (path: string) => void; onFolderReview: (path: string) => void; t: Translate
}) {
  const [filter, setFilter] = useState('')
  const [limit, setLimit] = useState(300)
  const [collapsed, setCollapsed] = useState<string[]>([])
  const filtered = changes.filter(change => change.path.toLowerCase().includes(filter.toLowerCase()))
  const selected = new Set(selection)
  const checkedPaths = changes.filter(change => selected.has(change.path)).map(change => change.path)
  let previousFolder = ''
  return <div className="change-list">
    {changes.length > 0 && <input type="search" aria-label={t('筛选路径', 'Filter paths')}
      placeholder={t('筛选路径', 'Filter paths')}
      value={filter} onChange={event => { setFilter(event.target.value); setLimit(300) }} />}
    {!changes.length && <p className="muted compact">{t('没有变更', 'No changes')}</p>}
    {filtered.slice(0, limit).map(change => {
      const separator = change.path.lastIndexOf('/')
      const folder = change.path.slice(0, Math.max(0, separator))
      const name = change.path.slice(separator + 1)
      const folderChanged = folder && folder !== previousFolder
      previousFolder = folder
      const hidden = folder && collapsed.includes(folder)
      const marker = change.conflicted ? '!' : change.untracked ? '?' : (change.index + change.worktree).trim()
      return <div key={change.path}>
        {folderChanged && <PathRow className="folder-actions" root={root} path={folder} t={t}>
          <button className="folder-row" title={folder} aria-expanded={!hidden}
            onClick={() => setCollapsed(hidden ? collapsed.filter(item => item !== folder) : [...collapsed, folder])}>
            {hidden ? '▸' : '▾'} {folder}
          </button>
          <button aria-label={t(`目录历史 ${folder}`, `Folder history for ${folder}`)}
            onClick={() => onFolderHistory(folder)}>{t('历史', 'History')}</button>
          <button aria-label={t(`审查目录 ${folder}`, `Review folder ${folder}`)}
            onClick={() => onFolderReview(folder)}>{t('审查', 'Review')}</button>
        </PathRow>}
        {!hidden && <PathRow className="change-row" root={root} path={change.path} t={t}
          selection={selected.has(change.path) ? checkedPaths : undefined}>
          <input type="checkbox" checked={selected.has(change.path)} aria-label={change.path}
            onChange={() => onSelect(change.path)} />
          <button title={change.path} onClick={() => onPreview(change.path)}
            onDoubleClick={onActivate ? () => onActivate(change.path) : undefined}>
            <span className={'marker ' + (change.conflicted ? 'conflict' : '')}>{marker}</span>{name}
            {change.changelist && <small className="muted"> · {change.changelist}</small>}
          </button>
        </PathRow>}
      </div>
    })}
    {filtered.length > limit && <button onClick={() => setLimit(limit + 300)}>{t('加载更多', 'Load more')}</button>}
  </div>
}

function toggle(items: string[], value: string) {
  return items.includes(value) ? items.filter(item => item !== value) : [...items, value]
}

function RepositoryChooser({ repositories, current, t, onChoose }: {
  repositories: Repository[]; current: string; t: Translate; onChoose: (repository: Repository) => void
}) {
  const [query, setQuery] = useState('')
  const [limit, setLimit] = useState(100)
  const normalized = query.trim().toLowerCase()
  const matches = repositories.filter(repo =>
    [repo.name, repo.path, repo.kind].some(value => value.toLowerCase().includes(normalized)))
  return <form className="repository-panel" onSubmit={event => {
    event.preventDefault()
    if (matches.length === 1) onChoose(matches[0])
  }}>
    <label className="field">{t('按名称或路径搜索仓库', 'Search repositories by name or path')}
      <input autoFocus type="search" value={query} onChange={event => { setQuery(event.target.value); setLimit(100) }}/>
    </label>
    <div className="scroll-list">
      {matches.slice(0, limit).map(repo => <button type="button" className="repository-choice" key={repo.id}
        onClick={() => onChoose(repo)} aria-current={repo.id === current}>
        <span>{repo.name} · {repo.kind.toUpperCase()}</span><small>{repo.path}</small>
      </button>)}
      {matches.length === 0 && <p role="status">{t('没有匹配的仓库', 'No matching repositories')}</p>}
      {matches.length > limit && <button type="button" onClick={() => setLimit(limit + 100)}>
        {t('加载更多', 'Load more')}</button>}
    </div>
  </form>
}

export function App() {
  const [workspace, setWorkspace] = useState(initialWorkspace)
  const [preferences, setPreferences] = useState(initialPrefs)
  const [repoId, setRepoId] = useState('')
  const [pane, setPane] = useState<Pane>('changes')
  const [modal, setModal] = useState<ModalState>(null)
  const [menu, setMenu] = useState('')
  const [picker, setPicker] = useState<PickerPage | null>(null)
  const [importMode, setImportMode] = useState<ImportMode | null>(null)
  const [imported, setImported] = useState<ImportSummary | null>(null)
  const [importTarget, setImportTarget] = useState<WorkspaceState['current']>(null)
  const [gitImport, setGitImport] = useState<{ id: string; path: string; epoch: number }>()
  const staleTarget = importMode === 'gitReferences' ? !gitImport || gitImport.id !== repoId
    : importMode === 'workspaceDocuments' && (!importTarget || importTarget.id !== workspace.current?.id || workspace.current.availability !== 'available')
  const pickerRequest = useRef(0)
  const [exportSource, setExportSource] = useState<ExportSource | null>(null)
  const [exportName, setExportName] = useState('')
  const [savedFile, setSavedFile] = useState('')
  const [reviewFolder, setReviewFolder] = useState<{ path: string; staged: boolean } | null>(null)
  const [svnPropertyPath, setSvnPropertyPath] = useState('.')
  const [log, setLog] = useState<Operation[]>([])
  const [status, setStatus] = useState(none)
  const [checkoutAccountSaveFailed, setCheckoutAccountSaveFailed] = useState(false)
  const [worktreeTarget, setWorktreeTarget] = useState<Extract<GitCreation, { type: 'worktree' }>>()
  const [createdWorktree, setCreatedWorktree] = useState<string | null>(null)
  const [selection, setSelection] = useState<string[]>([])
  const [indexSelection, setIndexSelection] = useState<string[]>([])
  const [source, setSource] = useState<DiffSource | null>(null)
  const [diff, setDiff] = useState<Diff | null>(null)
  const [layout, setLayout] = useState<DiffLayout>('unified')
  const [filePreview, setFilePreview] = useState(false)
  const [history, setHistory] = useState<HistoryItem[]>([])
  const [historyScope, setHistoryScope] = useState<{
    id: string; path?: string; branches?: BranchReference[]; search?: GitHistorySearch; direct?: boolean; stash?: StashTarget
  }>()
  const directHistory = historyScope?.id === repoId && historyScope.direct
  const historySearch = historyScope?.id === repoId ? historyScope.search : undefined
  const [searchMode, setSearchMode] = useState<GitHistorySearch['field'] | 'loaded'>('message')
  const historyPath = historyScope?.id === repoId ? historyScope.path : undefined
  const historyBranches = historyScope?.id === repoId ? historyScope.branches : undefined
  const tagHistory = historyBranches?.[0]?.name.startsWith('refs/tags/')
  const historyStash = historyScope?.id === repoId ? historyScope.stash : undefined
  const [rebaseBase, setRebaseBase] = useState('')
  const [revision, setRevision] = useState<HistoryItem | null>(null)
  const [offset, setOffset] = useState<number | null>(0)
  const [search, setSearch] = useState('')
  const [base, setBase] = useState('')
  const [target, setTarget] = useState('')
  const [pendingApproval, setApproval] = useState<WriteApproval | null>(null)
  const [hardResetConfirmed, setHardResetConfirmed] = useState(false)
  const approval = pendingApproval?.repositoryId === repoId ? pendingApproval : null
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const [focus, setFocus] = useState(false)
  const searchInput = useRef<HTMLInputElement>(null)
  const switching = useRef(false)
  const statusEpoch = useRef(0)
  // An ID alone cannot distinguish leaving a repository and returning to it.
  const repositoryEpoch = useRef(0)
  const selectedRepository = useRef(repoId)
  const repo = workspace.repositories.find(item => item.id === repoId)
  const t: Translate = (chinese, english) => preferences.language === 'zh-CN' ? chinese : english

  function report(reason: unknown) {
    const message = reason instanceof Error ? reason.message : String(reason)
    const messages: Record<string, string> = {
      'Git push succeeded but tracking could not be verified. Check the remote again': 'Git 推送已成功，但未能核实本地跟踪引用。请重新检查远端状态。',
      'Git conflict or working file changed. Review it again': 'Git 冲突或工作文件已变化。请重新打开冲突并核对。',
      'The Git conflict or working file changed. Review it again': 'Git 冲突或工作文件已变化。请重新打开冲突并核对。',
      'The Git operation has unresolved conflicts. Resolve and stage the files, or review an abort': 'Git 操作因冲突暂停。请解决并暂存冲突文件，或审阅中止操作。',
      'This stash has distinct staged changes. Apply it to keep the entry, or explicitly enable Restore index before popping': '此贮藏含有与工作树不同的暂存改动。请使用「应用」保留条目，或明确勾选「恢复原暂存区状态」后再弹出。',
      'The selected branch changed or is symbolic': '所选分支已变化或是符号引用，请重新选择分支。',
      'The selected Git tag changed or is symbolic': '所选标签已变化或是符号引用，请重新选择标签。',
      'The selected Git tag does not point to a commit': '所选 Git 标签未指向提交。',
      'The selected Git stash changed': '所选贮藏已变化，请重新选择。',
      'The Git stash list changed. Reload it and try again': '贮藏列表已变化，请重新打开列表后选择。',
      'Too many hidden branches': '最多可隐藏 4096 个分支。',
      'Invalid settings': '无法读取已保存的设置。',
      'Choose the target Git working tree': '请选择要导入偏好的 Git 工作树。',
      'No legacy Git reference preferences were found for this working tree. Select the matching old application data directory.': '未找到与此工作树匹配的 Git 引用偏好，请选择对应的旧版数据目录。',
      'Legacy Git reference preferences require the original Windows working tree path': '只能在原 Windows 工作树路径下导入旧版 Git 引用偏好。',
      "Cannot match legacy Git reference preferences for this working tree path's characters": '工作树路径含无法按旧版规则匹配的字符，目前只支持 ASCII、基本汉字及扩展 A。',
      'Invalid legacy Git branch history preferences': '旧版 Git 分支偏好格式无效。',
      'Invalid legacy Git reference expansion preferences': '旧版 Git 引用展开设置格式无效。',
      'Too many legacy Git branch preferences': '旧版固定或隐藏分支超过每组 4096 条的限制。',
      'Too many Git reference folders': 'Git 引用展开设置超过 1024 项。',
      'Git reference folder preferences exceed the size limit': 'Git 引用展开设置超过大小限制。',
      'Shared Git metadata is unavailable for legacy reference import': '共享 Git 元数据的工作树暂不支持导入旧版引用偏好。',
      'Cannot read the legacy Git preference file. Use a regular unlinked file up to 256 KiB.': '无法读取旧版 Git 偏好文件，请使用不超过 256 KiB 的普通文件，不支持链接。',
      'The selected directory was replaced': '所选目录已被替换，请重新选择。',
      'Directory selection expired': '目录选择已过期，请重新选择。',
      'Repository selection expired': '仓库选择已过期，请重新选择。',
      'The selected repository has moved or changed identity': '所选仓库已移动或被替换，请重新选择。',
      'Unexpected Git reference format': '无法识别 Git 返回的引用格式。',
      'Git reported an error while reading references': 'Git 读取引用时报告了错误，未导入偏好。',
      'Cannot inspect the Git metadata': '无法检查 Git 元数据。',
      'Linked or special Git metadata is unavailable': 'Git 元数据包含链接或特殊文件，无法安全读取。',
      'The selected file is linked or unavailable': '所选文件是链接或无法访问。',
      'Cannot start the version control tool': '无法启动版本控制工具。',
      'Version control operation timed out': '版本控制操作超时。',
      'Version control output timed out': '读取版本控制工具的输出超时。',
      'Version control output exceeds the size limit': '版本控制工具的输出超过大小限制。',
      'Version control output is unavailable': '无法获取版本控制工具的输出。',
      'Cannot collect version control output': '无法收集版本控制工具的输出。',
      'Cannot read version control output': '无法读取版本控制工具的输出。',
      'Non-Unicode command output is unavailable': '命令输出不是有效的 UTF-8 文本。',
      'Cannot supply version control input': '无法向版本控制工具传递输入。',
      'Unhide the branch before combining histories': '请先取消隐藏，再将分支加入组合历史。',
      'Select between 1 and 64 history branches': '请选择 1 至 64 个分支查看历史。',
      'Choose a valid Git reference name': '请选择有效的 Git 引用名称。',
      'Merge pull cannot review a file and directory collision': '合并拉取遇到同路径的文件与目录，无法审阅受影响的文件。',
      'Merge pull paused. Resolve the conflicts or abort the merge': '合并拉取已暂停。请解决冲突后继续，或中止合并。',
      'Choose a local or remote-tracking branch': '请选择本地分支或远端跟踪分支。',
      'Duplicate history branch': '所选历史分支重复。',
      'Ambiguous history selection': '不能同时指定单分支和组合历史。',
      'Enter a single-line Git search of 1 to 256 characters': '请输入 1 至 256 个字符的单行 Git 搜索词。',
      'Choose a Git repository for history search': '请先选择 Git 仓库再搜索历史。',
      'Unexpected Git history format': '无法识别 Git 返回的历史记录格式。',
      'Select a full Git commit ID': '请选择完整的 Git 提交 ID。',
      'Invalid historical restore confirmation': '历史文件恢复确认无效，请重新审阅。',
      'The working file cannot be safely restored': '工作文件当前无法安全恢复，请重新审阅。',
      'The selected file index metadata changed': '所选文件的 Git 索引元数据已变化，请重新审阅。',
      'The reviewed historical file changed': '已审阅的历史文件已变化，请重新选择。',
      'The selected parent directory changed': '所选父目录已变化，请重新审阅。',
      'The selected target appeared; review the operation again': '所选目标已出现，请重新审阅操作。',
      'The selected parent directory entry is not an exact name': '所选父目录条目名称不再完全匹配，请重新审阅。',
      'The selected path contains a reserved or unsupported name': '所选路径包含保留名称或不支持的名称。',
      'The directory contains an invalid name': '目录包含无法安全识别的名称。',
      'The directory is too large to verify file names': '目录过大，无法验证文件名安全性。',
      'The selected path has a case-alias entry': '所选路径存在大小写别名条目，请重新选择。',
      'The selected parent directory is not a safe ordinary directory': '所选父目录不是安全的普通目录。',
      'Cannot create the historical working file': '无法创建历史工作文件。',
      'Cannot write the complete historical working file': '无法完整写入历史工作文件。',
      'Select files in a Git working tree': '请选择 Git 工作树中的文件。',
      'Choose only untracked ordinary files to ignore': '只能忽略未跟踪的普通文件。',
      'The Git ignore file is unsafe or exceeds the size limit': 'Git 忽略文件不安全或超出大小上限。',
      'The Git ignore file changed. Review the selection again': 'Git 忽略文件已变化，请重新审阅。',
      'The Git ignore file is locked': 'Git 忽略文件已被锁定。',
      'Confirmation has expired': '确认已过期，请重新审阅。',
      'The repository changed. Review the selection again': '仓库已变化，请重新审阅。',
    }
    const setting = /^Unsupported repository Git setting: ([a-zA-Z0-9]{1,32}|(?:branch|remote)\.\*)$/.exec(message)
    const exit = /^Version control command failed \(exit (-?\d{1,10})\)$/.exec(message)
    if (setting) setError(t(`不支持此仓库的 Git 配置项：${setting[1]}。`, message))
    else if (exit) setError(t(`版本控制命令执行失败（退出码 ${exit[1]}）。`, message))
    else setError(t(messages[message] ?? message, message))
  }

  function reportSvnWorkingCopy(reason: unknown) {
    const message = reason instanceof Error ? reason.message : String(reason)
    const messages: Record<string, string> = {
      'Choose a clean, complete SVN working copy at a single revision': '请选择干净、完整且处于同一修订的 SVN 工作副本。',
      'The SVN working copy contains a linked, mounted, aliased or special entry': 'SVN 工作副本含有链接、挂载、路径别名或特殊条目。',
      'The SVN working copy or target exceeds the review limits': 'SVN 工作副本或目标超出审阅上限。',
      'The SVN target would replace a directory or overwrite an untracked or aliased path': 'SVN 目标会替换目录，或覆盖未跟踪路径或路径别名。',
      'The SVN working copy or target uses unsupported properties': 'SVN 工作副本或目标使用了暂不支持的属性。',
      'The SVN directories do not have a verified common ancestor': '无法验证两个 SVN 目录有共同祖先。',
      'Choose a different SVN directory in the repository browser': '请在仓库浏览器中选择其他 SVN 目录。',
      'Choose a newer numeric SVN revision': '请选择较新的 SVN 数字修订。',
      'Choose a canonical numeric SVN revision': '请输入不带前导零的 SVN 数字修订。',
      'Select a numeric SVN revision': '请选择 SVN 数字修订。',
      'Invalid SVN revision': 'SVN 修订号无效。',
      'The selected repository changed. Review the operation again': '选中的仓库已变化，请重新审阅。',
      'The SVN repository selection has expired': 'SVN 仓库选择已过期，请重新选择。',
      'The SVN repository identity or revision changed': 'SVN 仓库身份或修订已变化，请重新审阅。',
      'The SVN path is outside the reviewed directory': 'SVN 路径不在已审阅的目录内。',
      'The selected SVN endpoint does not match the saved account': '所选 SVN 地址与已保存账号的服务地址不一致。',
      'Confirmation has expired': '确认已过期，请重新审阅。',
      'The repository changed. Review the selection again': '仓库已变化，请重新审阅。',
      'The SVN working copy changed. Review the operation again': 'SVN 工作副本已变化，请重新审阅。',
      'The SVN account changed. Review the operation again': 'SVN 账号已变化，请重新审阅。',
      'SVN did not complete the operation. Inspect the refreshed working copy': 'SVN 未完成操作，请检查刷新后的工作副本。',
      'SVN could not verify the final working copy. Inspect the refreshed working copy': '未能验证操作后的 SVN 工作副本，请检查刷新结果。',
    }
    setError(t(messages[message] ?? `无法完成 SVN 操作。详细信息：${message}`, message))
  }

  function applyWorkspace(next: WorkspaceState) {
    setCheckoutAccountSaveFailed(false)
    setCreatedWorktree(null)
    repositoryEpoch.current++
    setApproval(null)
    setWorkspace(next)
    setRepoId(current => next.repositories.some(item => item.id === current) ? current : next.repositories[0]?.id ?? '')
  }

  async function updateWorkspace(request: () => Promise<WorkspaceState>) {
    if (switching.current || busy) return
    switching.current = true
    setBusy(true)
    try {
      const next = await request()
      applyWorkspace(next)
      setModal(null)
      if (next.repositories.some(item => item.id === repoId)) await refreshStatus(repoId)
    } catch (reason) { report(reason) }
    finally { setBusy(false); switching.current = false }
  }

  async function refreshStatus(id: string) {
    const epoch = ++statusEpoch.current
    try {
      const next = await api.status(id)
      if (epoch === statusEpoch.current) setStatus(next)
    } catch (reason) {
      if (epoch === statusEpoch.current) report(reason)
    }
  }

  useEffect(() => {
    void api.state().then(applyWorkspace, report)
    void api.preferences().then(setPreferences, report)
  }, [])
  useEffect(() => {
    document.documentElement.dataset.theme = preferences.theme
    document.documentElement.lang = preferences.language
  }, [preferences])
  useEffect(() => {
    selectedRepository.current = repoId
    setStatus(none)
    setSource(null)
    setDiff(null)
    setSelection([])
    setIndexSelection([])
    setHistory([])
    setHistoryScope(undefined)
    setSearch('')
    setSearchMode('message')
    setRebaseBase('')
    setRevision(null)
    setOffset(0)
    setBase('')
    setTarget('')
    if (repoId) void refreshStatus(repoId)
    return () => { statusEpoch.current += 1 }
  }, [repoId])
  useEffect(() => {
    let live = true
    if (repoId && source && !filePreview) {
      setDiff(null)
      void api.diff(repoId, source).then(
        value => { if (live) setDiff(value) },
        reason => { if (live) report(reason) },
      )
    }
    return () => { live = false }
  }, [repoId, source, filePreview])
  useEffect(() => {
    if (!repoId || pane !== 'history' || offset === null) return
    let live = true
    const scope = historyScope?.id === repoId ? historyScope : undefined
    void api.history(repoId, offset, scope?.path, scope?.branches, scope?.search, scope?.stash).then(
      items => {
        if (live) setHistory(previous => offset === 0 ? items : [...previous.slice(0, offset), ...items])
      },
      reason => {
        if (!live) return
        if (scope?.branches || scope?.stash) {
          setHistory([])
          setOffset(null) // Require an explicit selection before restarting at page one.
        }
        report(reason)
      },
    )
    return () => { live = false }
  }, [repoId, pane, offset, historyScope, status.version])
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') setMenu('')
      if (document.querySelector('dialog[open]')) return
      if (event.key === 'F5') {
        event.preventDefault()
        void updateWorkspace(api.refresh)
      }
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'f') {
        if (!repoId) return
        event.preventDefault()
        setPane('history')
        requestAnimationFrame(() => searchInput.current?.focus())
      }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [repoId, busy])

  async function openPicker(mode: ImportMode | null = null, source: ExportSource | null = null) {
    setMenu('')
    setPicker(null)
    setImported(null)
    setImportMode(mode)
    setImportTarget(mode === 'workspaceDocuments' ? workspace.current : null)
    setGitImport(mode === 'gitReferences' && repo?.kind === 'git'
      ? { id: repo.id, path: repo.path, epoch: repositoryEpoch.current } : undefined)
    setExportSource(source)
    setExportName(source?.type === 'patch' ? 'changes.patch'
      : source?.type === 'svnFile' || source?.type === 'gitFile'
        ? (source.type === 'svnFile' ? source.location.path : source.path).split('/').at(-1)?.slice(0, 128) ?? ''
        : 'review.md')
    setSavedFile('')
    setModal('picker')
    const request = ++pickerRequest.current
    try {
      const page = await api.browse({ action: 'start' })
      if (request === pickerRequest.current) setPicker(page)
    } catch (reason) { if (request === pickerRequest.current) report(reason) }
  }

  function openGitCreation(operation: 'gitInit' | 'gitClone' | 'svnCheckout') {
    if (busy) return
    setMenu('')
    setError('')
    setModal(operation)
  }

  function closePicker() {
    if (busy) return
    pickerRequest.current++
    setModal(null)
  }

  async function saveExport() {
    if (!picker?.location || !exportSource || busy) return
    setBusy(true)
    try {
      await api.saveExport(picker.id, exportName, exportSource)
      setSavedFile(exportName)
      setPicker(null)
    } catch (reason) {
      report(reason)
      setPicker(await api.browse({ action: 'start' }).catch(() => null))
    } finally { setBusy(false) }
  }

  async function importGitPreferences(pageId: string, target: NonNullable<typeof gitImport>) {
    const current = () => target.epoch === repositoryEpoch.current && target.id === selectedRepository.current
    if (!current()) {
      report('Repository selection expired')
      return
    }
    setBusy(true)
    try {
      const summary = await api.importLegacy(pageId, 'gitReferences', target.id)
      if (!current()) return
      setPicker(null)
      setImported(summary)
      if (!summary.gitHidden || directHistory || offset === null) return

      let branches = historyBranches
      if (branches) {
        // The import has committed. If the follow-up read fails, pause history rather
        // than reporting a failed import or retrying without a branch filter.
        const refs = await api.gitReferences(target.id).catch(() => [])
        if (!current()) return
        branches = reconcileHistoryBranches(branches, refs)
        if (!branches.length) {
          setHistory([])
          setOffset(null)
          return
        }
      }
      setHistory([])
      setOffset(previous => previous === null ? null : 0)
      setHistoryScope({ id: target.id, path: historyPath, search: historySearch, branches })
    } catch (reason) {
      if (!current()) return
      setPicker(null)
      setModal('preferences')
      report(reason)
    } finally { setBusy(false) }
  }

  async function importProfile() {
    if (!picker?.location || !importMode || busy || staleTarget) return
    if (importMode === 'gitReferences') {
      if (gitImport) await importGitPreferences(picker.id, gitImport)
      return
    }
    setBusy(true)
    try {
      const summary = await api.importLegacy(picker.id, importMode,
        importMode === 'svnCredentials' ? repo?.id : undefined, importTarget?.id)
      setImported(summary)
      setPicker(null)
      const [state, preferences] = await Promise.all([api.state(), api.preferences()])
      applyWorkspace(state)
      setPreferences(preferences)
    } catch (reason) {
      setPicker(null)
      report(reason)
    } finally { setBusy(false) }
  }

  async function navigate(id?: string) {
    if (!picker || busy) return
    setBusy(true)
    try {
      setPicker(await api.browse(id
        ? { action: 'enter', pageId: picker.id, id }
        : { action: 'parent', pageId: picker.id }))
    } catch (reason) { report(reason) }
    finally { setBusy(false) }
  }

  async function prepare(action: WriteAction) {
    if (!repo || busy) return
    const epoch = repositoryEpoch.current
    setBusy(true)
    try {
      if (action.type !== 'resolveGitConflict' && action.type !== 'startGitRebase') setModal(null)
      const next = await api.prepareWrite(repo.id, action)
      if (epoch !== repositoryEpoch.current || next.repositoryId !== repo.id) return
      setApproval(next)
      setHardResetConfirmed(false)
    } catch (reason) {
      if (epoch !== repositoryEpoch.current) return
      if (action.type === 'svnUpdateWorkingCopy' || action.type === 'svnSwitch') reportSvnWorkingCopy(reason)
      else report(reason)
    }
    finally { setBusy(false) }
  }

  async function launchTool(tool: DesktopTool) {
    if (!repo || busy) return
    setMenu('')
    setBusy(true)
    try { await api.launchTool(repo.id, tool) }
    catch (reason) { report(reason) }
    finally { setBusy(false) }
  }

  async function externalDiff(source: Extract<DiffSource, { type: 'index' | 'worktree' }>, paths: string[]) {
    if (!repo || repo.kind !== 'git' || busy || paths.length === 0) return
    setBusy(true)
    try { await api.gitExternalDiff(repo.id, source, paths) }
    catch (reason) { report(reason) }
    finally { setBusy(false) }
  }

  async function execute() {
    if (!approval || busy) return
    const epoch = repositoryEpoch.current
    const type = approval.action.type
    const integratesRemote = approval.action.type === 'gitSync' &&
      ['pullFastForward', 'pullMerge', 'pullRebase'].includes(approval.action.operation)
    const changesHistory = integratesRemote || type === 'gitHistory' || type === 'startGitRebase' || type === 'finishGitOperation'
    const changesStashes = type === 'stashSelected' || type === 'stashAll' || type === 'popStash' ||
      type === 'dropStash' || type === 'renameStash'
    const updatesSvnCopy = type === 'svnUpdateWorkingCopy' || type === 'svnSwitch'
    setBusy(true)
    setApproval(null)
    if (type === 'startGitRebase' || integratesRemote) setModal(null)
    try {
      await api.executeWrite(approval.id, repoId)
      if (epoch !== repositoryEpoch.current) return
      if (approval.action.type === 'resolveGitConflict') setModal(null)
      else setSelection([])
      setIndexSelection([])
      setSource(null)
      setDiff(null)
      if (changesHistory || updatesSvnCopy) setOffset(0)
      if (changesStashes && !historyPath && !historyBranches) {
        setHistory([])
        setOffset(0)
        setHistoryScope(previous => ({ ...previous, id: repoId }))
      }
      if (updatesSvnCopy) {
        setPane('changes')
        setHistory([])
        setHistoryScope(undefined)
        setRevision(null)
      }
      await refreshStatus(repoId)
    } catch (reason) {
      if (epoch !== repositoryEpoch.current) return
      if (updatesSvnCopy) {
        await refreshStatus(repoId)
        if (epoch !== repositoryEpoch.current) return
        setPane('changes')
        setHistory([])
        setHistoryScope(undefined)
        setOffset(0)
        setSelection([])
        setIndexSelection([])
        setRevision(null)
        setSource(null)
        setDiff(null)
        reportSvnWorkingCopy(reason)
      } else report(reason)
      if (changesHistory) {
        setPane('changes')
        setOffset(0)
      }
      if (changesHistory || type === 'applyStash' || type === 'popStash') await refreshStatus(repoId)
    } finally {
      // A write may have finished after the user switched away and back.
      if (epoch !== repositoryEpoch.current && selectedRepository.current === repoId) void refreshStatus(repoId)
      setBusy(false)
    }
  }

  async function savePreferences(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const fields = new FormData(event.currentTarget)
    const value = { theme: fields.get('theme'), language: fields.get('language') } as Preferences
    try {
      await api.savePreferences(value)
      setPreferences(value)
      setModal(null)
    } catch (reason) { report(reason) }
  }

  function chooseRepository(repository: Repository) {
    setMenu('')
    if (repository.id === repoId) return
    repositoryEpoch.current++
    statusEpoch.current++
    setApproval(null)
    setRepoId(repository.id)
  }

  function showCompare(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const fields = new FormData(event.currentTarget)
    const path = fields.has('file') && source?.path ? source.path : undefined
    setSource({ type: 'compare', base: String(fields.get('base')), target: String(fields.get('target')), path })
    if (!path) setFilePreview(false)
    setModal(null)
  }

  function applyHistorySearch(query?: GitHistorySearch) {
    if (offset === null || (!query && !historySearch)) return
    setHistory([])
    setOffset(0)
    setHistoryScope({ id: repoId, path: historyPath, branches: historyBranches, search: query, direct: directHistory, stash: historyStash })
  }

  async function setBranchHidden(branch: BranchReference, hidden: boolean) {
    if (busy || switching.current) return false
    const epoch = repositoryEpoch.current
    setBusy(true)
    try {
      await api.setGitBranchHidden(repoId, branch, hidden)
      if (epoch !== repositoryEpoch.current) return false
      // A direct branch view is allowed even when its root is hidden from ordinary history.
      if (offset !== null && !directHistory && (!historyBranches ||
          (hidden && historyBranches.some(item => item.name === branch.name)))) {
        const remaining = historyBranches?.filter(item => item.name !== branch.name)
        setHistory([])
        setOffset(0)
        setHistoryScope({ id: repoId, path: historyPath, search: historySearch,
          branches: remaining?.length ? remaining : undefined })
      }
      return true
    } catch (reason) {
      if (epoch === repositoryEpoch.current) report(reason)
      return false
    } finally { setBusy(false) }
  }

  function showHistory(path?: string, branches?: BranchReference[], direct = false) {
    setSearch('')
    if (path !== historyPath || branches !== historyBranches || historySearch || historyStash) {
      setHistory([])
      setOffset(0)
      setHistoryScope({ id: repoId, path, branches, direct })
    }
    setMenu('')
    setPane('history')
  }

  function showStashHistory({ entry, revision, subject, snapshot }: StashTarget) {
    setSearch('')
    setHistory([])
    setOffset(0)
    setHistoryScope({ id: repoId, direct: true, stash: { entry, revision, subject, snapshot } })
    setModal(null)
    setPane('history')
  }

  function prepareHistory(operation: 'cherryPick' | 'revertCommit' | 'resetSoft' | 'resetMixed' | 'resetHard', target: string) {
    if (!repo || repo.kind !== 'git' || !status.version || !status.branch) return
    void prepare({ type: 'gitHistory', operation, target, head: status.version, branch: status.branch,
      paths: [], hardConfirmed: operation === 'resetHard' })
  }

  async function captureDiff() {
    if (!workspace.current || !repo || source?.type !== 'compare') return
    try {
      await api.submitCapture({
        id: crypto.randomUUID(), workspaceId: workspace.current.id, repositoryId: repo.id,
        base: source.base, target: source.target, path: source.path,
      })
      setModal('tasks')
    } catch (reason) { report(reason) }
  }

  async function viewEvidence(id: string) {
    const workspaceId = workspace.current?.id
    if (!workspaceId) return
    try {
      const evidence = await api.evidence(workspaceId, id)
      setSource(null)
      setFilePreview(false)
      setDiff({ text: evidence.body, encoding: 'SHA-256 ' + evidence.sha256.slice(0, 12) })
      setModal(null)
    } catch (reason) { report(reason) }
  }

  function showLog() {
    setMenu('')
    setLog([])
    setModal('log')
    void api.log().then(setLog, report)
  }

  const close = () => setModal(null)
  const cancelLabel = t('关闭', 'Close')
  const gitCreationOperation = modal === 'gitInit' ? 'init' : modal === 'gitClone' ? 'clone'
    : modal === 'svnCheckout' ? 'svnCheckout' : modal === 'gitWorktreeCreate' ? 'worktree' : null
  const recent = workspace.recent.filter(item => item.availability !== 'missing')
  const working = status.changes.filter(change => repo?.kind === 'svn' || change.untracked || change.worktree !== ' ')
  const conflictPath = repo?.kind === 'git' && selection.length === 1
    ? working.find(change => change.path === selection[0] && change.conflicted)?.path : undefined
  const staged = status.changes.filter(change => !change.untracked && change.index !== ' ')
  const trackedWorking = working.filter(change => !change.untracked)
  const field = repo?.kind === 'git' ? searchMode : 'loaded'
  const searchLabels = {
    message: t('提交消息', 'Message'), author: t('作者', 'Author'), loaded: t('已加载', 'Loaded'),
  }
  const searchLabel = field === 'loaded' ? t('搜索已加载提交', 'Search loaded history')
    : field === 'author' ? t('搜索作者或邮箱', 'Search author or email')
      : historyPath || historyStash ? t('搜索提交消息', 'Search commit messages')
        : t('搜索消息、提交 ID 或标签', 'Search messages, commit IDs or tags')
  const revisionLookup = history.length === 1 && history[0]?.revision_lookup
  const visibleHistory = field !== 'loaded' ? history : history.filter(item =>
    [item.id, item.author, item.message].some(value => value.toLowerCase().includes(search.toLowerCase())),
  )
  const graphVisible = repo?.kind === 'git' && pane === 'history' && !historySearch
    && (field !== 'loaded' || !search)
  const commitGraph = useMemo(() => graphVisible ? buildCommitGraph(history) : null, [graphVisible, history])
  const actions = {
    stage: t('暂存所选', 'Stage selected'), unstage: t('取消暂存', 'Unstage selected'),
    stageHunks: t('暂存所选差异块', 'Stage selected hunks'),
    unstageHunks: t('取消暂存所选差异块', 'Unstage selected hunks'),
    restoreHunks: t('还原工作区所选差异块', 'Restore selected worktree hunks'),
    editLines: t('应用所选差异行', 'Apply selected diff lines'),
    restoreWorktree: t('用暂存区还原所选工作文件', 'Restore selected working files from index'),
    stopTracking: t('停止跟踪所选文件', 'Stop tracking selected files'),
    gitIgnore: t('忽略所选文件', 'Ignore selected files'),
    restoreHistoricalFile: t('恢复历史文件（含已删除文件）', 'Restore historical file, including deleted files'),
    chooseConflictSide: t('写入所选冲突版本', 'Write selected conflict version'),
    resolveGitConflict: t('写入 Git 冲突处理结果', 'Write Git conflict resolution'),
    add: t('加入版本控制', 'Add to version control'), revert: t('还原所选', 'Revert selected'),
    resolve: t('标记所选冲突为已解决', 'Mark selected conflicts resolved'),
    commit: t('提交', 'Commit'), amend: t('修订上次提交', 'Amend previous commit'),
    gitHistory: t('Git 历史操作', 'Git history operation'),
    startGitRebase: t('确认交互式变基', 'Confirm interactive rebase'),
    finishGitOperation: t('确认 Git 操作', 'Confirm Git operation'),
    createReference: t('新建 Git 引用', 'Create Git reference'),
    deleteReference: t('删除 Git 引用', 'Delete Git reference'),
    createAnnotatedTag: t('新建 Git 附注标签', 'Create annotated Git tag'),
    pinBranch: t('修改分支固定状态', 'Change branch pin'),
    createBranchAndSwitch: t('新建 Git 分支并切换', 'Create Git branch and switch'),
    trackBranch: t('检出并跟踪 Git 分支', 'Check out and track Git branch'),
    fastForwardBranch: t('快进当前 Git 分支', 'Fast-forward current Git branch'),
    configureRemote: t('修改 Git 远端配置', 'Edit Git remote configuration'),
    switchBranch: t('切换 Git 分支', 'Switch Git branch'),
    renameBranch: t('重命名 Git 分支', 'Rename Git branch'),
    setUpstream: t('设置 Git 分支上游', 'Configure Git branch upstream'),
    stashSelected: t('贮藏所选 Git 文件', 'Stash selected Git files'),
    stashAll: t('贮藏全部 Git 改动', 'Stash all Git changes'),
    applyStash: t('应用 Git 贮藏', 'Apply Git stash'),
    popStash: t('弹出 Git 贮藏', 'Pop Git stash'),
    dropStash: t('删除 Git 贮藏', 'Drop Git stash'),
    renameStash: t('重命名 Git 贮藏', 'Rename Git stash'),
    svnIgnore: t('修改工作副本忽略属性', 'Change working copy ignore property'),
    svnChangelist: t('修改 SVN 变更列表', 'Change SVN changelist'),
    svnUpdate: t('更新所选 SVN 文件', 'Update selected SVN files'),
    svnUpdateWorkingCopy: t('更新整个 SVN 工作副本', 'Update entire SVN working copy'),
    svnSwitch: t('切换 SVN 工作副本', 'Switch SVN working copy'),
    svnReverseFile: t('反向合并 SVN 文件', 'Reverse merge SVN file'),
    svnReverseRevision: t('反向合并 SVN 修订', 'Reverse merge SVN revision'),
    svnCleanup: t('清理 SVN 工作副本', 'Clean up SVN working copy'),
  }
  const svnSelected = working.filter(change => selection.includes(change.path) && !change.untracked)
  const canCommit = repo?.kind === 'git' ? staged.length > 0 : selection.length > 0
  const gitOperation = status.gitOperation
  const gitOperationActive = !!(gitOperation || status.gitOperationError)
  const hunkAction = source?.type === 'index' ? 'unstageHunks' : 'stageHunks'
  const canSelectHunks = repo?.kind === 'git' && source && source.type !== 'compare' && !filePreview
    && diff?.sha256 && /^diff --git /u.test(diff.text) && /^@@ -/mu.test(diff.text)
  const editingLines = modal === 'lines' || modal === 'restoreLines'
  function lineActionTitle(operation: 'stage' | 'unstage' | 'restore') {
    if (operation === 'stage') return t('暂存所选行', 'Stage selected lines')
    if (operation === 'unstage') return t('取消暂存所选行', 'Unstage selected lines')
    return t('还原工作区所选行', 'Restore selected worktree lines')
  }
  const lineOperation = modal === 'restoreLines' ? 'restore' : source?.type === 'index' ? 'unstage' : 'stage'
  const patchTitle = editingLines ? lineActionTitle(lineOperation)
    : modal === 'restoreHunks' ? actions.restoreHunks : actions[hunkAction]

  return <div className="workbench" onClick={event => {
    if (menu && event.target instanceof Element && !event.target.closest('.menu-bar')) setMenu('')
  }}>
    <header className="topbar">
      <strong className="brand">DevWorkbench</strong>
      <nav className="menu-bar" aria-label={t('菜单', 'Menu')}>
        <div>
          <button onClick={() => setMenu(menu === 'workspace' ? '' : 'workspace')}
            aria-expanded={menu === 'workspace'}>{t('工作区', 'Workspace')}</button>
          {menu === 'workspace' && <div className="dropdown">
            <button onClick={() => void openPicker()}>{t('打开工作区…', 'Open workspace…')}</button>
            <button disabled={busy} onClick={() => openGitCreation('gitInit')}>{gitCreationTitle('init', t)}…</button>
            <button disabled={busy} onClick={() => openGitCreation('gitClone')}>{gitCreationTitle('clone', t)}…</button>
            <button disabled={busy} onClick={() => openGitCreation('svnCheckout')}>{gitCreationTitle('svnCheckout', t)}…</button>
            <button onClick={() => { setMenu(''); void updateWorkspace(api.refresh) }}>{t('刷新工作区', 'Refresh workspace')} <kbd>F5</kbd></button>
            {workspace.repositories.length > 1 && <button onClick={() => { setMenu(''); setModal('repositories') }}>
              {t('快速切换仓库…', 'Switch repository…')}</button>}
            {recent.length > 0 && <small>{t('最近工作区', 'Recent workspaces')}</small>}
            {recent.map(item => <button key={item.id} title={item.path} onClick={() => {
              setMenu(''); void updateWorkspace(() => api.reopen(item.id))
            }}>{item.path}</button>)}
          </div>}
        </div>
        {repo && <div>
          <button onClick={() => setMenu(menu === 'vcs' ? '' : 'vcs')}
            aria-expanded={menu === 'vcs'}>{repo.kind === 'git' ? 'Git' : 'SVN'}</button>
          {menu === 'vcs' && <div className="dropdown">
            <button onClick={() => { setMenu(''); setPane('changes') }}>{t('查看工作区变更', 'Show changes')}</button>
            <button onClick={() => { setMenu(''); setModal('ignoredPaths') }}>{t('查看忽略项…', 'Show ignored paths…')}</button>
            <button onClick={() => showHistory()}>{t('查看提交历史', 'Show history')}</button>
            {source?.path && <button onClick={() => showHistory(source.path)}>{t('当前文件历史', 'Current file history')}</button>}
            <button onClick={() => { setMenu(''); setModal('compare') }}>{t('比较版本…', 'Compare revisions…')}</button>
            {repo.kind === 'git' && <button onClick={() => { setMenu(''); setModal('gitRefs') }}>
              {t('分支、远端引用与标签…', 'Branches, remote references and tags…')}</button>}
            {repo.kind === 'git' && <button onClick={() => { setMenu(''); setModal('gitRemoteSettings') }}>
              {t('管理本地远端配置…', 'Manage local remote configuration…')}</button>}
            {repo.kind === 'git' && <button disabled={busy} onClick={() => { setMenu(''); setModal('gitRemote') }}>
              {t('检查远端与同步…', 'Check remote and synchronize…')}</button>}
            {repo.kind === 'svn' && <>
              <button onClick={() => { setMenu(''); setModal('svnBrowser') }}>
                {t('浏览 SVN 仓库…', 'Browse SVN repository…')}</button>
              <button onClick={() => { setMenu(''); setModal('svnUpdate') }}>{actions.svnUpdate}…</button>
              <button disabled={busy} onClick={() => { setMenu(''); setModal('svnUpdateWorkingCopy') }}>{actions.svnUpdateWorkingCopy}…</button>
              <button disabled={busy} onClick={() => { setMenu(''); setModal('svnLists') }}>{t('查看变更列表…', 'View changelists…')}</button>
              <button onClick={() => { setMenu(''); setModal('svnRemoteStatus') }}>{t('检查远端更新…', 'Check for incoming changes…')}</button>
              <button disabled={busy} onClick={() => { setMenu(''); void prepare({ type: 'svnCleanup' }) }}>{actions.svnCleanup}…</button>
              <button onClick={() => { setMenu(''); setSvnPropertyPath('.'); setModal('svnProperties') }}>
                {t('工作副本信息与属性…', 'Working copy information and properties…')}</button>
              <button onClick={() => {
                setMenu(''); setSvnPropertyPath(source?.path ?? ''); setModal('svnProperties')
              }}>{t('查看文件属性与锁…', 'Inspect file properties and lock…')}</button>
            </>}
            {repo.kind === 'git' && <>
              <button onClick={() => { setMenu(''); setModal('gitWorktrees') }}>{t('查看工作树…', 'View worktrees…')}</button>
              <button onClick={() => { setMenu(''); setModal('gitStashes') }}>{t('贮藏…', 'Stashes…')}</button>
              <button onClick={() => { setMenu(''); setModal('gitHeadLog') }}>{t('HEAD 引用日志与恢复…', 'HEAD reflog and recovery…')}</button>
              <button disabled={busy || !working.length} onClick={() => { setMenu(''); void prepare({ type: 'stage', paths: working.map(change => change.path) }) }}>{t('暂存全部待暂存文件…', 'Stage all working changes…')}</button>
              <button disabled={busy || !trackedWorking.length} onClick={() => { setMenu(''); void prepare({ type: 'stage', paths: trackedWorking.map(change => change.path) }) }}>{t('仅暂存已跟踪文件…', 'Stage tracked files only…')}</button>
              <button disabled={busy || !staged.length} onClick={() => { setMenu(''); void prepare({ type: 'unstage', paths: staged.map(change => change.path) }) }}>{t('取消全部暂存…', 'Unstage all…')}</button>
              <button disabled={busy || !status.version || gitOperationActive} onClick={() => { setMenu(''); setModal('amend') }}>{actions.amend}…</button>
            </>}
          </div>}
        </div>}
        <div>
          <button onClick={() => setMenu(menu === 'workbench' ? '' : 'workbench')}
            aria-expanded={menu === 'workbench'}>{t('工程台', 'Workbench')}</button>
          {menu === 'workbench' && <div className="dropdown">
            <button onClick={showLog}>{t('版本控制日志…', 'Version control log…')}</button>
            {repo && <>
              <button disabled={busy} onClick={() => void launchTool('fileManager')}>
                {t('在文件管理器中打开仓库', 'Open repository in file manager')}</button>
              <button disabled={busy} onClick={() => void launchTool('terminal')}>
                {t('在终端中打开仓库', 'Open repository in terminal')}</button>
            </>}
            <button onClick={() => { setMenu(''); setModal('updates') }}>{t('检查更新…', 'Check for updates…')}</button>
            {workspace.current && <button onClick={() => { setMenu(''); setModal('tasks') }}>
              {t('本地任务与证据…', 'Local tasks and evidence…')}</button>}
            {workspace.current && <button onClick={() => { setMenu(''); setReviewFolder(null); setModal('ai') }}>
              {t('AI 审查与报告…', 'AI review and reports…')}</button>}
          </div>}
        </div>
        <button onClick={() => { setMenu(''); setModal('preferences') }}>{t('设置', 'Settings')}</button>
      </nav>
      <button className="open-button" onClick={() => void openPicker()}>{t('打开工作区…', 'Open workspace…')}</button>
    </header>
    <div className="workspace-bar">
      <span className="workspace-path" title={workspace.current?.path}>{workspace.current?.path ?? t('尚未打开工作区', 'No workspace is open')}</span>
      {workspace.current && workspace.current.availability !== 'available' &&
        <span className="warning">{t('原工作区不可用', 'Original workspace unavailable')} ({workspace.current.availability})</span>}
      {workspace.scanLimited && <span className="warning">{t('已达到扫描上限', 'Scan limit reached')}</span>}
    </div>
    {repo ? <>
      <div className="repository-tabs" role="group" aria-label={t('仓库', 'Repositories')}>
        {workspace.repositories.map(item => <button key={item.id} title={item.path}
          aria-pressed={item.id === repoId} onClick={() => chooseRepository(item)}><small>{item.kind}</small>{item.name}
          {item.id === repoId && status.changes.length > 0 && <span className="dirty-dot" role="img"
            aria-label={t('有未提交变更', 'Has uncommitted changes')}>●</span>}
        </button>)}
      </div>
      <div className="toolbar">
        <button aria-pressed={pane === 'changes'} onClick={() => setPane('changes')}>{t('版本变更', 'Changes')}</button>
        <button aria-pressed={pane === 'history'} onClick={() => setPane('history')}>{t('全部提交', 'History')}</button>
        <span className="branch" title={status.version}>{status.branch || status.version.slice(0, 12)}</span>
        <button onClick={() => setModal('compare')}>{t('比较版本…', 'Compare…')}</button>
        <button onClick={() => void updateWorkspace(api.refresh)} disabled={busy}>{t('刷新', 'Refresh')}</button>
      </div>
      {gitOperation && <div className="toolbar">
        <strong>{gitOperationTitle(gitOperation.kind, t)}</strong>
        <button disabled={busy || !gitOperation.canContinue} onClick={() =>
          void prepare({ type: 'finishGitOperation', mode: 'continue', snapshot: gitOperation.snapshot })
        }>{t('继续…', 'Continue…')}</button>
        <button disabled={busy} onClick={() =>
          void prepare({ type: 'finishGitOperation', mode: 'abort', snapshot: gitOperation.snapshot })
        }>{t('中止…', 'Abort…')}</button>
        {!gitOperation.canContinue && <span>{t('解决并暂存所有冲突，清理未暂存的受控改动后可继续。', 'Resolve and stage all conflicts and clear unstaged tracked changes before continuing.')}</span>}
      </div>}
      {status.gitOperationError && <p className="warning" role="status">{t('当前 Git 操作无法在此继续或中止。', 'This Git operation cannot be continued or aborted here.')} {status.gitOperationError}</p>}
      {checkoutAccountSaveFailed && <p className="warning" role="status">{t(
        'SVN 检出已完成。账号保存失败，可以在 SVN 仓库账号设置中重试。',
        'SVN checkout completed. Saving the account failed. You can retry from the SVN repository account settings.',
      )}</p>}
      <main className={'work-area ' + (focus ? 'focused' : '')}>
        {!focus && <aside className="sidebar">
          {pane === 'changes' ? <>
            <div className="section-title"><strong>{t('工作区', 'Working tree')}</strong><span>{working.length}</span></div>
            <ChangeList root={repo.path} key={repoId + ':working'} changes={working} selection={selection}
              onSelect={path => setSelection(toggle(selection, path))} onPreview={path => setSource({ type: 'worktree', path })}
              onFolderHistory={showHistory} onFolderReview={path => { setReviewFolder({ path, staged: false }); setModal('ai') }}
              onActivate={repo.kind === 'git' ? path => void prepare({ type: 'stage', paths: [path] }) : undefined} t={t} />
            <div className="actions">
              <button disabled={!selection.length || busy} onClick={() => void prepare({
                type: repo.kind === 'git' ? 'stage' : 'add', paths: selection,
              })}>{repo.kind === 'git' ? actions.stage : actions.add}</button>
              {repo.kind === 'svn' && <button disabled={!selection.length || busy} onClick={() =>
                void prepare({ type: 'revert', paths: selection })}>{actions.revert}</button>}
              {repo.kind === 'svn' && <button disabled={!selection.length || busy || !selection.every(path => working.some(change => change.path === path && change.conflicted))}
                onClick={() => void prepare({ type: 'resolve', paths: selection })}>{actions.resolve}</button>}
              {repo.kind === 'svn' && <button disabled={!selection.length || svnSelected.length !== selection.length || busy}
                onClick={() => setModal('svnChangelist')}>{t('变更列表…', 'Changelist…')}</button>}
              {conflictPath && <button disabled={busy} onClick={() => setModal('gitConflict')}>
                {t('查看冲突…', 'Inspect conflict…')}</button>}
              {repo.kind === 'git' && <button disabled={!selection.length || busy || !selection.every(path => trackedWorking.some(change => change.path === path && !change.conflicted))}
                onClick={() => void prepare({ type: 'restoreWorktree', paths: selection })}>{actions.restoreWorktree}</button>}
              {repo.kind === 'git' && <button disabled={busy || !selection.length || !selection.every(path =>
                trackedWorking.some(change => change.path === path && !change.conflicted && change.worktree === 'M' && change.index === ' '))}
                onClick={() => void prepare({ type: 'stopTracking', paths: selection })}>{actions.stopTracking}…</button>}
              {repo.kind === 'git' && <button disabled={!selection.length || busy}
                onClick={() => void externalDiff({ type: 'worktree', path: selection[0] }, selection)}>
                {t('外部对比', 'External diff')}
              </button>}
              {repo.kind === 'git' && selection.length > 0 && selection.every(path =>
                working.some(change => change.path === path && change.untracked)) && <>
                <button disabled={busy} onClick={() => void prepare({ type: 'gitIgnore', paths: selection, local: true })}>
                  {t('仅在本地忽略…', 'Ignore locally…')}
                </button>
                <button disabled={busy} onClick={() => void prepare({ type: 'gitIgnore', paths: selection, local: false })}>
                  {t('添加到 .gitignore…', 'Add to .gitignore…')}
                </button>
              </>}
            </div>
            {repo.kind === 'git' && <>
              <div className="section-title"><strong>{t('已暂存', 'Index')}</strong><span>{staged.length}</span></div>
              <ChangeList root={repo.path} key={repoId + ':staged'} changes={staged} selection={indexSelection}
                onSelect={path => setIndexSelection(toggle(indexSelection, path))}
                onPreview={path => setSource({ type: 'index', path })}
                onFolderHistory={showHistory} onFolderReview={path => { setReviewFolder({ path, staged: true }); setModal('ai') }}
                onActivate={path => void prepare({ type: 'unstage', paths: [path] })} t={t}/>
              <div className="actions">
                <button disabled={!indexSelection.length || busy} onClick={() =>
                  void prepare({ type: 'unstage', paths: indexSelection })}>{actions.unstage}</button>
                <button disabled={!indexSelection.length || busy}
                  onClick={() => void externalDiff({ type: 'index', path: indexSelection[0] }, indexSelection)}>
                  {t('外部对比', 'External diff')}
                </button>
              </div>
            </>}
            <div className="actions"><button className="primary" disabled={!canCommit || busy || gitOperationActive}
              onClick={() => setModal('commit')}>{actions.commit}…</button></div>
          </> : <>
            <div className="section-title"><strong>{t('提交历史', 'History')}</strong><span>{history.length}</span></div>
            <div className="history">
              <form className="history-search" onSubmit={event => {
                event.preventDefault()
                if (field === 'loaded' || offset === null) return
                const text = search.trim()
                if ([...text].length > 256 || /\p{Cc}/u.test(text)) {
                  report('Enter a single-line Git search of 1 to 256 characters')
                  return
                }
                applyHistorySearch(text ? { field, text } : undefined)
              }}>
                {repo?.kind === 'git' && <div className="actions compact" role="group" aria-label={t('搜索范围', 'Search by')}>
                  {(['message', 'author', 'loaded'] as const).map(mode =>
                    <button key={mode} type="button" aria-pressed={mode === field} disabled={offset === null}
                      onClick={() => {
                        if (mode === 'loaded') applyHistorySearch()
                        setSearchMode(mode)
                        searchInput.current?.focus()
                      }}>{searchLabels[mode]}</button>)}
                </div>}
                <input ref={searchInput} type="search" placeholder={searchLabel} aria-label={searchLabel}
                  value={search} disabled={offset === null} onChange={event => {
                    setSearch(event.target.value)
                    if (!event.target.value) applyHistorySearch()
                  }} />
                {field !== 'loaded' && <button type="submit" disabled={offset === null || !search.trim()}>
                  {t('搜索', 'Search')}</button>}
              </form>
              {historySearch && <div className="actions compact history-scope">
                <code>{revisionLookup ? t('版本查询（整个仓库）', 'Revision lookup (entire repository)')
                  : searchLabels[historySearch.field]}: {historySearch.text}</code>
                <button disabled={offset === null} onClick={() => { setSearch(''); applyHistorySearch() }}>
                  {t('清除搜索', 'Clear search')}</button>
              </div>}
              {offset === null && historyBranches && <p role="status">{tagHistory
                ? t('无法打开所选标签的提交历史。请选择标签或查看全部提交。', 'Could not open history for the selected tag. Select a tag or view all history.')
                : t('所选分支已变化、已隐藏或无法核实。请重新选择分支或查看全部提交。',
                  'Selected branches changed, are hidden or could not be verified. Select branches again or view all history.')}</p>}
              {(historyPath || historyBranches || historyStash) && <div className="actions compact history-scope">
                {historyPath && <code>{historyPath}</code>}
                {historyStash && <>
                  <code title={historyStash.revision}>{`stash@{${historyStash.entry}} · ${historyStash.subject}`}</code>
                  <button onClick={() => setModal('gitStashes')}>{t('选择贮藏…', 'Select stash…')}</button>
                </>}
                {historyBranches?.map(item => <code key={item.name} title={item.revision}>{item.name}</code>)}
                {historyBranches && <button onClick={() => setModal('gitRefs')}>
                  {tagHistory ? t('选择标签…', 'Select tag…') : t('选择分支…', 'Select branches…')}</button>}
                <button onClick={() => showHistory()}>{t('全部提交', 'All history')}</button>
              </div>}
              {repo?.kind === 'git' && !historyPath && !historyStash && status.branch && status.version &&
                <button disabled={busy || gitOperationActive} onClick={() => { setRebaseBase(''); setModal('gitRebase') }}>
                  {t('从根提交开始交互式变基…', 'Interactive rebase from root…')}
                </button>}
              {visibleHistory.map((item, index) => <div className="history-row" key={item.id}
                style={commitGraph ? { paddingInlineStart: commitGraph.width } : undefined}>
                {commitGraph && <CommitGraph row={commitGraph.rows[index]} width={commitGraph.width}
                  spacing={commitGraph.spacing} />}
                <div><code>{item.id.slice(0, 12)}</code> <span>{item.author}</span>
                  {item.stash && <code>{` stash@{${item.stash.entry}}`}</code>}
                  {item.references?.map(reference => <code className="history-reference" title={reference}
                    key={reference}>{reference.replace(/^refs\/(heads|remotes|tags)\//, '')}</code>)}</div>
                <strong title={item.message}>{item.message.split('\n')[0]}</strong>
                <small>{item.date}</small>
                <div className="actions compact">
                  <button onClick={() => setBase(item.id)} aria-pressed={base === item.id}>{t('设为基线 A', 'Set base A')}</button>
                  <button onClick={() => setTarget(item.id)} aria-pressed={target === item.id}>{t('设为目标 B', 'Set target B')}</button>
                  {item.stash && <button onClick={() => { if (item.stash) showStashHistory(item.stash) }}>{t('查看贮藏历史', 'View stash history')}</button>}
                  {repo?.kind === 'git' && !item.stash && <>
                    <button onClick={() => prepareHistory('cherryPick', item.id)}>{t('拣选…', 'Cherry-pick…')}</button>
                    <button onClick={() => prepareHistory('revertCommit', item.id)}>{t('反转提交…', 'Revert commit…')}</button>
                    <button onClick={() => prepareHistory('resetSoft', item.id)}>{t('软重置…', 'Soft reset…')}</button>
                    <button onClick={() => prepareHistory('resetMixed', item.id)}>{t('混合重置…', 'Mixed reset…')}</button>
                    <button onClick={() => prepareHistory('resetHard', item.id)}>{t('硬重置…', 'Hard reset…')}</button>
                    <button disabled={busy || !status.branch || item.id === status.version || gitOperationActive}
                      onClick={() => { setRebaseBase(item.id); setModal('gitRebase') }}>{t('以此为基线变基…', 'Rebase commits after this…')}</button>
                  </>}
                  <button onClick={() => { setRevision(item); setModal('revision') }}>{t('详情…', 'Details…')}</button>
                </div>
              </div>)}
              {offset !== null && history.length === offset + 100 && history.length < 1000 &&
                <button onClick={() => setOffset(offset + 100)}>{t('加载更多', 'Load more')}</button>}
            </div>
          </>}
        </aside>}
        <section className="preview">
          <div className="preview-toolbar">
            <strong title={source && 'path' in source ? source.path : undefined}>
              {source && 'path' in source && source.path ? source.path : t('版本差异', 'Diff')}
            </strong>
            <div className="spacer"/>
            {source?.type === 'compare' && !filePreview && diff && <button onClick={() => void captureDiff()}>
              {t('采集差异证据', 'Capture evidence')}</button>}
            {source?.path && <button aria-pressed={filePreview} onClick={() => setFilePreview(!filePreview)}>
              {t('文件预览', 'File preview')}</button>}
            {canSelectHunks && <button disabled={busy} onClick={() => setModal('hunks')}>{actions[hunkAction]}…</button>}
            {canSelectHunks && <button disabled={busy} onClick={() => setModal('lines')}>
              {lineActionTitle(source.type === 'index' ? 'unstage' : 'stage')}…
            </button>}
            {canSelectHunks && source.type === 'worktree' && <>
              <button disabled={busy} onClick={() => setModal('restoreHunks')}>{t('还原所选块…', 'Restore hunks…')}</button>
              <button disabled={busy} onClick={() => setModal('restoreLines')}>{t('还原所选行…', 'Restore lines…')}</button>
            </>}
            {!filePreview && source && diff?.sha256 && /^(diff --git |Index: )/.test(diff.text) &&
              <button disabled={busy} onClick={() => {
                if (diff.sha256) void openPicker(null, { type: 'patch', repositoryId: repo.id, source, sha256: diff.sha256 })
              }}>{t('另存补丁…', 'Save patch as…')}</button>}
            {!filePreview && <>
            <button aria-pressed={layout === 'unified'} onClick={() => setLayout('unified')}>{t('单栏', 'Unified')}</button>
            <button aria-pressed={layout === 'split'} onClick={() => setLayout('split')}>{t('左右', 'Split')}</button>
            <button aria-pressed={layout === 'raw'} onClick={() => setLayout('raw')}>{t('原始', 'Raw')}</button>
            </>}
            <button aria-pressed={focus} onClick={() => setFocus(!focus)}>{t('专注', 'Focus')}</button>
          </div>
          {filePreview && source?.path ? <FilePreviewView key={repoId + JSON.stringify(source)} id={repoId} source={source} t={t}
            onExport={repo.kind === 'git' ? item => void openPicker(null, item) : undefined}
            onRestore={repo.kind === 'git' && !busy ? (path, revision, sha256) =>
              void prepare({ type: 'restoreHistoricalFile', path, source: revision, sha256 }) : undefined}/>
            : diff ? <DiffView key={repoId + JSON.stringify(source) + ':' + diff.sha256}
              diff={diff} layout={layout} t={t} repositoryId={repoId} source={source ?? undefined}/> : <p className="muted empty">
            {source ? t('等待读取差异', 'Waiting for diff') : t('选中文件或比较两个版本', 'Select a file or compare revisions')}
          </p>}
        </section>
      </main>
    </> : <main className="empty-workspace">
      <p>{workspace.current ? t('扫描范围内没有可读取的仓库。', 'No readable repositories in the scan range.')
        : t('打开包含 Git 或 SVN 仓库的目录。', 'Open a directory containing Git or SVN repositories.')}</p>
      <div className="empty-workspace-actions">
        {!workspace.current && <button className="primary" onClick={() => void openPicker()}>{t('打开工作区…', 'Open workspace…')}</button>}
        <button disabled={busy} onClick={() => openGitCreation('gitInit')}>{gitCreationTitle('init', t)}…</button>
        <button disabled={busy} onClick={() => openGitCreation('gitClone')}>{gitCreationTitle('clone', t)}…</button>
        <button disabled={busy} onClick={() => openGitCreation('svnCheckout')}>{gitCreationTitle('svnCheckout', t)}…</button>
      </div>
    </main>}
    <footer className="statusbar"><span>{workspace.repositories.length} {t('个仓库', 'repositories')}</span>
      {busy && <span>{t('正在执行操作', 'Operation in progress')}</span>}
      <span className="spacer"/><span>{workspace.current && t('扫描深度 ', 'Scan depth ') + workspace.current.depth}</span>
    </footer>
    {gitCreationOperation && <Dialog title={gitCreationTitle(gitCreationOperation, t)} onClose={close}
      closeLabel={cancelLabel} closeDisabled={busy}>
      <GitCreationPanel operation={gitCreationOperation} busy={busy} onBusy={setBusy} onClose={close}
        worktree={gitCreationOperation === 'worktree' ? worktreeTarget : undefined}
        onCreated={(next, accountSaveFailed, worktree) => {
          if (worktree) {
            setCreatedWorktree(worktree)
            setModal('gitWorktrees')
            return
          }
          applyWorkspace(next)
          setCheckoutAccountSaveFailed(accountSaveFailed)
          setPane('changes')
          setFocus(false)
          close()
        }} t={t}/>
    </Dialog>}
    {modal === 'legacyArchive' && workspace.current && <Dialog title={t('旧版归档', 'Legacy archive')} onClose={close} closeLabel={cancelLabel}>
      <LegacyArchive key={workspace.current.id} workspace={workspace.current} t={t}/>
    </Dialog>}
    {modal === 'picker' && <Dialog title={exportSource ? t('另存为', 'Save as') : importMode ? t('导入旧版数据', 'Import legacy data') : t('打开工作区', 'Open workspace')} onClose={closePicker} closeLabel={cancelLabel} closeDisabled={busy}>
      {savedFile && <p role="status">{t('已保存', 'Saved')} {savedFile}</p>}
      {importTarget && <p className="field">{t('目标工作区：', 'Destination workspace: ')}<strong>{importTarget.path}</strong></p>}
      {gitImport && <p className="field">{t('目标 Git 工作树：', 'Destination Git working tree: ')}<strong>{gitImport.path}</strong></p>}
      {staleTarget && <p className="error-text" role="alert">{importMode === 'gitReferences'
        ? t('仓库已更改，请重新选择。', 'The repository changed. Select it again.')
        : t('工作区已更改，请重新选择。', 'The workspace changed. Select it again.')}</p>}
      {imported && importMode ? <>
        <ImportResult mode={importMode} summary={imported} t={t}/>
        <div className="dialog-actions">
          {importTarget && !staleTarget && <button disabled={busy} onClick={() => setModal('legacyArchive')}>{t('查看旧版归档', 'View legacy archive')}</button>}
          <button disabled={busy} onClick={closePicker}>{t('完成', 'Done')}</button>
        </div>
      </> : <>
      {importMode === 'profile' && <p className="field">{t('选择旧版数据目录副本，导入最近工作区、外观、语言、更新渠道和窗口布局，并归档有关联的历史任务和文档。', 'Choose a copy of the legacy data directory to import recent workspaces, appearance, language, update channel and window layout, and archive associated tasks and documents.')}</p>}
      {importMode === 'workspaceDocuments' && <p className="field">{t('选择包含 .devworkbench/code-reports/ 的工作区副本。报告和证据可能含源码，只会归档到上面的工作区，不会发送给 AI。', 'Select a workspace copy containing .devworkbench/code-reports/. Reports and evidence may include source code. They are archived only in the workspace above, not sent to AI.')}</p>}
      {importMode === 'gitReferences' && <p className="field">{t(
        '选择旧版数据目录副本，导入固定分支、隐藏分支和引用树展开设置。已有设置按组保留。旧版只记录 Windows 工作树路径的摘要，无法区分同一路径下重建的仓库。请确认上面的路径仍对应原仓库。',
        'Choose a copy of the legacy data directory to import pins, hidden branches and folder settings. Existing groups are kept. The old app stored only a hash of the Windows working tree path. Confirm that the original repository is still at the path above.')}</p>}
      {importMode === 'svnCredentials' && <p className="field">{t('选择旧版数据目录的副本，将同一 Windows 用户的 SVN 账号导入当前工作副本。', 'Choose a copy of the legacy data directory to import the same Windows user’s SVN account for this working copy.')}</p>}
      {importMode === 'aiCredentials' && <p className="field">{t('选择旧版数据目录的副本，将同一 Windows 用户的活动 AI 配置转存到系统凭据库。', 'Choose a copy of the legacy data directory to move the same Windows user’s active AI profile into the system vault.')}</p>}
      <DirectoryPicker page={picker} busy={busy} onNavigate={id => void navigate(id)} t={t}/>
      {exportSource && !savedFile && <label className="field">{t('文件名', 'Filename')}
        <input value={exportName} onChange={event => setExportName(event.target.value)} maxLength={128}/></label>}
      <div className="dialog-actions"><button disabled={busy} onClick={closePicker}>{t('取消', 'Cancel')}</button>
        <button className="primary" disabled={!picker?.location || busy || staleTarget || Boolean(exportSource && !exportName)} onClick={() =>
          exportSource ? void saveExport() : importMode ? void importProfile() : picker && void updateWorkspace(() => api.selectDirectory(picker.id))}>
          {exportSource ? t('保存新文件', 'Save new file') : importMode ? t('确认导入', 'Confirm import') : t('选择此目录', 'Use this directory')}</button></div>
      </>}
    </Dialog>}
    {modal === 'preferences' && <Dialog title={t('设置', 'Settings')} onClose={close} closeLabel={cancelLabel}>
      <form onSubmit={savePreferences}>
        <fieldset><legend>{t('外观', 'Appearance')}</legend>
          {(['system', 'dark', 'light'] as const).map(theme =>
            <label key={theme}><input type="radio" name="theme" value={theme} defaultChecked={preferences.theme === theme}/>
              {theme === 'system' ? t('跟随系统', 'System') : theme === 'dark' ? t('深色', 'Dark') : t('浅色', 'Light')}</label>)}
        </fieldset>
        <fieldset><legend>{t('语言', 'Language')}</legend>
          <label><input type="radio" name="language" value="zh-CN" defaultChecked={preferences.language === 'zh-CN'}/>简体中文</label>
          <label><input type="radio" name="language" value="en-US" defaultChecked={preferences.language === 'en-US'}/>English</label>
        </fieldset>
        {workspace.current && <fieldset><legend>{t('工作区扫描深度', 'Workspace scan depth')}</legend>
          {[0, 1, 2].map(depth => <button type="button" key={depth} aria-pressed={workspace.current?.depth === depth}
            disabled={busy} onClick={() => {
              const id = workspace.current?.id
              if (id) void updateWorkspace(() => api.setDepth(id, depth))
            }}>{depth}</button>)}
        </fieldset>}
        <fieldset><legend>{t('SVN 认证', 'SVN authentication')}</legend>
          <button type="button" onClick={() => setModal('svnDefaultAccount')}>{t('默认 SVN 账号…', 'Default SVN account…')}</button>
          {repo?.kind === 'svn' && <button type="button" onClick={() => setModal('svnRepositoryAccount')}>{t('当前项目 SVN 账号…', 'Current repository SVN account…')}</button>}
        </fieldset>
        <fieldset><legend>{t('旧版 v0.2.11', 'Legacy v0.2.11')}</legend>
          <button type="button" onClick={() => void openPicker('profile')}>{t('导入工作区与偏好…', 'Import workspaces and preferences…')}</button>
          {workspace.current?.availability === 'available' && <>
            <button type="button" onClick={() => void openPicker('workspaceDocuments')}>{t('导入旧报告副本…', 'Import legacy report copy…')}</button>
            <button type="button" onClick={() => setModal('legacyArchive')}>{t('查看旧版归档', 'View legacy archive')}</button>
          </>}
          <button type="button" onClick={() => void openPicker('aiCredentials')}>{t('导入 Windows AI 凭据…', 'Import Windows AI credentials…')}</button>
          {repo?.kind === 'git' && <button type="button" disabled={busy} onClick={() => void openPicker('gitReferences')}>
            {t('导入旧版 Git 引用偏好…', 'Import legacy Git reference preferences…')}</button>}
          {repo?.kind === 'svn' && <button type="button" onClick={() => void openPicker('svnCredentials')}>{t('将旧 Windows SVN 账号导入当前项目…', 'Import old Windows SVN account for this repository…')}</button>}
        </fieldset>
        <div className="dialog-actions"><button type="button" onClick={close}>{t('取消', 'Cancel')}</button>
          <button className="primary" type="submit">{t('保存', 'Save')}</button></div>
      </form>
    </Dialog>}
    {(modal === 'svnDefaultAccount' || (modal === 'svnRepositoryAccount' && repo?.kind === 'svn')) &&
      <Dialog title={modal === 'svnDefaultAccount' ? t('默认 SVN 账号', 'Default SVN account') : t('当前项目 SVN 账号', 'Current repository SVN account')}
        onClose={close} closeLabel={cancelLabel}>
        <SvnAccount id={modal === 'svnRepositoryAccount' ? repo?.id : undefined} t={t} onSaved={close}/>
      </Dialog>}
    {modal === 'log' && <Dialog title={t('版本控制日志', 'Version control log')} onClose={close} closeLabel={cancelLabel}>
      <div className="log">{log.map((item, index) => <p key={index}>
        {new Date(item.time * 1000).toLocaleString(preferences.language)} · {item.kind.toUpperCase()} · {gitCreationLogLabel(item.action, t)} ·
        {item.succeeded ? t(' 成功', ' Succeeded') : t(' 失败', ' Failed')}</p>)}
        {!log.length && <p className="muted">{t('没有操作记录', 'No operations recorded')}</p>}</div>
    </Dialog>}
    {modal === 'compare' && <Dialog title={t('比较版本', 'Compare revisions')} onClose={close} closeLabel={cancelLabel}>
      <form onSubmit={showCompare}>
        <label className="field">{t('基线 A', 'Base A')}<input name="base" required value={base}
          onChange={event => setBase(event.target.value)}/></label>
        <label className="field">{t('目标 B', 'Target B')}<input name="target" required value={target}
          onChange={event => setTarget(event.target.value)}/></label>
        {source?.path && <label><input type="checkbox" name="file"/> {t('仅比较所选文件', 'Compare only the selected file')} · {source.path}</label>}
        <div className="dialog-actions"><button type="button" onClick={() => { setBase(target); setTarget(base) }}
          disabled={!base || !target}>{t('交换 A/B', 'Swap A/B')}</button>
          <button className="primary" type="submit">{t('比较', 'Compare')}</button></div>
      </form>
    </Dialog>}
    {modal === 'tasks' && workspace.current && <Dialog title={t('本地任务与证据', 'Local tasks and evidence')} onClose={close} closeLabel={cancelLabel}>
      <TaskList key={workspace.current.id} workspaceId={workspace.current.id} t={t}
        onEvidence={id => void viewEvidence(id)} onError={report}/>
    </Dialog>}
    {(modal === 'hunks' || modal === 'restoreHunks' || editingLines) && canSelectHunks &&
      <Dialog title={patchTitle} onClose={close} closeLabel={cancelLabel}>
        <form onSubmit={event => {
          event.preventDefault()
          const selected = new FormData(event.currentTarget).getAll('patch').map(Number)
          const sha256 = diff.sha256
          if (!selected.length || !sha256) return
          const paths = [source.path]
          if (editingLines) {
            void prepare({ type: 'editLines', operation: lineOperation, paths, lines: selected, sha256 })
          } else if (modal === 'restoreHunks') {
            void prepare({ type: 'restoreHunks', paths, hunks: selected, sha256 })
          } else {
            void prepare({ type: hunkAction, paths, hunks: selected })
          }
        }}>
          <fieldset className="picker-list patch-choices"><legend>{source.path}</legend>
            {patchChoices(diff.text, editingLines).slice(0, 1024).map(({ id, label }) =>
              <label key={id} title={label}><input name="patch" type="checkbox" value={id}/> <code>{label.slice(0, 300)}</code></label>)}
          </fieldset>
          <div className="dialog-actions"><button className="primary" disabled={busy}>{t('核对选中变更', 'Review selection')}</button></div>
        </form>
      </Dialog>}
    {(modal === 'commit' || modal === 'amend') && <Dialog title={actions[modal]} onClose={close} closeLabel={cancelLabel}>
      <form onSubmit={event => {
        event.preventDefault()
        const message = new FormData(event.currentTarget).get('message')
        if (typeof message === 'string') void prepare({ type: modal,
          paths: repo?.kind === 'git' ? staged.map(change => change.path) : selection, message })
      }}>
        <label className="field">{t('提交说明', 'Commit message')}<textarea name="message" required rows={6}/></label>
        <div className="dialog-actions"><button type="button" onClick={close}>{t('取消', 'Cancel')}</button>
          <button className="primary" type="submit">{t('核对提交范围', 'Review commit scope')}</button></div>
      </form>
    </Dialog>}
    {modal === 'gitRefs' && repo?.kind === 'git' && <Dialog title={t('Git 引用', 'Git references')} onClose={close}
      closeLabel={cancelLabel} closeDisabled={busy}>
      <GitReferences key={repo.id} id={repo.id} t={t} onError={report} onPrepare={action => void prepare(action)}
        busy={busy} onVisibility={setBranchHidden} historyBranches={tagHistory ? undefined : historyBranches}
        onHistory={(branches, direct) => { close(); showHistory(undefined, branches, direct) }}
        onWorktree={reference => {
          setCreatedWorktree(null)
          setWorktreeTarget({ type: 'worktree', repositoryId: repo.id, reference })
          setModal('gitWorktreeCreate')
        }}
        branch={status.branch} version={status.version}/>
    </Dialog>}
    {modal === 'gitRemoteSettings' && repo?.kind === 'git' && <Dialog title={t('本地远端配置', 'Local remote configuration')} onClose={close} closeLabel={cancelLabel}>
      <GitRemoteSettings key={repo.id} id={repo.id} t={t} onError={report} onPrepare={action => void prepare(action)}/>
    </Dialog>}
    {modal === 'gitRemote' && repo?.kind === 'git' && <Dialog title={t('Git 远端与同步', 'Git remote and synchronization')} onClose={close} closeLabel={cancelLabel}>
      <GitRemote key={repo.id} id={repo.id} t={t} onPrepare={action => void prepare(action)}/>
    </Dialog>}
    {modal === 'ignoredPaths' && repo && <Dialog title={t('忽略项', 'Ignored paths')} onClose={close} closeLabel={cancelLabel}>
      <IgnoredPaths key={repo.id} id={repo.id} t={t}/>
    </Dialog>}
    {modal === 'svnLists' && repo?.kind === 'svn' && <Dialog title={t('查看变更列表', 'View changelists')} onClose={close} closeLabel={cancelLabel}>
      <SvnChangelists key={repo.id} id={repo.id} root={repo.path} t={t}/>
    </Dialog>}
    {modal === 'svnRemoteStatus' && repo?.kind === 'svn' && <Dialog title={t('远端更新', 'Incoming changes')} onClose={close} closeLabel={cancelLabel}>
      <SvnUpdates key={repo.id} id={repo.id} t={t} busy={busy} onPrepare={action => void prepare(action)}/>
    </Dialog>}
    {modal === 'gitWorktrees' && repo?.kind === 'git' && <Dialog title={t('查看工作树', 'View worktrees')} onClose={close} closeLabel={cancelLabel}>
      {createdWorktree && <p role="status">{t('已创建工作树', 'Worktree created')} · {createdWorktree}</p>}
      <GitWorktrees key={repo.id} id={repo.id} t={t}/>
    </Dialog>}
    {modal === 'gitHeadLog' && repo?.kind === 'git' && <Dialog title={t('HEAD 引用日志与恢复', 'HEAD reflog and recovery')} onClose={close} closeLabel={cancelLabel}>
      <GitHeadLog key={repo.id} id={repo.id} t={t} onPrepare={action => void prepare(action)}/>
    </Dialog>}
    {modal === 'gitConflict' && repo && conflictPath && <Dialog title={t('Git 文件冲突', 'Git file conflict')} onClose={close} closeLabel={cancelLabel}>
      <GitConflict key={repo.id + '/' + conflictPath} id={repo.id} path={conflictPath} t={t} busy={busy}
        rebasing={gitOperation?.kind === 'rebase'} onPrepare={action => void prepare(action)}/>
    </Dialog>}
    {modal === 'gitRebase' && repo?.kind === 'git' && <Dialog title={t('交互式变基', 'Interactive rebase')} onClose={close} closeLabel={cancelLabel}>
      <GitRebase key={repo.id + '/' + rebaseBase + '/' + status.version} id={repo.id}
        base={rebaseBase} target={target} head={status.version} branch={status.branch} t={t} busy={busy}
        onPrepare={action => void prepare(action)}/>
    </Dialog>}
    {modal === 'gitStashes' && repo?.kind === 'git' && <Dialog title={t('Git 贮藏', 'Git stashes')} onClose={close} closeLabel={cancelLabel}>
      <GitStashes key={repo.id} id={repo.id} t={t} canStashAll={Boolean(status.version && status.changes.length &&
        !status.changes.some(change => change.conflicted))} paths={!staged.length && selection.every(path =>
        trackedWorking.some(change => change.path === path && change.worktree === 'M' && !change.conflicted))
        ? selection : []} onPrepare={action => void prepare(action)} onHistory={showStashHistory} onCompare={(base, target) => {
          setBase(base); setTarget(target); setSource({ type: 'compare', base, target }); setFilePreview(false); close()
        }}/>
    </Dialog>}
    {modal === 'svnProperties' && repo?.kind === 'svn' && <Dialog title={t('SVN 信息与属性', 'SVN information and properties')} onClose={close} closeLabel={cancelLabel}>
      {svnPropertyPath === '.'
        ? <SvnProperties id={repo.id} path="." t={t} onError={report} onPrepare={action => void prepare(action)}/>
        : <SvnWorkingFile id={repo.id} path={svnPropertyPath} t={t} onError={report} onPrepare={action => void prepare(action)}/>}
    </Dialog>}
    {modal === 'svnBrowser' && repo?.kind === 'svn' && <Dialog title={t('浏览 SVN 仓库', 'Browse SVN repository')} onClose={close} closeLabel={cancelLabel}>
      <SvnBrowser key={repo.id} id={repo.id} t={t} busy={busy}
        onExport={source => void openPicker(null, source)} onPrepare={action => void prepare(action)}/>
    </Dialog>}
    {modal === 'svnUpdateWorkingCopy' && repo?.kind === 'svn' && <Dialog title={actions.svnUpdateWorkingCopy} onClose={close} closeLabel={cancelLabel}>
      <form onSubmit={event => {
        event.preventDefault()
        const data = new FormData(event.currentTarget)
        void prepare({ type: 'svnUpdateWorkingCopy', target: String(data.get('target')) })
      }}>
        <p>{t('当前修订', 'Current revision')} <code>{status.version ? `r${status.version}` : '—'}</code></p>
        <label className="field">{t('目标数字修订', 'Target revision number')}
          <input name="target" required inputMode="numeric" pattern="[1-9][0-9]*" maxLength={18}/>
        </label>
        <div className="dialog-actions">
          <button type="button" onClick={close}>{cancelLabel}</button>
          <button type="submit" disabled={busy}>{t('审阅整个工作副本的更新…', 'Review entire working copy update…')}</button>
        </div>
      </form>
    </Dialog>}
    {modal === 'svnUpdate' && repo?.kind === 'svn' && <Dialog title={actions.svnUpdate} onClose={close} closeLabel={cancelLabel}>
      <form onSubmit={event => {
        event.preventDefault()
        const data = new FormData(event.currentTarget)
        const paths = String(data.get('paths')).split('\n').filter(Boolean)
        void prepare({ type: 'svnUpdate', paths, target: String(data.get('target')) })
      }}>
        <label className="field">{t('目标修订号', 'Target revision')}
          <input name="target" required inputMode="numeric" pattern="[0-9]+" maxLength={18}/>
        </label>
        <label className="field">{t('未修改的受控文件路径，每行一项（最多 16 项）', 'Clean tracked file paths, one per line (up to 16)')}
          <textarea name="paths" required rows={6} maxLength={16384} defaultValue={source?.path ?? ''}/>
        </label>
        <div className="dialog-actions"><button type="submit">{t('核对更新范围…', 'Review update scope…')}</button></div>
      </form>
    </Dialog>}
    {modal === 'svnChangelist' && repo?.kind === 'svn' && <Dialog title={actions.svnChangelist} onClose={close} closeLabel={cancelLabel}>
      <ul className="confirmation">
        {svnSelected.map(change => <li key={change.path}>{change.path}{change.changelist && ` · ${change.changelist}`}</li>)}
      </ul>
      <form onSubmit={event => {
        event.preventDefault()
        const name = String(new FormData(event.currentTarget).get('name'))
        void prepare({ type: 'svnChangelist', paths: selection, name })
      }}>
        <label className="field">{t('变更列表名称', 'Changelist name')}<input name="name" required maxLength={128}/></label>
        <div className="dialog-actions">
          <button type="button" disabled={!svnSelected.every(change => change.changelist)} onClick={() =>
            void prepare({ type: 'svnChangelist', paths: selection, name: null })}>
            {t('从列表移出…', 'Remove from list…')}
          </button>
          <button type="submit">{t('分配到列表…', 'Assign to list…')}</button>
        </div>
      </form>
    </Dialog>}
    {modal === 'revision' && revision && repo && <Dialog title={t('版本详情', 'Revision details')} onClose={close} closeLabel={cancelLabel}>
      <RevisionPanel root={repo.path} id={repo.id} item={revision} kind={repo.kind} t={t} onError={report}
        onReverseFile={(path, change) => void prepare({ type: 'svnReverseFile', path, change })}
        onReverseRevision={change => void prepare({ type: 'svnReverseRevision', change })}
        onBrowseTree={() => setModal('gitTree')} onCompare={(base, target, path) => {
        setBase(base); setTarget(target); setSource({ type: 'compare', base, target, path }); setFilePreview(false); close()
      }}/>
    </Dialog>}
    {modal === 'gitTree' && revision && repo?.kind === 'git' && <Dialog title={t('Git 文件树', 'Git file tree')} onClose={close} closeLabel={cancelLabel}>
      <GitTree key={repo.id + '/' + revision.id} id={repo.id} revision={revision.id} t={t}
        onExport={source => void openPicker(null, source)}/>
    </Dialog>}
    {approval && <Dialog title={approval.action.type === 'gitSync'
      ? gitSyncTitle(approval.action.operation, t)
      : approval.action.type === 'editLines'
      ? lineActionTitle(approval.action.operation)
      : approval.action.type === 'svnLock'
        ? (approval.action.unlock ? t('解锁 SVN 文件', 'Unlock SVN file') : t('锁定 SVN 文件', 'Lock SVN file'))
        : actions[approval.action.type]} onClose={() => setApproval(null)} closeLabel={cancelLabel}>
      <div className="confirmation">
        <p>{approval.repository}</p>
        <code>{approval.branch && `${approval.branch} · `}{approval.version || t('尚无提交', 'No commits yet')}</code>
        {'paths' in approval.action && <ul>{approval.action.paths.map(path => <li key={path}>{path}</li>)}</ul>}
        {approval.action.type === 'restoreHistoricalFile' && approval.restoreMode &&
          <HistoricalRestoreConfirmation action={approval.action} mode={approval.restoreMode} t={t}/>}
        {approval.action.type === 'chooseConflictSide' && <>
          <p>{t('用该版本覆盖工作文件。核对内容后可暂存以解决冲突。', 'Replace the working file with this version. Review its contents and stage the file to resolve the conflict.')}</p>
          <p><code>{approval.action.path}</code></p>
          <p>{approval.action.side === 'ours' ? t('当前侧', 'Current side') : t('传入侧', 'Incoming side')} <code>{approval.action.object}</code></p>
        </>}
        {approval.action.type === 'resolveGitConflict' && <>
          <p><code>{approval.action.path}</code></p>
          {approval.action.resolution.type === 'delete' ? <>
            <p>{approval.action.resolution.side === 'ours' ? t('当前侧已删除文件。', 'The current side deleted the file.')
              : t('传入侧已删除文件。', 'The incoming side deleted the file.')}</p>
            <p>{t('删除所列工作文件。单独暂存该路径才会在 Git 中记录删除。', 'Delete the listed working file. Stage this path separately to record the deletion in Git.')}</p>
          </> : <>
            <p>{t('以以下内容替换工作文件。请单独暂存该文件以解决冲突。', 'Replace the working file with this content. Stage it separately to resolve the conflict.')}</p>
            {approval.conflict?.format && <p>{approval.conflict.format.encoding} · {approval.conflict.format.lineEnding}</p>}
            <pre className="approved-patch">{approval.action.resolution.text || t('空文件', 'Empty file')}</pre>
          </>}
          {approval.conflict && <p>{t('工作文件 SHA-256', 'Working file SHA-256')} <code>{approval.conflict.workingSha256}</code></p>}
        </>}
        {approval.action.type === 'stopTracking' && <p>{t('保留磁盘上的文件，并在 Git 暂存区记录删除。',
          'Keep the files on disk and stage their removal from Git.')}</p>}
        {approval.action.type === 'gitIgnore' && <p>{t('忽略规则文件', 'Ignore rules file')}{' '}
          <code>{approval.action.local ? '.git/info/exclude' : '.gitignore'}</code></p>}
        {approval.action.type === 'stashSelected' && <>
          <p>{t('保存所选文件的改动，并将这些工作文件还原到当前提交。', 'Save the selected edits and restore these working files to the current commit.')}</p>
          <pre>{approval.action.message}</pre>
        </>}
        {approval.action.type === 'stashAll' && <>
          <p>{t('保存下列改动，并清理暂存区和工作树中的这些改动。', 'Save the changes below and remove them from the index and working tree.')}</p>
          <p>{approval.action.includeUntracked ? t('包含未跟踪文件。', 'Includes untracked files.')
            : t('保留未跟踪文件。', 'Keeps untracked files.')}</p>
          <pre>{approval.action.message}</pre>
        </>}
        {'stash' in approval.action && <>
          <p><code>{`stash@{${approval.action.stash.entry}} · ${approval.action.stash.revision}`}</code></p>
          <pre>{approval.action.stash.subject}</pre>
          {approval.action.type === 'applyStash' && <p>{t('应用贮藏并保留条目。', 'Apply the stash and keep the entry.')}</p>}
          {approval.action.type === 'popStash' && <p>{t('应用成功后删除该条目。失败或冲突时保留。', 'Remove this entry after a successful apply. Keep it on failure or conflict.')}</p>}
          {'restoreIndex' in approval.action && <p>{approval.action.restoreIndex
            ? t('恢复原暂存区状态。', 'Restore the original index state.')
            : t('按 Git 默认方式应用工作树改动。贮藏时的暂存区状态需要单独勾选恢复。', 'Apply working-tree changes with Git defaults. Enable Restore index to restore the saved index state.')}</p>}
          {approval.action.type === 'dropStash' && <p>{t('从贮藏列表删除该条目。', 'Remove this entry from the stash list.')}</p>}
          {approval.action.type === 'renameStash' && <pre>{approval.action.message}</pre>}
        </>}
        {'revision' in approval.action && <p><code>{
          approval.action.type === 'createAnnotatedTag' || ('kind' in approval.action && approval.action.kind === 'tag')
            ? 'refs/tags/' : 'refs/heads/'
        }{approval.action.name} · {approval.action.revision}</code></p>}
        {approval.action.type === 'createAnnotatedTag' && <pre>{approval.action.message}</pre>}
        {approval.action.type === 'pinBranch' && <p>
          {approval.action.pinned ? t('固定分支', 'Pin branch') : t('取消固定分支', 'Unpin branch')}{' '}
          <code>{approval.action.reference.name} · {approval.action.reference.revision}</code>
        </p>}
        {approval.action.type === 'trackBranch' && <>
          <p>{t('新本地分支', 'New local branch')} <code>refs/heads/{approval.action.name}</code></p>
          <p>{t('跟踪来源', 'Tracking source')} <code>{approval.action.upstream.name} · {approval.action.upstream.revision}</code></p>
        </>}
        {approval.action.type === 'fastForwardBranch' && <p>
          {t('将当前分支快进到', 'Fast-forward the current branch to')}{' '}
          <code>{approval.action.upstream.name} · {approval.action.upstream.revision}</code>
        </p>}
        {approval.action.type === 'configureRemote' && <p>
          {approval.action.edit.type === 'add' ? t('新增配置', 'Add configuration')
            : approval.action.edit.type === 'rename' ? t('重命名配置', 'Rename configuration')
              : t('删除配置', 'Remove configuration')}{' '}
          <code>{approval.action.edit.name}
            {approval.action.edit.type === 'rename' && ` → ${approval.action.edit.newName}`}
            {approval.action.edit.type === 'add' && ` · ${approval.action.edit.endpoint}`}
          </code>
        </p>}
        {approval.action.type === 'renameBranch' &&
          <p>{t('新引用', 'New reference')} <code>refs/heads/{approval.action.newName}</code></p>}
        {approval.action.type === 'setUpstream' && (approval.action.upstream
          ? <p>{t('新上游', 'New upstream')} <code>{approval.action.upstream.name} · {approval.action.upstream.revision}</code></p>
          : <p>{t('移除此分支的上游设置', 'Remove this branch’s upstream')}</p>)}
        {approval.action.type === 'gitSync' && <>
          <GitRemoteDetails state={approval.action.state} t={t}/>
          {approval.action.operation === 'fetch' && <p>{t('下载 Git 对象并更新所列本地跟踪引用。', 'Download Git objects and update the listed local tracking reference.')}</p>}
          {approval.action.operation === 'pullFastForward' && <p>{t('将当前分支、暂存区和下列工作文件快进到所列远端提交。', 'Fast-forward the current branch, index and listed working files to the remote commit.')}</p>}
          {approval.action.operation === 'pullMerge' && <p>{t(
            '将所列远端提交合并到当前分支。遇到冲突时可解决后继续，或中止合并。',
            'Merge the remote commit into the current branch. If conflicts occur, resolve them and continue, or abort the merge.',
          )}</p>}
          {approval.action.operation === 'pullRebase' && <p>{t('将共同祖先之后的本地提交重新应用到所列远端提交，重写本地提交 ID，已被包含的空变更可能跳过，并更新暂存区与下列工作文件。', 'Replay local commits after the common ancestor onto the remote commit, rewriting commit IDs, possibly dropping already-integrated empty changes, and updating the index and listed working files.')}</p>}
          {approval.action.operation === 'push' && <p>{t('将当前提交及其可达对象推送到所列远端分支，并允许更新对应的本地跟踪引用，仅允许快进。', 'Push the current commit and its reachable objects to the listed remote branch and allow its tracking ref to update, fast-forward only.')}</p>}
        </>}
        {approval.action.type === 'gitHistory' && <>
          <p>{approval.action.operation === 'cherryPick'
            ? t('将所选完整提交拣选到当前分支。', 'Cherry-pick the selected full commit onto the current branch.')
            : approval.action.operation === 'revertCommit'
              ? t('创建一个反转所选完整提交的新提交。', 'Create a new commit that reverts the selected full commit.')
              : t('将当前分支、暂存区和工作区重置到所选完整提交。', 'Reset the current branch, index, and worktree to the selected full commit.')}</p>
          <p>{t('目标提交', 'Target commit')} <code>{approval.action.target}</code></p>
          {approval.action.operation === 'resetHard' && <>
            <p className="warning">{t('硬重置会丢失下列受控工作区文件内容。此操作不可由 DevWorkbench 自动恢复。', 'Hard reset discards the contents of the controlled worktree files listed below. DevWorkbench will not restore this operation automatically.')}</p>
            <label><input type="checkbox" checked={hardResetConfirmed} onChange={event => setHardResetConfirmed(event.target.checked)}/>
              {t('我已核对丢失范围并明确确认硬重置', 'I reviewed the loss scope and explicitly confirm the hard reset')}</label>
          </>}
        </>}
        {approval.gitSequence && <>
          <p>{gitOperationTitle(approval.gitSequence.kind, t)} · <code>{approval.gitSequence.branch}</code></p>
          <p>{t('目标提交', 'Target commit')} <code>{approval.gitSequence.target || t('根提交', 'Root commit')}</code></p>
          {approval.action.type === 'startGitRebase' && <>
            <p>{t('范围基线', 'Range base')} <code>{approval.action.base || t('根提交', 'Root commit')}</code></p>
            <p className="warning">{t('变基会重写当前分支上的提交 ID。遇到冲突时会暂停，等待单独批准继续或中止。', 'Rebase rewrites commit IDs on the current branch. If it stops at conflicts, continuing or aborting requires a separate approval.')}</p>
          </>}
          {approval.action.type === 'finishGitOperation' && (approval.action.mode === 'abort'
            ? <p className="warning">{t('中止当前操作并丢弃下列文件中为此次操作暂存或编辑的内容。', 'Abort the current operation and discard its staged changes and worktree edits in the listed files.')}</p>
            : <p>{t('使用当前暂存结果继续。若后续提交再次冲突，操作会再次暂停。', 'Continue with the current staged resolution. A later conflict pauses the operation again.')}</p>)}
          <ol>{approval.gitSequence.commits.map((commit, index) => {
            const step = approval.action.type === 'startGitRebase' ? approval.action.steps?.[index] : undefined
            return <li key={commit.id + '/' + index}>
              {step && <strong>{rebaseStepLabels(t)[step.action]} · </strong>}
              <code>{commit.id}</code> {commit.message}
              {step?.message && <pre>{step.message}</pre>}
            </li>
          })}</ol>
        </>}
        {approval.svnWorkingCopy
          ? <SvnWorkingCopyReview plan={approval.svnWorkingCopy} reverse={approval.action.type === 'svnReverseRevision'} t={t}/>
          : approval.affectedPaths.length > 0 && <ul>{approval.affectedPaths.map(path => <li key={path}>{path}</li>)}</ul>}
        {approval.action.type === 'svnIgnore' && <>
          <p><code>./ · svn:ignore</code></p>
          {approval.action.value === null ? <p>{t('删除此属性', 'Remove this property')}</p> : <pre>{approval.action.value}</pre>}
        </>}
        {approval.action.type === 'svnChangelist' && <p>{
          approval.action.name ?? t('从当前变更列表移出', 'Remove from current changelist')
        }</p>}
        {approval.action.type === 'svnUpdate' && <p>{t('目标修订', 'Target revision')} <code>r{approval.action.target}</code></p>}
        {approval.action.type === 'svnReverseFile' && <>
          <p><code>r{approval.action.change} · {approval.action.path}</code></p>
          <p>{t('反向差异将写到这个工作文件，提交需另行确认。', 'Apply the reverse diff to this working file. Committing it requires a separate confirmation.')}</p>
        </>}
        {approval.action.type === 'svnCleanup' && <p>{t('清理当前工作副本的管理锁，保留未跟踪和忽略的文件。', 'Clear administrative locks in this working copy and keep unversioned and ignored files.')}</p>}
        {approval.action.type === 'svnLock' && <p>{t('文件工作修订', 'Working file revision')} <code>r{approval.action.workingRevision}</code></p>}
        {(approval.action.type === 'commit' || approval.action.type === 'amend') && <pre>{approval.action.message}</pre>}
        {approval.patch && <pre className="approved-patch">{approval.patch}</pre>}
      </div>
      <div className="dialog-actions"><button onClick={() => setApproval(null)}>{t('取消', 'Cancel')}</button>
        <button className="primary" disabled={busy || (approval.action.type === 'gitHistory' && approval.action.operation === 'resetHard' && !hardResetConfirmed)} onClick={() => void execute()}>{t('确认执行', 'Confirm operation')}</button></div>
    </Dialog>}
    {modal === 'repositories' && <Dialog title={t('快速切换仓库', 'Switch repository')} onClose={close} closeLabel={cancelLabel}>
      <RepositoryChooser repositories={workspace.repositories} current={repoId} t={t}
        onChoose={item => { chooseRepository(item); close() }}/>
    </Dialog>}
    {modal === 'updates' && <Dialog title={t('应用更新', 'Application updates')} onClose={close} closeLabel={cancelLabel}>
      <UpdatePanel t={t} onError={report}/>
    </Dialog>}
    {modal === 'ai' && workspace.current &&
      <Dialog title={t('AI 审查与报告', 'AI review and reports')} onClose={close} closeLabel={cancelLabel}>
        <AiPanel key={workspace.current.id} t={t} onError={report} onExport={(workspaceId, id) => void openPicker(null, { type: 'aiResult', workspaceId, id })} workspaceId={workspace.current.id} repositoryId={repo?.id}
          repositories={workspace.repositories}
          comparison={!reviewFolder && repo && source?.type === 'compare' ? { ...source, type: 'historicalReview', repositoryId: repo.id } : undefined}
          reviewPaths={reviewFolder ? (reviewFolder.staged ? staged : working)
            .filter(change => change.path.startsWith(reviewFolder.path + '/'))
            .map(change => ({ path: change.path, staged: reviewFolder.staged })) : [
            ...selection.map(path => ({ path, staged: false })),
            ...indexSelection.map(path => ({ path, staged: true })),
          ]}/>
      </Dialog>}
    {error && <Dialog title={t('操作失败', 'Operation failed')} onClose={() => setError('')} closeLabel={cancelLabel}>
      <p className="error-text" role="alert">{error}</p>
      <div className="dialog-actions"><button className="primary" onClick={() => setError('')}>{t('确定', 'OK')}</button></div>
    </Dialog>}
  </div>
}
