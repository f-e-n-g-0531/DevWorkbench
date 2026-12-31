/// <reference types="vite/client" />
import { expect, it, vi } from 'vitest'
import { api, type GitCreation, type GitCreationReview, type RestoreHistoricalFileAction, type SvnRemotePath, type WriteAction } from './protocol'
import protocol from './protocol.ts?raw'
import manifest from '../../src-tauri/build.rs?raw'
import handlers from '../../src-tauri/src/lib.rs?raw'
import capability from '../../src-tauri/capabilities/main.json?raw'

const { invoke } = vi.hoisted(() => ({ invoke: vi.fn() }))
vi.mock('@tauri-apps/api/core', () => ({ invoke }))

it('keeps the typed IPC, Rust handlers and local main window grants in sync', () => {
  const commands = Array.from(protocol.matchAll(/\binvoke(?:<[^\n]*?>)?\(\s*'([a-z_0-9]+)'/g), match => match[1]).sort()
  const registered = handlers.split('tauri::generate_handler![')[1].split(']')[0]
    .split(',').map(name => name.trim().split('::').at(-1)).filter(Boolean).sort()
  const declared = Array.from(manifest.matchAll(/^\s*"([a-z_0-9]+)",/gm), match => match[1]).sort()
  const grants = JSON.parse(capability)
  expect(commands).toContain('workspace_state')
  expect(registered).toEqual(commands)
  expect(declared).toEqual(commands)
  expect(grants.windows).toEqual(['main'])
  expect(grants.remote).toBeUndefined()
  expect(grants.permissions.sort()).toEqual(commands.map(name => 'allow-' + name.replaceAll('_', '-')).sort())
})

it('imports Git preferences for the selected repository only after pending folder saves', async () => {
  let finish!: () => void
  const blocked = new Promise<void>(resolve => { finish = resolve })
  invoke.mockClear().mockReturnValueOnce(blocked).mockResolvedValueOnce({ gitHidden: 2 })
  const saved = api.saveGitReferenceFolders('repo', [])
  const imported = api.importLegacy('directory-token', 'gitReferences', 'repo')
  await Promise.resolve()
  expect(invoke.mock.calls).toEqual([['save_git_reference_folders', { id: 'repo', folders: [] }]])
  finish()
  await saved
  await expect(imported).resolves.toEqual({ gitHidden: 2 })
  expect(JSON.parse(JSON.stringify(invoke.mock.calls.slice(1)))).toStrictEqual([
    ['import_legacy', { pageId: 'directory-token', mode: 'gitReferences', repositoryId: 'repo' }],
  ])
})

it('binds a visibility change to one repository and the displayed branch tip', async () => {
  const branch = { name: 'refs/remotes/Origin/Topic', revision: 'c'.repeat(40) }
  invoke.mockClear()
  await api.setGitBranchHidden('repo', branch, true)
  await api.setGitBranchHidden('repo', branch, false)
  expect(invoke.mock.calls).toEqual([
    ['set_git_branch_hidden', { id: 'repo', branch, hidden: true }],
    ['set_git_branch_hidden', { id: 'repo', branch, hidden: false }],
  ])
})

it('keeps plain, single and combined history requests distinct on every page', async () => {
  const local = { name: 'refs/heads/topic', revision: 'a'.repeat(40) }
  const remote = { name: 'refs/remotes/origin/topic', revision: 'b'.repeat(40) }
  const path = 'literal[1].txt'
  invoke.mockClear()
  await api.history('repo', 0)
  await api.history('repo', 0, path, [remote])
  await api.history('repo', 100, path, [local, remote])
  await api.history('repo', 0, path, [])
  const message = { field: 'message', text: '--all [ticket].*' } as const
  const author = { field: 'author', text: 'fixture@' } as const
  await api.history('repo', 0, path, [local], message)
  await api.history('repo', 100, path, [local, remote], author)
  expect(JSON.parse(JSON.stringify(invoke.mock.calls))).toStrictEqual([
    ['repository_history', { id: 'repo', offset: 0 }],
    ['repository_history', { id: 'repo', offset: 0, path, branch: remote }],
    ['repository_history', { id: 'repo', offset: 100, path, branches: [local, remote] }],
    ['repository_history', { id: 'repo', offset: 0, path, branches: [] }],
    ['repository_history', { id: 'repo', offset: 0, path, branch: local, search: message }],
    ['repository_history', { id: 'repo', offset: 100, path, branches: [local, remote], search: author }],
  ])
})

it('orders rapid reference folder writes and waits for them when reopening after a failure', async () => {
  const folders = ['refs/heads/', 'refs/heads/feature/']
  let rejectFirst!: (error: Error) => void
  const blocked = new Promise<void>((_, reject) => { rejectFirst = reject })
  invoke.mockClear().mockReturnValueOnce(blocked).mockResolvedValueOnce(undefined).mockResolvedValueOnce(folders)
  const first = api.saveGitReferenceFolders('repo', folders.slice(0, 1))
  const second = api.saveGitReferenceFolders('repo', folders)
  const reopened = api.gitReferenceFolders('repo')
  await Promise.resolve()
  expect(invoke.mock.calls).toEqual([['save_git_reference_folders', { id: 'repo', folders: ['refs/heads/'] }]])
  rejectFirst(new Error('write failed'))
  await expect(first).rejects.toThrow('write failed')
  await second
  await expect(reopened).resolves.toEqual(folders)
  expect(invoke.mock.calls.slice(1)).toEqual([
    ['save_git_reference_folders', { id: 'repo', folders }], ['git_reference_folders', { id: 'repo' }],
  ])
})

it('reads local SVN changelists using only the selected working copy ID', async () => {
  const lists = [{ name: 'review', paths: ['src/clean.txt', 'modified.txt'] }]
  invoke.mockResolvedValueOnce(lists)
  expect(await api.svnChangelists('svn-copy')).toEqual(lists)
  expect(invoke).toHaveBeenLastCalledWith('svn_changelists', { id: 'svn-copy' })
})

it('sends distinct SVN working-copy actions and executes only the returned approval in its repository', async () => {
  const location: SvnRemotePath = { repositoryKey: 'browser-scope', path: 'branches/review @%', revision: '17' }
  const actions: WriteAction[] = [
    { type: 'svnUpdateWorkingCopy', target: '17' },
    { type: 'svnSwitch', location },
  ]
  for (const action of actions) {
    const approval = { id: 'one-time-ticket', repositoryId: 'svn-copy', action }
    invoke.mockResolvedValueOnce(approval)
    expect(await api.prepareWrite('svn-copy', action)).toEqual(approval)
    expect(invoke).toHaveBeenLastCalledWith('prepare_write', { id: 'svn-copy', action })
    await api.executeWrite(approval.id, approval.repositoryId)
    expect(invoke).toHaveBeenLastCalledWith('execute_write', {
      approvalId: 'one-time-ticket', repositoryId: 'svn-copy',
    })
  }
})

it('keeps deleted historical-file restoration typed and bound to the reviewed repository', async () => {
  const action: RestoreHistoricalFileAction = {
    type: 'restoreHistoricalFile', path: 'src/removed.bin', source: 'a'.repeat(40), sha256: 'b'.repeat(64),
  }
  const approval = {
    id: 'one-use-review', repositoryId: 'git-repository', action, restoreMode: 'createUntracked' as const,
  }
  invoke.mockResolvedValueOnce(approval)
  expect(await api.prepareWrite(approval.repositoryId, action)).toEqual(approval)
  expect(invoke).toHaveBeenLastCalledWith('prepare_write', { id: approval.repositoryId, action })
  await api.executeWrite(approval.id, approval.repositoryId)
  expect(invoke).toHaveBeenLastCalledWith('execute_write', {
    approvalId: approval.id, repositoryId: approval.repositoryId,
  })
})

it('rejects a missing, unknown or mismatched historical restore review', async () => {
  const action: RestoreHistoricalFileAction = {
    type: 'restoreHistoricalFile', path: 'file.txt', source: 'a'.repeat(40), sha256: 'b'.repeat(64),
  }
  const valid = { repositoryId: 'git', action, restoreMode: 'rewriteExisting' }
  for (const fields of [{ restoreMode: undefined }, { restoreMode: 'replace' }, { repositoryId: 'other' },
    { action: { ...action, path: 'other.txt' } }, { action: { ...action, source: 'c'.repeat(40) } },
    { action: { ...action, sha256: 'd'.repeat(64) } }, { action: { type: 'stage' } }]) {
    invoke.mockResolvedValueOnce({ ...valid, ...fields })
    await expect(api.prepareWrite('git', action)).rejects.toThrow('Invalid historical restore confirmation')
  }
})

it('uses picker pages to bind Git creation and sends only the one-time ID to execute', async () => {
  const local = { id: 'local-source-id', path: '/fixture/source.git' }
  invoke.mockResolvedValueOnce(local)
  expect(await api.selectGitCloneSource('source-page')).toEqual(local)
  expect(invoke).toHaveBeenLastCalledWith('select_git_clone_source', { pageId: 'source-page' })

  const actions: GitCreation[] = [
    { type: 'init' },
    { type: 'clone', name: 'project', source: { type: 'local', id: local.id } },
    { type: 'clone', name: 'project', source: { type: 'https', url: 'https://example.invalid/project.git' } },
  ]
  for (const action of actions) {
    const approval: GitCreationReview = {
      id: 'one-use-review', operation: action.type, destination: '/fixture/project', expiresInSeconds: 120,
      source: action.type !== 'clone' ? null : action.source.type === 'https' ? action.source : { type: 'local', path: local.path },
    }
    invoke.mockResolvedValueOnce(approval)
    const review = await api.prepareGitCreation('target-page', action)
    expect(review).toEqual(approval)
    expect(invoke).toHaveBeenLastCalledWith('prepare_git_creation', { pageId: 'target-page', action })
    await api.executeGitCreation(review.id)
    expect(invoke).toHaveBeenLastCalledWith('execute_git_creation', { approvalId: 'one-use-review' })
  }
})
