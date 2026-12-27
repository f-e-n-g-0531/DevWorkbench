import { invoke } from '@tauri-apps/api/core'

export type Kind = 'git' | 'svn'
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

export interface Change {
  path: string
  index: string
  worktree: string
  untracked: boolean
  conflicted: boolean
}
export interface ChangeSet { changes: Change[]; version: string; branch: string }
export interface HistoryItem { id: string; author: string; date: string; message: string }
export type DiffSource = { type: 'index' | 'worktree'; path: string }
  | { type: 'compare'; base: string; target: string; path?: string }
export interface Diff { text: string; encoding: string }
export type WriteAction = { type: 'stage' | 'unstage' | 'add' | 'revert'; paths: string[] }
  | { type: 'commit'; paths: string[]; message: string }
export interface WriteApproval { id: string; repository: string; action: WriteAction; version: string }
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
  evidenceId?: string
  resultUnknown: boolean
  message?: string
}
export interface Evidence { definition: Capture; length: number; sha256: string; body: string }

export const api = {
  state: () => invoke<WorkspaceState>('workspace_state'),
  browse: (navigation: Navigation) => invoke<PickerPage>('browse_directory', { navigation }),
  selectDirectory: (pageId: string) => invoke<WorkspaceState>('select_directory', { pageId }),
  reopen: (id: string) => invoke<WorkspaceState>('reopen_workspace', { id }),
  refresh: () => invoke<WorkspaceState>('refresh_workspace'),
  setDepth: (workspaceId: string, depth: number) =>
    invoke<WorkspaceState>('set_scan_depth', { workspaceId, depth }),
  preferences: () => invoke<Preferences>('preferences'),
  savePreferences: (value: Preferences) => invoke<void>('save_preferences', { value }),
  log: () => invoke<Operation[]>('operation_log'),
  status: (id: string) => invoke<ChangeSet>('repository_status', { id }),
  history: (id: string, offset: number) => invoke<HistoryItem[]>('repository_history', { id, offset }),
  diff: (id: string, source: DiffSource) => invoke<Diff>('repository_diff', { id, source }),
  prepareWrite: (id: string, action: WriteAction) =>
    invoke<WriteApproval>('prepare_write', { id, action }),
  executeWrite: (approvalId: string) => invoke<void>('execute_write', { approvalId }),
  submitCapture: (input: Capture) => invoke<Task>('submit_capture', { input }),
  tasks: (workspaceId: string) => invoke<Task[]>('list_tasks', { workspaceId }),
  cancelCapture: (workspaceId: string, id: string) => invoke<void>('cancel_capture', { workspaceId, id }),
  evidence: (workspaceId: string, id: string) => invoke<Evidence>('read_evidence', { workspaceId, id }),
}
