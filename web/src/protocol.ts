import { invoke } from '@tauri-apps/api/core'

export type Kind = 'git' | 'svn'
export type DesktopTool = 'fileManager' | 'terminal'
export type Availability = 'available' | 'missing' | 'replaced' | 'inaccessible'
export interface Workspace { id: string; path: string; availability: Availability; depth: number }
export interface Repository { id: string; kind: Kind; name: string; path: string }
export interface WorkspaceState {
  current: Workspace | null
  repositories: Repository[]
  recent: Workspace[]
  scanLimited: boolean
}
export interface Preferences {
  theme: 'dark' | 'light' | 'system'
  language: 'zh-CN' | 'en-US'
}
export interface PickerPage {
  id: string
  location: string | null
  entries: { id: string; label: string }[]
  hasParent: boolean
  truncated: boolean
}
type Navigation = { action: 'start' } | { action: 'parent'; pageId: string }
  | { action: 'enter'; pageId: string; id: string }

export type GitCreation = { type: 'init' } | {
  type: 'clone'; name: string; source: { type: 'https'; url: string } | { type: 'local'; id: string }
} | { type: 'svnCheckout'; name: string; url: string; login: SvnLogin | null; remember: boolean }
  | { type: 'worktree'; repositoryId: string; reference: BranchReference }
type SvnLogin = { username: string; password: string }
export interface GitCloneSourceChoice { id: string; path: string }
export interface GitCreationReview {
  id: string
  operation: 'init' | 'clone' | 'svnCheckout' | 'worktree'
  destination: string
  source: { type: 'https'; url: string } | { type: 'local'; path: string }
    | { type: 'svn'; url: string; revision: string; authenticated: boolean; remember: boolean }
    | { type: 'worktree'; path: string; reference: string; revision: string; detached: boolean } | null
  expiresInSeconds: number
}

export interface Change {
  path: string
  index: string
  worktree: string
  untracked: boolean
  conflicted: boolean
  changelist?: string
}
export type GitOperationKind = 'rebase' | 'merge' | 'cherryPick' | 'revert'
export interface GitOperationState { kind: GitOperationKind; snapshot: string; canContinue: boolean }
export interface ChangeSet {
  changes: Change[]; version: string; branch: string
  gitOperation?: GitOperationState; gitOperationError?: string
}
export interface HistoryItem {
  id: string; author: string; date: string; message: string; revision_lookup: boolean
  parents?: string[]; references?: string[]; stash?: GitStash
}
export interface GitHistorySearch { field: 'message' | 'author'; text: string }
export interface RevisionDetails { parents: string[]; files: { path: string; action: string }[] }
export type RefKind = 'branch' | 'tag'
export interface BranchReference { name: string; revision: string }
export interface GitReference extends BranchReference {
  upstream: string
  upstream_distance: { status: 'known'; ahead: number; behind: number } | { status: 'gone' | 'unknown' } | null
  symbolic: boolean
  pinned: boolean
  hidden: boolean
  annotated: boolean
}
export interface GitRemoteConfiguration {
  configuration: string
  remotes: { name: string; endpoint: string | null }[]
}
export type RemoteConfigEdit = { type: 'add'; name: string; endpoint: string }
  | { type: 'rename'; name: string; newName: string }
  | { type: 'remove'; name: string }
export type GitSyncOperation = 'fetch' | 'pullFastForward' | 'pullMerge' | 'pullRebase' | 'push'
export type GitHistoryOperation = 'cherryPick' | 'revertCommit' | 'resetSoft' | 'resetMixed' | 'resetHard'
export interface GitRemoteStatus {
  branch: string; head: string; remote: string; endpoint: string; remoteRef: string
  trackingRef: string; trackingHead: string | null; remoteHead: string; mergeBase: string | null; configuration: string
  relationship: 'unfetched' | 'equal' | 'behind' | 'ahead' | 'diverged' | 'unrelated'
}
export interface GitTreeListing { entries: { name: string; kind: 'directory' | 'file' | 'link' | 'submodule' }[]; truncated: boolean }
export interface SvnPathInfo {
  revision: string; relativeUrl: string; kind: string; hasLock: boolean
  properties: { name: string; value: string; encoding: string | null }[]
}
export interface SvnRemotePath { repositoryKey: string; revision: string; path: string }
export interface SvnChangelist { name: string; paths: string[] }
export interface SvnRemoteStatus {
  revision: string
  changes: { path: string; item: string; properties: string; localChange: boolean }[]
}
export interface SvnAccountStatus { origin: string | null; configured: boolean }
export interface SvnListing {
  location: SvnRemotePath
  url: string
  entries: { kind: 'dir' | 'file'; name: string; size: number | null }[]
  truncated: boolean
}
export type DiffSource = { type: 'index' | 'worktree'; path: string }
  | { type: 'compare'; base: string; target: string; path?: string }
export interface Diff { text: string; encoding: string; sha256?: string }
export type ExportSource = { type: 'patch'; repositoryId: string; source: DiffSource; sha256: string }
  | { type: 'aiResult'; workspaceId: string; id: string }
  | { type: 'svnFile'; repositoryId: string; location: SvnRemotePath; sha256: string }
  | { type: 'gitFile'; repositoryId: string; revision: string; path: string; sha256: string }
export type TextEncoding = 'auto' | 'utf8' | 'utf16Le' | 'utf16Be' | 'utf32Le' | 'utf32Be' | 'gb18030'
type DocumentSection = { kind: 'paragraphs'; name: string; paragraphs: string[] }
  | { kind: 'table'; name: string; columns: number; rows: { number: number; cells: string[] }[] }
export type FileContent = { kind: 'text'; text: string; encoding: string }
  | { kind: 'binary'; hex: string; truncated: boolean }
  | { kind: 'image'; png: string; width: number; height: number }
  | { kind: 'archive'; entries: { name: string; bytes: number; packed: number | null; crc: string | null; sha256: string | null }[]
      truncated: boolean; document?: { sections: DocumentSection[]; truncated: boolean } }
  | { kind: 'pdf' }
export interface FileSide { bytes: number; sha256: string; content: FileContent }
export interface FilePreview { sides: [FileSide | null, FileSide | null] }
export type ConflictSide = 'base' | 'ours' | 'theirs'
type ConflictTextFormat = { encoding: string; lineEnding: string }
type ConflictResolution = { type: 'edit'; text: string } | { type: 'delete'; side: Exclude<ConflictSide, 'base'> }
interface GitConflictEditor {
  snapshot: string; workingSha256: string | null
  editable: { text: string; format: ConflictTextFormat } | null
  deletedSide: Exclude<ConflictSide, 'base'> | null
}
export interface StashTarget { entry: number; revision: string; subject: string; snapshot: string }
export interface GitStash extends StashTarget { base: string }
export interface GitWorktree {
  path: string; branch: string | null; revision: string | null; lock: string | null; main: boolean
}
export interface RestoreHistoricalFileAction {
  type: 'restoreHistoricalFile'; path: string; source: string; sha256: string
}
export type WriteAction = { type: 'stage' | 'unstage' | 'restoreWorktree' | 'stopTracking' | 'add' | 'revert' | 'resolve'; paths: string[] }
  | { type: 'gitIgnore'; paths: string[]; local: boolean }
  | RestoreHistoricalFileAction
  | { type: 'chooseConflictSide'; path: string; side: Exclude<ConflictSide, 'base'>; object: string }
  | { type: 'resolveGitConflict'; path: string; snapshot: string; resolution: ConflictResolution }
  | { type: 'stashSelected'; paths: string[]; message: string }
  | { type: 'stashAll'; message: string; includeUntracked: boolean }
  | { type: 'applyStash' | 'popStash'; stash: StashTarget; restoreIndex: boolean }
  | { type: 'dropStash'; stash: StashTarget }
  | { type: 'renameStash'; stash: StashTarget; message: string }
  | { type: 'commit' | 'amend'; paths: string[]; message: string }
  | { type: 'gitHistory'; operation: GitHistoryOperation; target: string; head: string; branch: string; paths: string[]; hardConfirmed: boolean }
  | { type: 'startGitRebase'; base: string; onto: string; head: string; branch: string; steps?: GitRebaseStep[] }
  | { type: 'finishGitOperation'; mode: 'continue' | 'abort'; snapshot: string }
  | { type: 'stageHunks' | 'unstageHunks'; paths: string[]; hunks: number[] }
  | { type: 'restoreHunks'; paths: string[]; hunks: number[]; sha256: string }
  | { type: 'editLines'; operation: 'stage' | 'unstage' | 'restore'; paths: string[]; lines: number[]; sha256: string }
  | { type: 'createReference' | 'deleteReference'; kind: RefKind; name: string; revision: string }
  | { type: 'createAnnotatedTag'; name: string; revision: string; message: string }
  | { type: 'pinBranch'; reference: BranchReference; pinned: boolean }
  | { type: 'switchBranch' | 'createBranchAndSwitch'; name: string; revision: string }
  | { type: 'trackBranch'; name: string; upstream: BranchReference }
  | { type: 'fastForwardBranch'; upstream: BranchReference }
  | { type: 'configureRemote'; edit: RemoteConfigEdit; configuration: string }
  | { type: 'renameBranch'; name: string; newName: string; revision: string }
  | { type: 'setUpstream'; name: string; revision: string; upstream: { name: string; revision: string } | null }
  | { type: 'gitSync'; operation: GitSyncOperation; state: GitRemoteStatus }
  | { type: 'svnIgnore'; value: string | null }
  | { type: 'svnChangelist'; paths: string[]; name: string | null }
  | { type: 'svnUpdate'; paths: string[]; target: string }
  | { type: 'svnUpdateWorkingCopy'; target: string }
  | { type: 'svnSwitch'; location: SvnRemotePath }
  | { type: 'svnReverseFile'; path: string; change: string }
  | { type: 'svnReverseRevision'; change: string }
  | { type: 'svnCleanup' }
  | { type: 'svnLock'; paths: string[]; workingRevision: string; unlock: boolean }
export interface WriteApproval {
  id: string; repositoryId: string; repository: string; action: WriteAction; version: string; branch: string; patch: string | null; affectedPaths: string[]
  restoreMode?: 'rewriteExisting' | 'recreateTracked' | 'createUntracked'
  conflict?: { workingSha256: string; format: ConflictTextFormat | null }
  gitSequence?: { kind: GitOperationKind; branch: string; target: string; commits: HistoryItem[] }
  svnWorkingCopy?: SvnWorkingCopyPlan
}
export interface GitRebaseStep {
  commit: string
  action: 'pick' | 'reword' | 'edit' | 'squash' | 'fixup' | 'drop'
  message: string | null
}
export interface SvnWorkingCopyPlan {
  currentUrl: string
  currentRevision: string
  targetUrl: string
  targetRevision: string
  changes: { path: string; kind: 'dir' | 'file'; operation: 'added' | 'deleted' | 'modified'; properties: boolean }[]
}
export interface Operation { time: number; kind: Kind; action: string; succeeded: boolean }
export interface Capture {
  id: string
  workspaceId: string
  repositoryId: string
  base: string
  target: string
  path?: string
}
export interface Task {
  id: string
  state: string
  progress: number
  finished?: number
  evidenceId?: string
  resultUnknown: boolean
  message?: string
}
export interface TaskPage { tasks: Task[]; next: string | null }
export interface SnapshotInfo { definition: Capture; length: number; sha256: string }
export interface Evidence extends SnapshotInfo { body: string }
export interface AiSettings {
  name: string
  endpoint: string
  protocol: 'chatCompletions' | 'responses' | 'messages' | 'geminiGenerateContent'
  model: string
  contextTokens: number
  outputTokens: number
  budget: {
    maxInputTokens: number | null
    maxTotalTokens: number | null
    maxBatches: number
    maxRequestBytes: number
    reasoningEffort: 'minimal' | 'low' | 'medium' | 'high' | null
    chatLegacyMaxTokens: boolean
  }
}
export interface AiProfile { id: string; value: AiSettings; hasToken: boolean }
export interface AiConfiguration { activeId: string | null; profiles: AiProfile[] }
export interface ReviewPath { path: string; staged: boolean }
export interface ReviewCommit { revision: string; parent?: string }
export type AiScope = { type: 'review'; repositoryId: string; paths: ReviewPath[] }
  | { type: 'historicalReview'; repositoryId: string; base: string; target: string; path?: string }
  | { type: 'commitReview'; repositoryId: string; commits: ReviewCommit[] }
  | { type: 'report'; projects: { repositoryId: string; base: string; target: string }[] }
  | { type: 'evidenceReport'; ids: string[] }
export interface AiApproval {
  id: string; endpoint: string; profileName: string; protocol: AiSettings['protocol']; model: string
  batches: number; estimatedTokens: number; reservedOutputTokens: number; estimatedRemainingTotalTokens: number
  bytes: number; completedBatches: number; scope: string[]; payloads: string[]
}
export interface AiFinding {
  severity: 'critical' | 'high' | 'medium' | 'low' | 'info'
  title: string; path: string; line: number | null; explanation: string; suggestion: string
}
export interface AiOutput {
  legacyParts: string[]
  structured: { type: 'review'; findings: AiFinding[] } |
    { type: 'report'; scope: string[]; modules: { name: string; changes: string[] }[]; qa: string[] } | null
}
export interface AiResult {
  id: string; report: boolean; model: string; completedBatches: number; batches: number
  incomplete: boolean; paused: boolean; error: string | null; output: AiOutput
}
export type UpdateChannel = 'release' | 'preview'
export interface UpdateSettings {
  channel: UpdateChannel
  platform: string | null
  blocked: 'missingPublicKey' | 'unsupportedInstallation' | null
}
export interface UpdateOffer { id: string; version: string; platform: string; notes: string | null }
export type ImportMode = 'profile' | 'aiCredentials' | 'svnCredentials' | 'workspaceDocuments' | 'gitReferences' | 'gitSsh' | 'hostConnection'
export interface ArchivedItem {
  kind: 'document' | 'task' | 'snapshot' | 'evidence'
  item: string; bytes: number; sha256: string
}
export interface ArchivedReport { text: string; truncated: boolean }
export interface ImportSummary {
  workspaces: number; skippedWorkspaces: number; preferences: boolean; channel: boolean; window: boolean
  ai: boolean; svn: boolean; documents: number; tasks: number; snapshots: number; evidence: number
  skippedArtifacts: number; unboundSnapshots: number
  gitPins: number; gitHidden: number; gitFolders: number
  skippedGitPins: number; skippedGitHidden: number; skippedGitFolders: number
}

// Serialize preference snapshots across rapid clicks and dialog remounts, even after a failed write.
let folderWrites = Promise.resolve()

export const api = {
  state: () => invoke<WorkspaceState>('workspace_state'),
  browse: (navigation: Navigation) => invoke<PickerPage>('browse_directory', { navigation }),
  selectDirectory: (pageId: string) => invoke<WorkspaceState>('select_directory', { pageId }),
  selectGitCloneSource: (pageId: string) => invoke<GitCloneSourceChoice>('select_git_clone_source', { pageId }),
  prepareGitCreation: (pageId: string, action: GitCreation) =>
    invoke<GitCreationReview>('prepare_git_creation', { pageId, action }),
  testSvnCheckout: (url: string, login: SvnLogin | null) =>
    invoke<{ url: string; revision: string }>('test_svn_checkout', { url, login }),
  gitRebaseCommits: (id: string, base: string, head: string, branch: string) =>
    invoke<HistoryItem[]>('git_rebase_commits', { id, base, head, branch }),
  executeGitCreation: (approvalId: string) =>
    invoke<{ workspace: WorkspaceState; accountSaveFailed: boolean; createdWorktree: string | null }>(
      'execute_git_creation', { approvalId }),
  importLegacy: async (pageId: string, mode: ImportMode, repositoryId?: string, workspaceId?: string) => {
    // A folder snapshot queued before closing the references dialog takes precedence over import.
    if (mode === 'gitReferences') await folderWrites
    return invoke<ImportSummary>('import_legacy', { pageId, mode, repositoryId, workspaceId })
  },
  legacyArchive: (workspaceId: string, offset: number) =>
    invoke<ArchivedItem[]>('legacy_archive', { workspaceId, offset }),
  legacyReport: (workspaceId: string, item: string, sha256: string) =>
    invoke<ArchivedReport>('legacy_report', { workspaceId, item, sha256 }),
  legacyExclusions: (workspaceId: string, scope: 'review' | 'report') =>
    invoke<string[]>('legacy_exclusions', { workspaceId, scope }),
  saveExport: (pageId: string, name: string, source: ExportSource) => invoke<void>('save_export', { pageId, name, source }),
  reopen: (id: string) => invoke<WorkspaceState>('reopen_workspace', { id }),
  refresh: () => invoke<WorkspaceState>('refresh_workspace'),
  setDepth: (workspaceId: string, depth: number) =>
    invoke<WorkspaceState>('set_scan_depth', { workspaceId, depth }),
  preferences: () => invoke<Preferences>('preferences'),
  savePreferences: (value: Preferences) => invoke<void>('save_preferences', { value }),
  log: () => invoke<Operation[]>('operation_log'),
  status: (id: string) => invoke<ChangeSet>('repository_status', { id }),
  ignoredPaths: (id: string) => invoke<{ paths: string[]; truncated: boolean }>('repository_ignored_paths', { id }),
  gitExternalDiff: (id: string, source: Extract<DiffSource, { type: 'index' | 'worktree' }>, paths: string[]) =>
    invoke<void>('git_external_diff', { id, source, paths }),
  launchTool: (id: string, tool: DesktopTool) => invoke<void>('launch_repository_tool', { id, tool }),
  gitReferences: (id: string) => invoke<GitReference[]>('git_references', { id }),
  setGitBranchHidden: (id: string, branch: BranchReference, hidden: boolean) =>
    invoke<void>('set_git_branch_hidden', { id, branch, hidden }),
  gitReferenceFolders: (id: string) => folderWrites.then(() => invoke<string[]>('git_reference_folders', { id })),
  saveGitReferenceFolders: (id: string, folders: string[]) => {
    const saved = folderWrites.then(() => invoke<void>('save_git_reference_folders', { id, folders }))
    folderWrites = saved.catch(() => {})
    return saved
  },
  gitRemoteConfiguration: (id: string) => invoke<GitRemoteConfiguration>('git_remote_configuration', { id }),
  gitRemoteStatus: (id: string) => invoke<GitRemoteStatus>('git_remote_status', { id }),
  gitStashes: (id: string) => invoke<GitStash[]>('git_stashes', { id }),
  gitWorktrees: (id: string) => invoke<GitWorktree[]>('git_worktrees', { id }),
  gitHeadLog: (id: string) => invoke<{ revision: string; selector: string; action: string }[]>('git_head_log', { id }),
  gitConflictPreview: (id: string, path: string, side: ConflictSide) =>
    invoke<{ object: string; file: FileSide } | null>('git_conflict_preview', { id, path, side }),
  gitConflictEditor: (id: string, path: string) => invoke<GitConflictEditor>('git_conflict_editor', { id, path }),
  gitTree: (id: string, revision: string, directory: string) => invoke<GitTreeListing>('git_tree', { id, revision, directory }),
  gitTreePreview: (id: string, revision: string, path: string) => invoke<FileSide>('git_tree_preview', { id, revision, path }),
  gitFileBlame: (id: string, revision: string, path: string) =>
    invoke<Diff>('git_file_blame', { id, revision, path }),
  svnPathInfo: (id: string, path: string) => invoke<SvnPathInfo>('svn_path_info', { id, path }),
  svnChangelists: (id: string) => invoke<SvnChangelist[]>('svn_changelists', { id }),
  svnRemoteStatus: (id: string) => invoke<SvnRemoteStatus>('svn_remote_status', { id }),
  svnAccount: (repositoryId?: string) => invoke<SvnAccountStatus>('svn_account', { repositoryId }),
  saveSvnAccount: (repositoryId: string | undefined, endpoint: string | undefined, login: { username: string; password: string } | null) =>
    invoke<void>('save_svn_account', { repositoryId, endpoint, login }),
  svnList: (id: string, location?: SvnRemotePath) => invoke<SvnListing>('svn_list', { id, location }),
  svnFilePreview: (id: string, location: SvnRemotePath, encoding: TextEncoding) =>
    invoke<FilePreview>('svn_file_preview', { id, location, encoding }),
  history: (id: string, offset: number, path?: string, branches?: BranchReference[], search?: GitHistorySearch, stash?: StashTarget) =>
    invoke<HistoryItem[]>('repository_history', { id, offset, path, search, stash,
      ...(branches?.length === 1 ? { branch: branches[0] } : { branches }) }),
  revisionDetails: (id: string, revision: string, parent?: string) =>
    invoke<RevisionDetails>('revision_details', { id, revision, parent }),
  diff: (id: string, source: DiffSource, encoding?: TextEncoding, sha256?: string) =>
    invoke<Diff>('repository_diff', { id, source, encoding, sha256 }),
  openPreviewPdf: (id: string, source: DiffSource, version: 'left' | 'right', sha256: string) =>
    invoke<void>('open_preview_pdf', { id, source, version, sha256 }),
  readPreviewPdf: (id: string, source: DiffSource, version: 'left' | 'right', sha256: string) =>
    invoke<ArrayBuffer | number[]>('read_preview_pdf', { id, source, version, sha256 }),
  preview: (id: string, source: DiffSource, encoding: TextEncoding) =>
    invoke<FilePreview>('repository_preview', { id, source, encoding }),
  prepareWrite: async (id: string, action: WriteAction) => {
    const review = await invoke<WriteApproval>('prepare_write', { id, action })
    if (action.type === 'restoreHistoricalFile' || review.action.type === 'restoreHistoricalFile') {
      const returned = review.action
      const mode = review.restoreMode
      if (action.type !== 'restoreHistoricalFile' || returned.type !== 'restoreHistoricalFile' || review.repositoryId !== id
        || returned.path !== action.path || returned.source !== action.source || returned.sha256 !== action.sha256
        || (mode !== 'rewriteExisting' && mode !== 'recreateTracked' && mode !== 'createUntracked')) {
        throw new Error('Invalid historical restore confirmation')
      }
    }
    return review
  },
  executeWrite: (approvalId: string, repositoryId: string) => invoke<void>('execute_write', { approvalId, repositoryId }),
  submitCapture: (input: Capture) => invoke<Task>('submit_capture', { input }),
  tasks: (workspaceId: string, before?: string) => invoke<TaskPage>('list_tasks', { workspaceId, before }),
  cancelCapture: (workspaceId: string, id: string) => invoke<void>('cancel_capture', { workspaceId, id }),
  evidence: (workspaceId: string, id: string) => invoke<Evidence>('read_evidence', { workspaceId, id }),
  captureSnapshot: (workspaceId: string, id: string) => invoke<SnapshotInfo>('read_capture_snapshot', { workspaceId, id }),
  aiConfiguration: () => invoke<AiConfiguration>('ai_configuration'),
  saveAiConfiguration: (id: string | null, value: AiSettings, token: string | null) =>
    invoke<void>('save_ai_configuration', { id, value, token }),
  changeAiProfile: (id: string, remove: boolean) => invoke<void>('change_ai_profile', { id, remove }),
  listAiModels: (id: string) => invoke<string[]>('list_ai_models', { id }),
  prepareAi: (workspaceId: string, scope: AiScope, excludes: string[]) =>
    invoke<AiApproval>('prepare_ai', { workspaceId, scope, excludes }),
  executeAi: (id: string) => invoke<AiResult>('execute_ai', { id }),
  pauseAi: (id: string) => invoke<boolean>('pause_ai', { id }),
  cancelAi: (id: string, discard = false) => invoke<boolean>('cancel_ai', { id, discard }),
  aiHistory: (workspaceId: string) => invoke<AiResult[]>('ai_history', { workspaceId }),
  readAiResult: (workspaceId: string, id: string) => invoke<AiOutput>('read_ai_result', { workspaceId, id }),
  updateSettings: () => invoke<UpdateSettings>('update_settings'),
  saveUpdateChannel: (channel: UpdateChannel) => invoke<UpdateSettings>('save_update_channel', { channel }),
  checkUpdate: () => invoke<UpdateOffer | null>('check_update'),
  installUpdate: (id: string) => invoke<void>('install_update', { id }),
}
