/// <reference types="vite/client" />
import { expect, it, vi } from 'vitest'
import { api, type SvnRemotePath, type WriteAction } from './protocol'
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
