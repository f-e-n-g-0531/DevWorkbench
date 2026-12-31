import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { mkdtemp, readFile, rm } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { createServer } from 'node:http'
import { resolve } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'

assert(process.argv[2], 'Usage: node scripts/tests/stash_ui_smoke.mjs <Chromium executable>')
const root = resolve('dist')
const config = JSON.parse(await readFile('src-tauri/tauri.conf.json', 'utf8'))
const server = createServer(async (req, res) => {
  const { pathname, searchParams } = new URL(req.url, 'http://127.0.0.1')
  if (pathname === '/smoke-mock.js') {
    const preferences = searchParams.get('language') === 'en-US' ? '"light","en-US"' : '"dark","zh-CN"'
    res.setHeader('content-type', 'text/javascript')
    res.end(`(${mock.toString()})(${preferences}, ${makePdf.toString()})`)
    return
  }
  if (pathname !== '/' && !/^\/assets\/[\w.-]+\.(m?js|css)$/.test(pathname)) {
    res.writeHead(404).end()
    return
  }
  const file = pathname === '/' ? 'index.html' : pathname.slice(1)
  res.setHeader('content-type', file.endsWith('.html') ? 'text/html' : file.endsWith('.css') ? 'text/css' : 'text/javascript')
  const contents = await readFile(resolve(root, file))
  if (pathname === '/') {
    const language = searchParams.get('language') === 'en-US' ? 'en-US' : 'zh-CN'
    res.setHeader('content-security-policy', config.app.security.csp)
    res.end(contents.toString('utf8').replace('<head>', `<head><script src="/smoke-mock.js?language=${language}"></script>`))
  } else res.end(contents)
})
await new Promise(ready => server.listen(0, '127.0.0.1', ready))

const profile = await mkdtemp(resolve(tmpdir(), 'devworkbench-ui-'))
const browser = spawn(process.argv[2], [
  '--headless', '--disable-gpu', '--disable-background-networking', '--no-first-run',
  '--disable-extensions', '--disable-component-extensions-with-background-pages',
  '--remote-debugging-address=127.0.0.1', '--remote-debugging-port=0',
  '--window-size=1280,800', `--user-data-dir=${profile}`, 'about:blank',
], { windowsHide: true })
const closed = new Promise(done => browser.once('close', done))
let launchError
browser.once('error', error => { launchError = error })
let diagnostics = ''
browser.stderr.on('data', chunk => { diagnostics = (diagnostics + chunk).slice(-65536) })
let ws
let starting = true
try {
  // Use Chromium's port file in the fresh private profile, not a particular
  // wording of stderr. Cold starts on shared runners can take longer than UI actions.
  const endpoint = await until(async () => {
    if (launchError) throw launchError
    if (browser.exitCode !== null || browser.signalCode) throw new Error('Browser exited before CDP was ready')
    let contents
    try {
      contents = await readFile(resolve(profile, 'DevToolsActivePort'), 'utf8')
    } catch (error) {
      if (error.code === 'ENOENT' || error.code === 'EBUSY') return false
      throw error
    }
    const port = contents.match(/^(\d{1,5})\r?\n\/devtools\/browser\//)?.[1]
    return port && Number(port) > 0 && Number(port) <= 65535 && `127.0.0.1:${port}`
  }, 600)
  starting = false
  const page = await until(async () => {
    const targets = await (await fetch(`http://${endpoint}/json/list`)).json()
    return targets.find(target => target.type === 'page' && target.url === 'about:blank')
  })
  ws = new WebSocket(page.webSocketDebuggerUrl)
  await new Promise((ok, fail) => {
    ws.addEventListener('open', ok, { once: true })
    ws.addEventListener('error', fail, { once: true })
  })
  const requests = new Map()
  let id = 0
  ws.onmessage = event => {
    const response = JSON.parse(event.data)
    if (response.method === 'Runtime.exceptionThrown') console.error(response.params.exceptionDetails)
    if (response.id) {
      requests.get(response.id)(response)
      requests.delete(response.id)
    }
  }
  const send = async (method, params = {}) => {
    const response = await new Promise(ok => {
      const request = ++id
      requests.set(request, ok)
      ws.send(JSON.stringify({ id: request, method, params }))
    })
    assert(!response.error, JSON.stringify(response.error))
    return response.result
  }
  const evalPage = async expression => {
    const result = await send('Runtime.evaluate', { expression, returnByValue: true })
    if (result.exceptionDetails) throw new Error(result.exceptionDetails.exception?.description || expression)
    return result.result.value
  }
  await send('Runtime.enable')
  const url = `http://127.0.0.1:${server.address().port}/`
  const checkTheme = async ({ language, theme, menu, open, action, dialog, confirm, cancel, actionType }) => {
    await send('Page.navigate', { url: `${url}?language=${language}` })
    await until(() => evalPage(`document.documentElement?.lang === ${JSON.stringify(language)} && !!Array.from(document.querySelectorAll('button')).find(b => b.textContent === 'Git')`))
      .catch(async error => {
        console.error(await evalPage('({url: location.href, language: document.documentElement?.lang, text: document.body?.innerText.slice(0, 400), calls: window.smokeCalls})'))
        throw error
      })
    const click = async (text, selector = 'button') => {
      // React may commit the menu or enable the action after the previous CDP response.
      // Retry only while no click has been sent.
      await until(() => evalPage(`(() => {
        const button = Array.from(document.querySelectorAll(${JSON.stringify(selector)})).find(b => b.textContent.trim() === ${JSON.stringify(text)})
        if (!button || button.disabled) return false
        button.click()
        return true
      })()`))
    }
    const dialogName = () => evalPage('document.querySelector("dialog[open]")?.getAttribute("aria-label")')
    await click('Git')
    await click(menu)
    await until(async () => await dialogName() === open && await evalPage('!!document.querySelector(".stash-panel select")'))
    assert(await evalPage(`Array.from(document.querySelectorAll('.stash-panel button')).some(b => b.textContent === ${JSON.stringify(action)})`))
    await click(action, '.stash-panel button')
    await until(async () => await dialogName() === dialog)
    const details = await evalPage(`(() => {
      const dialog = document.querySelector("dialog[open]")
      const body = dialog.querySelector(".confirmation")
      const action = window.smokeCalls.find(call => call[0] === "prepare_write")
      return { theme: document.documentElement.dataset.theme, text: body.innerText, foreground: getComputedStyle(body).color, background: getComputedStyle(dialog).backgroundColor, action, fits: dialog.getBoundingClientRect().width <= window.innerWidth }
    })()`)
    assert.equal(details.theme, theme)
    assert(details.text.includes('C:/fixture/repo') && details.text.includes('fixture stash') && details.text.includes('stash@{0}'))
    assert(details.text.includes('a'.repeat(40)) && details.text.includes('b'.repeat(40)) && details.fits)
    assert.equal(details.action[1].id, 'fixture-repo')
    assert.equal(details.action[1].action.type, actionType)
    const contrast = contrastRatio(details.foreground, details.background)
    assert(contrast >= 4.5, String(contrast))
    if (cancel) {
      await click(cancel, 'dialog[open] .dialog-actions button')
      await until(async () => !(await dialogName()))
      assert.equal(await evalPage('window.smokeCalls.filter(call => call[0] === "execute_write").length'), 0)
    } else {
      await click(confirm, 'dialog[open] .dialog-actions button')
      await until(async () => !(await dialogName()))
      assert.deepEqual(await evalPage('window.smokeCalls.filter(call => call[0] === "execute_write")'),
        [['execute_write', { approvalId: 'approved-stash', repositoryId: 'fixture-repo' }]])
    }
    console.log(`${language} ${theme} ${actionType}: confirmation, ${cancel ? 'cancel' : 'execute'}, contrast ${contrast.toFixed(2)}:1`)

    const t = (zh, en) => language === 'zh-CN' ? zh : en
    await click('Git')
    await click(t('查看工作树…', 'View worktrees…'))
    await until(async () => await dialogName() === t('查看工作树', 'View worktrees') &&
      await evalPage("document.querySelectorAll('.git-worktrees li').length === 2"))
    const worktrees = await evalPage("Array.from(document.querySelectorAll('.git-worktrees li'), row => row.innerText)")
    assert(worktrees[0].includes('C:/fixture/repo') && worktrees[0].includes(t('主工作树', 'Main worktree')) && worktrees[0].includes('main'))
    assert(worktrees[1].includes('C:/other/worktree') && worktrees[1].includes(t('分离 HEAD', 'Detached HEAD')) &&
      worktrees[1].includes('b'.repeat(40)) && worktrees[1].includes(t('已锁定', 'Locked')) && worktrees[1].includes('keep for review'))
    assert.deepEqual(await evalPage("window.smokeCalls.filter(([method]) => method === 'git_worktrees')"),
      [['git_worktrees', { id: 'fixture-repo' }]])
    await evalPage("document.querySelector('dialog[open] > header button').click()")
    await until(async () => !(await dialogName()))

    await evalPage('window.stashHistoryFixture = true')
    await click(t('全部提交', 'History'))
    const stashRow = '.history .history-row'
    await until(() => evalPage(`document.querySelector('${stashRow}')?.textContent.includes('stash@{0}')`))
    assert.equal(await evalPage(`document.querySelector('${stashRow}').textContent.includes(${JSON.stringify(t('硬重置…', 'Hard reset…'))})`), false)
    await click(t('查看贮藏历史', 'View stash history'), `${stashRow} button`)
    await until(() => evalPage(`window.smokeCalls.filter(([m]) => m === 'repository_history').at(-1)?.[1].stash?.entry === 0`))
    assert.deepEqual(await evalPage(`window.smokeCalls.filter(([m]) => m === 'repository_history').at(-1)[1]`),
      { id: 'fixture-repo', offset: 0, stash: { entry: 0, revision: 'b'.repeat(40),
        snapshot: 'c'.repeat(64), subject: 'fixture stash' } })
    await evalPage('window.stashHistoryFixture = false')
    await click(t('全部提交', 'All history'), '.history-scope button')
    await click(t('版本变更', 'Changes'))

    await click(t('设置', 'Settings'))
    await click(t('导入旧报告副本…', 'Import legacy report copy…'))
    await until(() => evalPage(`document.querySelector('.picker-location')?.innerText.includes('C:/copy')`))
    const notice = await evalPage(`document.querySelector('dialog[open]').innerText`)
    assert(notice.includes('C:/fixture') && notice.includes('.devworkbench/code-reports/'))
    assert.equal(await evalPage(`window.smokeCalls.some(([method]) => method === 'import_legacy')`), false)
    await click(t('确认导入', 'Confirm import'))
    await until(() => evalPage(`!!document.querySelector('dialog[open] [role=status]')`))
    assert.deepEqual(await evalPage(`window.smokeCalls.filter(([method]) => method === 'import_legacy')`),
      [['import_legacy', { pageId: 'copy', mode: 'workspaceDocuments', workspaceId: 'ws' }]])
    await click(t('查看旧版归档', 'View legacy archive'))
    await until(() => evalPage(`document.querySelectorAll('.archive-row').length === 50`))
    assert.equal(await evalPage(`document.querySelectorAll('.archive-row button').length`), 1)
    assert.equal(await evalPage(`window.smokeCalls.some(([method]) => method === 'legacy_report')`), false)
    await click(t('下一页', 'Next'))
    await until(() => evalPage(`document.querySelectorAll('.archive-row').length === 1`))
    assert.equal(await evalPage(`document.querySelector('.legacy-archive .dialog-actions button:last-child').disabled`), true)
    await click(t('上一页', 'Previous'))
    await until(() => evalPage(`document.querySelectorAll('.archive-row').length === 50`))
    await click('current.md')
    await until(() => evalPage(`!!document.querySelector('.legacy-archive pre')`))
    assert.deepEqual(await evalPage(`window.smokeCalls.filter(([method]) => method === 'legacy_report')`),
      [['legacy_report', { workspaceId: 'ws', item: 'current.md', sha256: 'd'.repeat(64) }]])
    assert.equal(await evalPage(`document.querySelector('.legacy-archive pre').textContent`), '<em>plain text</em>')
    assert(await evalPage(`!document.querySelector('.legacy-archive em') && document.querySelector('.legacy-archive [role=status]').innerText.includes('512 KiB')`))
    await click(t('返回列表', 'Back to list'))
    assert.equal(await evalPage(`window.smokeCalls.some(([method]) => ['prepare_ai', 'execute_ai', 'submit_capture'].includes(method))`), false)
    console.log(`${language} ${theme} legacy archive: destination, explicit import, paging, digest, text-only preview`)
    await evalPage(`document.querySelector('dialog[open] > header button').click()`)
    await until(async () => !(await dialogName()))
    await checkReferences({ t, click, evalPage, send })
    console.log(`${language} ${theme} Git references: folders, filter isolation, exact remote history, accessible upstream distances, combined history paging and stale tips`)
    await checkWorktreeCreation({ t, click, evalPage })
    console.log(`${language} ${theme} Git worktree: reference, destination, checked-out commit and refreshed registry`)
    await checkPaths({ t, click, evalPage, send })
    console.log(`${language} ${theme} paths: Git/SVN, keyboard, selection, context dialog, focus, denied write, history`)
    await checkSvnLists({ t, click, evalPage })
    console.log(`${language} ${theme} SVN: read-only changelists, filtering, copy, paging, contrast`)
    await checkSvnReview({ t, click, evalPage })
    console.log(`${language} ${theme} SVN: stale confirmation and error discarded, current error localized`)
    await checkPdf({ t, click, evalPage })
    console.log(`${language} ${theme} PDF: page extraction and differences under the production CSP`)
    await checkGitIgnore({ t, click, evalPage })
    console.log(`${language} ${theme} Git ignore: local and shared targets require explicit confirmation`)
  }
  await checkTheme({ language: 'zh-CN', theme: 'dark', menu: '贮藏…', open: 'Git 贮藏',
    action: '弹出…', dialog: '弹出 Git 贮藏', cancel: '取消', actionType: 'popStash' })
  await checkTheme({ language: 'en-US', theme: 'light', menu: 'Stashes…', open: 'Git stashes',
    action: 'Apply…', dialog: 'Apply Git stash', confirm: 'Confirm operation', actionType: 'applyStash' })
} catch (error) {
  if (process.env.GITHUB_ACTIONS === 'true') {
    // Only expose source locations, never page text or evaluated expressions.
    const locations = [...String(error.stack).matchAll(/stash_ui_smoke\.mjs:(\d+):(\d+)/g)]
      .slice(0, 5).map(([, line, column]) => `${line}:${column}`)
    if (starting) {
      const reason = launchError ? 'spawn failed'
        : /no usable sandbox|sandbox.*(denied|not supported)|failed to move to new namespace/i.test(diagnostics) ? 'sandbox unavailable'
        : /error while loading shared libraries/i.test(diagnostics) ? 'missing shared library'
        : browser.signalCode ? 'terminated by signal'
        : browser.exitCode !== null ? `exited with code ${browser.exitCode}` : 'port file timeout'
      console.error(`::error::Chromium startup: ${reason}`)
    }
    console.error(`::error::UI smoke failed at stash_ui_smoke.mjs ${locations.join(' / ') || 'startup'}`)
  }
  console.error(diagnostics)
  throw error
} finally {
  server.close()
  if (ws?.readyState === WebSocket.OPEN) {
    ws.onmessage = null
    ws.send(JSON.stringify({ id: 0, method: 'Browser.close' }))
  }
  const fallback = setTimeout(() => browser.kill(), 3000)
  await closed
  clearTimeout(fallback)
  ws?.close()
  await rm(profile, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 })
}

function makePdf(secondPage) {
  const stream = text => {
    const body = `BT /F1 14 Tf 50 780 Td (${text}) Tj ET\n`
    return `<< /Length ${body.length} >>\nstream\n${body}endstream`
  }
  const objects = [
    '<< /Type /Catalog /Pages 2 0 R >>',
    '<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>',
    '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 6 0 R >>',
    '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 7 0 R >>',
    '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>',
    stream('Unchanged first page'),
    stream(secondPage),
  ]
  let pdf = '%PDF-1.4\n'
  const offsets = objects.map((object, index) => {
    const offset = pdf.length
    pdf += `${index + 1} 0 obj\n${object}\nendobj\n`
    return offset
  })
  const xref = pdf.length
  pdf += `xref\n0 8\n0000000000 65535 f \n`
  pdf += offsets.map(offset => `${String(offset).padStart(10, '0')} 00000 n \n`).join('')
  pdf += `trailer\n<< /Size 8 /Root 1 0 R >>\nstartxref\n${xref}\n%%EOF\n`
  return new TextEncoder().encode(pdf).buffer
}

function mock(theme, language, pdf) {
  window.smokeCalls = []
  let referenceFolders = []
  const hiddenBranches = new Set()
  window.copiedPaths = []
  Object.defineProperty(navigator, 'clipboard', { value: {
    async writeText(text) {
      if (window.denyCopy) throw new Error('Clipboard unavailable')
      window.copiedPaths.push(text)
    },
  } })
  window.__TAURI_INTERNALS__ = { invoke: async (method, args) => {
    window.smokeCalls.push([method, args])
    const repository = { id: 'fixture-repo', kind: 'git', name: 'fixture', path: 'C:/fixture/repo' }
    const svn = { id: 'fixture-svn', kind: 'svn', name: 'svn fixture', path: 'C:/fixture/svn' }
    const change = (path, staged = false) => ({ path, index: staged ? 'M' : ' ', worktree: staged ? ' ' : 'M',
      untracked: false, conflicted: false })
    const status = { branch: 'main', version: 'a'.repeat(40),
      changes: [change('working.txt'), change('src/示例.txt'), change('src/extra.txt'), change('index.txt', true),
        change('document.pdf'), { ...change('untracked[1].txt'), untracked: true }] }
    const stash = { entry: 0, revision: 'b'.repeat(40), base: status.version,
      snapshot: 'c'.repeat(64), subject: 'fixture stash' }
    if (method === 'preferences') return { theme, language }
    if (method === 'workspace_state') return { current: { id: 'ws', path: 'C:/fixture', availability: 'available', depth: 1 },
      repositories: [repository, svn], recent: [], scanLimited: false }
    if (method === 'repository_status') return args.id === svn.id
      ? { branch: 'trunk', version: '42', changes: [change('svn.txt')] } : status
    if (method === 'git_reference_folders' && args.id === repository.id) {
      if (window.failFolderRead) throw new Error('Fixture preference failure')
      return referenceFolders
    }
    if (method === 'save_git_reference_folders' && args.id === repository.id) {
      referenceFolders = [...args.folders]
      return
    }
    if (method === 'set_git_branch_hidden' && args.id === repository.id) {
      if (window.holdVisibility) await new Promise(resolve => { window.releaseVisibility = resolve })
      if (window.failVisibility) throw new Error('The selected branch changed or is symbolic')
      if (args.hidden) hiddenBranches.add(args.branch.name)
      else hiddenBranches.delete(args.branch.name)
      return
    }
    if (method === 'git_references' && args.id === repository.id) return [
      ['refs/heads/main', 'a', 'refs/remotes/origin/main', { status: 'known', ahead: 2, behind: 0 }],
      ['refs/heads/feature/login', 'b', 'refs/remotes/origin/feature/login', { status: 'known', ahead: 2, behind: 3 }],
      ['refs/remotes/origin/feature/login', window.movedBranch ? 'f' : 'c'],
      ['refs/remotes/origin/HEAD', 'a'],
      ['refs/tags/release/v1', 'd'],
      ['refs/heads/tracking/behind', 'e', 'refs/remotes/origin/behind', { status: 'known', ahead: 0, behind: 3 }],
      ['refs/heads/tracking/synced', 'a', 'refs/heads/main', { status: 'known', ahead: 0, behind: 0 }],
      ['refs/heads/tracking/untracked', 'a'],
      ['refs/heads/tracking/gone', 'a', 'refs/remotes/origin/gone', { status: 'gone' }],
      ['refs/heads/tracking/unknown', 'a', 'refs/remotes/origin/unknown', { status: 'unknown' }],
    ].map(([name, hash, upstream = '', upstream_distance = null]) => ({
      name, revision: hash.repeat(40), pinned: name === 'refs/heads/main', upstream, upstream_distance,
      symbolic: name.endsWith('/HEAD'), annotated: false, hidden: hiddenBranches.has(name),
    }))
    if (method === 'svn_changelists' && args.id === svn.id) return [
      { name: '<review> & verify', paths: ['src/clean & 说明.txt', 'svn.txt'] },
      { name: 'queue', paths: Array.from({ length: 151 }, (_, i) => `queue/${i}.txt`) },
    ]
    if (method === 'repository_history' && args.branches) {
      if (window.movedBranch) throw new Error('The selected branch changed or is symbolic')
      if (args.search?.field === 'message' && args.search.text === 'release/v1') return [{
        id: 'd'.repeat(40), author: 'fixture', date: '2026-01-01', message: 'Release', revision_lookup: true,
      }]
      if (args.search?.field === 'message') return [{ id: 'a'.repeat(40), author: 'fixture',
        date: '2026-01-01', message: `Older commit\n${args.search.text}` }]
      return Array.from({ length: 100 }, (_, index) => ({
        id: (args.offset + index + 1).toString(16).padStart(40, '0'),
        author: 'fixture', date: '2026-01-01', message: `Combined ${args.offset + index}`,
      }))
    }
    if (method === 'repository_history') {
      if (args.branch?.name === 'refs/tags/release/v1') {
        return [{ id: 'd'.repeat(40), author: 'fixture', date: '2026-01-01', message: 'Release commit' }]
      }
      const history = [{ id: args.id === svn.id ? '42' : status.version,
        author: 'fixture', date: '2026-01-01', message: 'Fixture history' }]
      if (window.stashHistoryFixture && args.id === repository.id && !args.path) {
        history.unshift({ id: stash.revision, author: 'fixture', date: '2026-01-01', message: stash.subject, stash })
      }
      return history
    }
    if (method === 'revision_details') return { parents: [], files: [{ path: 'old/previous.txt', action: 'M' }] }
    if (method === 'repository_diff') return { text: 'fixture diff', encoding: 'UTF-8' }
    if (method === 'repository_preview' && args.source.path === 'document.pdf') return { sides: [
      { bytes: 900, sha256: '1'.repeat(64), content: { kind: 'pdf' } },
      { bytes: 900, sha256: '2'.repeat(64), content: { kind: 'pdf' } },
    ] }
    if (method === 'read_preview_pdf' && args.source.path === 'document.pdf') {
      return pdf(args.version === 'left' ? 'Original second page' : 'Revised second page')
    }
    if (method === 'browse_directory') return window.choosingWorktree
      ? { id: 'worktree-target', location: 'C:/other/new worktree', entries: [], hasParent: false, truncated: false }
      : { id: 'copy', location: 'C:/copy', entries: [], hasParent: false, truncated: false }
    if (method === 'prepare_git_creation') return {
      id: 'approved-worktree', operation: 'worktree', destination: 'C:/other/new worktree', expiresInSeconds: 120,
      source: { type: 'worktree', path: repository.path, reference: args.action.reference.name,
        revision: args.action.reference.revision, detached: true },
    }
    if (method === 'execute_git_creation') {
      window.createdWorktree = 'C:/other/new worktree'
      return { workspace: { current: { id: 'ws', path: 'C:/fixture', availability: 'available', depth: 1 },
        repositories: [repository, svn], recent: [], scanLimited: false },
      accountSaveFailed: false, createdWorktree: window.createdWorktree }
    }
    if (method === 'import_legacy' && args.mode === 'gitReferences') {
      if (window.gitImportError) throw new Error(window.gitImportError)
      hiddenBranches.add('refs/remotes/origin/feature/login')
      return { gitPins: 0, gitHidden: 1, gitFolders: 0, skippedGitPins: 2, skippedGitHidden: 3, skippedGitFolders: 4 }
    }
    if (method === 'import_legacy') return { documents: 3, tasks: 0, snapshots: 0, evidence: 0, skippedArtifacts: 0, unboundSnapshots: 0 }
    if (method === 'legacy_archive' && args.workspaceId === 'ws') {
      return Array.from({ length: 51 }, (_, i) => ({ kind: i ? 'task' : 'document',
        item: i ? `task-${i}` : 'current.md', bytes: i ? 0 : 550000, sha256: 'd'.repeat(64) })).slice(args.offset)
    }
    if (method === 'legacy_report') return { text: '<em>plain text</em>', truncated: true }
    if (method === 'git_stashes') return [stash]
    if (method === 'git_worktrees') return [
      { path: repository.path, branch: 'main', revision: null, lock: null, main: true },
      { path: 'C:/other/worktree', branch: null, revision: stash.revision, lock: 'keep for review', main: false },
      ...(window.createdWorktree ? [{ path: window.createdWorktree, branch: null,
        revision: status.version, lock: null, main: false }] : []),
    ]
    if (method === 'prepare_write' && args.action.type === 'svnUpdateWorkingCopy') {
      return new Promise((resolve, reject) => {
        window.finishReview = fail => {
          delete window.finishReview
          if (fail) reject(new Error('The SVN repository identity or revision changed'))
          else resolve({ id: 'expired', repositoryId: svn.id, repository: svn.path, action: args.action,
            version: '42', branch: 'trunk', patch: null, affectedPaths: [] })
        }
      })
    }
    if (method === 'prepare_write') return { id: 'approved-stash', repositoryId: repository.id, repository: repository.path,
      action: args.action, version: status.version, branch: status.branch, patch: null, affectedPaths: ['touched.txt'] }
    if (method === 'execute_write') return
    throw new Error(`Unexpected fixture command: ${method}`)
  } }
}

async function checkPdf({ t, click, evalPage }) {
  await evalPage(`document.querySelector('dialog[open] > header button').click()`)
  await evalPage(`document.querySelector('.repository-tabs button[title="C:/fixture/repo"]').click()`)
  await until(() => evalPage(`(() => {
    const row = document.querySelector('.change-row button[title="document.pdf"]')
    if (!row) return false
    row.click()
    return true
  })()`))
  await click(t('文件预览', 'File preview'), '.preview-toolbar button')
  await click(t('逐页比较 PDF 正文', 'Compare PDF text by page'), '.preview-toolbar button')
  const text = `Array.from(document.querySelectorAll('.pdf-comparison pre'), item => item.textContent)`
  await until(() => evalPage(`${text}.length === 2 || !!document.querySelector('.preview [role=alert]')`))
  assert.deepEqual(await evalPage(text), ['Original second page', 'Revised second page'])
  assert.equal(await evalPage(`document.querySelector('.pdf-comparison select').value`), '1')
  assert.deepEqual(await evalPage(`window.smokeCalls.filter(([method]) => method === 'read_preview_pdf')
    .map(([, args]) => [args.version, args.sha256])`), [['left', '1'.repeat(64)], ['right', '2'.repeat(64)]])
  await evalPage(`document.querySelector('.pdf-comparison input').click()`)
  await click(t('上一页', 'Previous page'), '.pdf-comparison button')
  assert.deepEqual(await evalPage(text), ['Unchanged first page', 'Unchanged first page'])
}

async function checkReferences({ t, click, evalPage, send }) {
  const open = async () => {
    await click('Git', '.menu-bar button')
    await click(t('分支、远端引用与标签…', 'Branches, remote references and tags…'))
    await until(() => evalPage(`!!document.querySelector('.git-references .reference-row')`))
  }
  const folder = text => click(text, '.git-references .reference-folder')
  const names = `Array.from(document.querySelectorAll('.git-references .reference-row code'), node => node.textContent)`
  const filter = value => evalPage(`(() => {
    const input = document.querySelector('.git-references input[type=search]')
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(input, ${JSON.stringify(value)})
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })()`)
  async function checkDistance(name, badgeText, hint) {
    const row = await evalPage(`(() => {
      const row = [...document.querySelectorAll('.git-references .reference-row')]
        .find(node => node.querySelector('code').textContent === ${JSON.stringify(name)})
      const badge = row.querySelector('.muted')
      return {
        title: row.querySelector('code').title,
        badge: badge && { text: badge.textContent, title: badge.title, hidden: badge.getAttribute('aria-hidden'),
          foreground: getComputedStyle(badge).color, background: getComputedStyle(row.closest('dialog')).backgroundColor },
      }
    })()`)
    assert.equal(row.badge?.text ?? null, badgeText, name)
    assert.equal(row.title.split('\n')[1] ?? null, hint, name)
    if (row.badge) {
      assert.equal(row.badge.title, hint, name)
      assert.equal(row.badge.hidden, 'true', name)
      assert(contrastRatio(row.badge.foreground, row.badge.background) >= 4.5, name)
    }
    const { nodes } = await send('Accessibility.getFullAXTree', {})
    const group = nodes.find(node => node.role?.value === 'group' && node.name?.value === name)
    assert.equal(group?.description?.value ?? null, hint, name)
  }
  const local = 'refs/heads/feature/login', remote = 'refs/remotes/origin/feature/login'
  await open()
  assert.deepEqual(await evalPage(names), ['refs/heads/main'])
  await checkDistance('refs/heads/main', '2↑', t('领先上游 2 个提交', 'Commits ahead of upstream: 2'))
  await folder(t('分支列表', 'Local branches'))
  await folder('feature')
  await until(() => evalPage(`${names}.length === 2`))
  assert.deepEqual(await evalPage(names), ['refs/heads/main', local])
  await checkDistance(local, '2↑ 3↓', t('领先上游 2 个提交，落后 3 个提交', 'Upstream difference: 2 ahead, 3 behind'))
  await filter('refs/heads/tracking/')
  await until(() => evalPage(`${names}.length === 5`))
  await checkDistance('refs/heads/tracking/behind', '3↓', t('落后上游 3 个提交', 'Commits behind upstream: 3'))
  await checkDistance('refs/heads/tracking/synced', null, t('与上游同步', 'In sync with upstream'))
  await checkDistance('refs/heads/tracking/untracked', null, t('无上游', 'No upstream'))
  const gone = t('上游引用已失效', 'Upstream reference is gone')
  const unknown = t('无法确定上游差异', 'Upstream difference unavailable')
  await checkDistance('refs/heads/tracking/gone', gone, gone)
  await checkDistance('refs/heads/tracking/unknown', unknown, unknown)
  await filter('refs/tags/')
  await until(() => evalPage(`${names}.includes('refs/tags/release/v1')`))
  await checkDistance('refs/tags/release/v1', null, null)
  const checkboxes = `document.querySelectorAll('.git-references .reference-row input[type=checkbox]')`
  assert.equal(await evalPage(`${checkboxes}.length`), 0)
  await filter('refs/remotes/origin/HEAD')
  await until(() => evalPage(`${names}.includes('refs/remotes/origin/HEAD')`))
  assert.equal(await evalPage(`${checkboxes}.length`), 0)
  await filter(' LOGIN ')
  await until(() => evalPage(`${names}.includes('${remote}')`))
  assert.deepEqual(await evalPage(names), [local, remote])
  await checkDistance(remote, null, null)
  await folder(t('分支列表', 'Local branches'))
  await until(() => evalPage(`${names}.length === 1`))
  assert.deepEqual(await evalPage(names), [remote])
  await click(t('分支历史', 'Branch history'), '.git-references .reference-row button')
  await until(() => evalPage(`!!document.querySelector('.history-row')`))
  assert.deepEqual(await evalPage(`window.smokeCalls.filter(([m]) => m === 'repository_history').at(-1)[1].branch`),
    { name: remote, revision: 'c'.repeat(40) })
  await click(t('版本变更', 'Changes'), '.toolbar button')
  await open()
  assert.deepEqual(await evalPage(names), ['refs/heads/main', local])
  await evalPage(`document.querySelector('.git-references input[type=checkbox]').click()`)
  await until(() => evalPage(`${names}.length === 1`))
  assert.deepEqual(await evalPage(names), ['refs/heads/main'])
  const close = async () => {
    await evalPage(`document.querySelector('dialog[open] > header button').click()`)
    await until(() => evalPage(`!document.querySelector('dialog[open]')`))
  }
  await close()
  const writes = `window.smokeCalls.filter(([m]) => m === 'save_git_reference_folders').map(([, args]) => args)`
  assert.deepEqual(await evalPage(writes), [
    { id: 'fixture-repo', folders: ['refs/heads/'] },
    { id: 'fixture-repo', folders: ['refs/heads/', 'refs/heads/feature/'] },
  ])
  await evalPage('window.failFolderRead = true')
  await open()
  assert.deepEqual(await evalPage(names), ['refs/heads/main'])
  await folder(t('分支列表', 'Local branches'))
  await folder('feature')
  await until(() => evalPage(`${names}.length === 2`))
  await close()
  assert.equal(await evalPage(`${writes}.length`), 2)
  await evalPage('window.failFolderRead = false')
  await open()
  assert.deepEqual(await evalPage(names), ['refs/heads/main', local])
  const submit = t('查看所选分支历史', 'View selected branch history')
  const edit = t('选择分支…', 'Select branches…')
  const disabled = `document.querySelector('.history-selection .primary')?.disabled`
  const checked = `Array.from(${checkboxes}, input => input.checked)`
  const scope = `Array.from(document.querySelectorAll('.history .history-scope code'), node => node.textContent)`
  const lastHistory = `window.smokeCalls.filter(([m]) => m === 'repository_history').at(-1)[1]`
  const count = `document.querySelectorAll('.history-row').length`
  const branches = [{ name: local, revision: 'b'.repeat(40) }, { name: remote, revision: 'c'.repeat(40) }]
  await click(t('清除选择', 'Clear selection'), '.history-selection button')
  await until(() => evalPage(disabled))
  for (const name of [local, remote]) {
    await filter(name)
    await until(() => evalPage(`${names}.length === 1 && ${names}[0] === '${name}'`))
    await evalPage(`${checkboxes}[0].click()`)
    await until(() => evalPage(`${checkboxes}[0].checked`))
  }
  await filter(' LOGIN ')
  await until(() => evalPage(`${checkboxes}.length === 2`))
  assert.deepEqual(await evalPage(checked), [true, true])
  await click(submit, '.history-selection button')
  await until(() => evalPage(`${count} === 100`))
  assert.deepEqual(await evalPage(scope), [local, remote])
  assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 0, branches })
  await click(edit, '.history button')
  await until(() => evalPage(`!!document.querySelector('.git-references .reference-row')`))
  await filter('login')
  await until(() => evalPage(`${checkboxes}.length === 2`))
  assert.deepEqual(await evalPage(checked), [true, true])
  await close()
  await click(t('加载更多', 'Load more'), '.history > button')
  await until(() => evalPage(`${count} === 200`))
  assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 100, branches })
  const enterSearch = text => evalPage(`(() => {
    const input = document.querySelector('.history-search input')
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(input, ${JSON.stringify(text)})
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })()`)
  const submitSearch = () => click(t('搜索', 'Search'), '.history-search button')
  const lookup = t('版本查询（整个仓库）', 'Revision lookup (entire repository)')
  await enterSearch('release/v1')
  await submitSearch()
  await until(() => evalPage(`${count} === 1 && ${scope}[0] === ${JSON.stringify(`${lookup}: release/v1`)}`))
  assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 0, branches,
    search: { field: 'message', text: 'release/v1' } })
  assert.equal(await evalPage(`document.querySelector('.history-row code').textContent`), 'd'.repeat(12))
  assert.equal(await evalPage(`Array.from(document.querySelectorAll('.history > button'))
    .some(button => button.textContent.trim() === ${JSON.stringify(t('加载更多', 'Load more'))})`), false)
  await enterSearch('draft')
  assert.deepEqual(await evalPage(scope), [`${lookup}: release/v1`, local, remote])
  await click(t('清除搜索', 'Clear search'), '.history button')
  await until(() => evalPage(`${count} === 100`))
  assert.deepEqual(await evalPage(scope), [local, remote])
  await enterSearch(' --all [ticket].* ')
  await submitSearch()
  await until(() => evalPage(`${count} === 1`))
  assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 0, branches,
    search: { field: 'message', text: '--all [ticket].*' } })
  await click(t('作者', 'Author'), '.history-search button')
  await enterSearch('fixture@')
  await submitSearch()
  await until(() => evalPage(`${count} === 100`))
  const search = { field: 'author', text: 'fixture@' }
  assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 0, branches, search })
  await enterSearch('draft')
  await click(t('加载更多', 'Load more'), '.history > button')
  await until(() => evalPage(`${count} === 200`))
  assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 100, branches, search })
  await click(t('清除搜索', 'Clear search'), '.history button')
  await until(() => evalPage(`${count} === 100`))
  assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 0, branches })
  // An import failure leaves the selected tips intact. A successful import only removes
  // the newly hidden branch, preserving the committed query rather than the draft.
  await enterSearch('fixture@')
  await submitSearch()
  await until(() => evalPage(`${lastHistory}.search?.text === 'fixture@' && ${count} === 100`))
  await click(t('加载更多', 'Load more'), '.history > button')
  await until(() => evalPage(`${count} === 200`))
  await enterSearch('draft')
  const importPreferences = async () => {
    await click(t('导入旧版 Git 引用偏好…', 'Import legacy Git reference preferences…'))
    await until(() => evalPage(`document.querySelector('.picker-location')?.innerText.includes('C:/copy')`))
    const notice = await evalPage(`document.querySelector('dialog[open]').innerText`)
    assert(notice.includes('C:/fixture/repo') && notice.includes('Windows'))
    await click(t('确认导入', 'Confirm import'))
  }
  await click(t('设置', 'Settings'))
  for (const [en, zh] of [
    ['Invalid legacy Git branch history preferences', '旧版 Git 分支偏好格式无效。'],
    ['Unsupported repository Git setting: include', '不支持此仓库的 Git 配置项：include。'],
    ['Version control command failed (exit 128)', '版本控制命令执行失败（退出码 128）。'],
  ]) {
    await evalPage(`window.gitImportError = ${JSON.stringify(en)}`)
    await importPreferences()
    await until(() => evalPage(`document.querySelector('dialog[open] .error-text')?.textContent === ${JSON.stringify(t(zh, en))}`))
    await click(t('确定', 'OK'), 'dialog[open] .dialog-actions button')
    await until(() => evalPage(`document.querySelectorAll('dialog[open]').length === 1`))
    assert.equal(await evalPage(count), 200)
    assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 100, branches, search })
  }
  await evalPage('window.gitImportError = null')
  await importPreferences()
  await until(() => evalPage(`${count} === 1 && !!document.querySelector('dialog[open] [role=status]')`))
  assert.deepEqual(await evalPage(`window.smokeCalls.filter(([m]) => m === 'import_legacy').at(-1)[1]`),
    { pageId: 'copy', mode: 'gitReferences', repositoryId: 'fixture-repo' })
  const summary = await evalPage(`document.querySelector('dialog[open] [role=status]').innerText`)
  assert(summary.includes(t('已导入：固定分支 0，隐藏分支 1，展开设置 0', 'Imported — pins: 0, hidden branches: 1, folder settings: 0')))
  assert(summary.includes(t('已跳过：固定分支 2，隐藏分支 3，展开设置 4', 'Skipped — pins: 2, hidden branches: 3, folder settings: 4')))
  assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 0, branch: branches[0], search })
  await click(t('完成', 'Done'), 'dialog[open] button')
  await open()
  await filter(remote)
  await until(() => evalPage(`${names}.length === 1 && ${names}[0] === '${remote}'`))
  assert.equal(await evalPage(`document.querySelector('.branch-visibility').textContent`), t('取消隐藏', 'Unhide'))
  await evalPage(`${checkboxes}[0].click()`)
  await until(() => evalPage(`${checkboxes}[0].checked`))
  await click(submit, '.history-selection button')
  await until(() => evalPage(`${count} === 100`))
  assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 0, branches })
  await evalPage('window.movedBranch = true')
  await click(t('加载更多', 'Load more'), '.history > button')
  const message = t('所选分支已变化或是符号引用，请重新选择分支。', 'The selected branch changed or is symbolic')
  await until(() => evalPage(`document.querySelector('dialog[open] .error-text')?.textContent === ${JSON.stringify(message)}`))
  assert.equal(await evalPage(count), 0)
  assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 100, branches })
  assert.equal(await evalPage(`document.querySelector('.history-search input').disabled`), true)
  await click(t('确定', 'OK'), 'dialog[open] button')
  await click(edit, '.history button')
  await until(() => evalPage(`!!document.querySelector('.git-references [role=alert]')`))
  assert.equal(await evalPage(disabled), true)
  await click(`${remote} ×`, '.git-references .history-scope button')
  await until(() => evalPage(`!${disabled}`))
  await close()
  assert.deepEqual(await evalPage(scope), [local, remote])
  await click(t('全部提交', 'All history'), '.history button')
  await until(() => evalPage(`${count} === 1`))
  assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 0 })
  assert.deepEqual(await evalPage(scope), [])
  assert.equal(await evalPage(`${writes}.length`), 2)
  await evalPage('window.movedBranch = false')

  const hide = t('从历史隐藏', 'Hide from history')
  const show = t('取消隐藏', 'Unhide')
  const visibility = '.git-references .branch-visibility'
  const label = `document.querySelector('${visibility}')?.textContent`
  const lastWrite = `window.smokeCalls.filter(([m]) => m === 'set_git_branch_hidden').at(-1)[1]`
  const focusLocal = async () => {
    await filter(local)
    await until(() => evalPage(`${names}.length === 1 && ${names}[0] === '${local}'`))
  }
  await open()
  await filter('login')
  await until(() => evalPage(`${checkboxes}.length === 2`))
  for (const index of [0, 1]) {
    await evalPage(`${checkboxes}[${index}].click()`)
    await until(() => evalPage(`${checkboxes}[${index}].checked`))
  }
  await click(submit, '.history-selection button')
  await until(() => evalPage(`${count} === 100`))
  await click(t('作者', 'Author'), '.history-search button')
  await enterSearch('fixture@')
  await submitSearch()
  await until(() => evalPage(`${lastHistory}.search?.text === 'fixture@' && ${count} === 100`))
  await click(t('加载更多', 'Load more'), '.history > button')
  await until(() => evalPage(`${count} === 200`))
  await click(edit, '.history button')
  await until(() => evalPage(`!!document.querySelector('${visibility}')`))
  await focusLocal()
  await evalPage('window.holdVisibility = true')
  await click(hide, visibility)
  await until(() => evalPage(`!!window.releaseVisibility && document.querySelector('dialog[open] > header button').disabled`))
  assert.equal(await evalPage(`${checkboxes}[0].disabled && ${checkboxes}[0].checked`), true)
  await evalPage('window.holdVisibility = false; window.releaseVisibility()')
  await until(() => evalPage(`${label} === ${JSON.stringify(show)} && ${count} === 1`))
  assert.deepEqual(await evalPage(lastWrite), { id: 'fixture-repo', branch: branches[0], hidden: true })
  assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 0, branch: branches[1], search })
  assert.deepEqual(await evalPage(checked), [false])
  await close()
  await open()
  await focusLocal()
  assert.equal(await evalPage(label), show)
  await evalPage('window.failVisibility = true')
  await evalPage(`${checkboxes}[0].click()`)
  await until(() => evalPage(`document.querySelector('dialog[open] .error-text')?.textContent === ${JSON.stringify(message)}`))
  await click(t('确定', 'OK'), 'dialog[open] .dialog-actions button')
  await until(() => evalPage(`document.querySelectorAll('dialog[open]').length === 1`))
  assert.deepEqual(await evalPage(checked), [false])
  assert.equal(await evalPage(label), show)
  await evalPage('window.failVisibility = false')
  await evalPage(`${checkboxes}[0].click()`)
  await until(() => evalPage(`${checkboxes}[0].checked && ${label} === ${JSON.stringify(hide)}`))
  assert.deepEqual(await evalPage(lastWrite), { id: 'fixture-repo', branch: branches[0], hidden: false })
  await click(hide, visibility)
  await until(() => evalPage(`${label} === ${JSON.stringify(show)}`))
  await click(t('分支历史', 'Branch history'), '.git-references .reference-row button')
  await until(() => evalPage(`${lastHistory}.branch?.name === '${local}'`))
  await open()
  await focusLocal()
  assert.equal(await evalPage(label), show)
  assert.deepEqual(await evalPage(checked), [false])
  await click(show, visibility)
  await until(() => evalPage(`${label} === ${JSON.stringify(hide)}`))
  assert.deepEqual(await evalPage(checked), [false])
  await close()
  await click(t('全部提交', 'All history'), '.history button')
  await until(() => evalPage(`${scope}.length === 0`))
  assert.equal(await evalPage(`${writes}.length`), 2)

  const tag = 'refs/tags/release/v1'
  await open()
  await filter(tag)
  await until(() => evalPage(`${names}.includes('${tag}')`))
  await click(t('标签历史', 'Tag history'), '.git-references .reference-row button')
  await until(() => evalPage(`${scope}[0] === '${tag}' && document.querySelector('.history-row code')?.textContent === '${'d'.repeat(12)}'`))
  assert.deepEqual(await evalPage(lastHistory), { id: 'fixture-repo', offset: 0,
    branch: { name: tag, revision: 'd'.repeat(40) } })
  await click(t('选择标签…', 'Select tag…'), '.history button')
  await until(() => evalPage(`${disabled} && !document.querySelector('.git-references [role=alert]')`))
  await close()
  await click(t('全部提交', 'All history'), '.history button')
  await until(() => evalPage(`${scope}.length === 0 && !${lastHistory}.branch`))
  await click(t('版本变更', 'Changes'), '.toolbar button')
}

async function checkGitIgnore({ t, click, evalPage }) {
  const file = 'untracked[1].txt'
  const dialog = `document.querySelector('dialog[open] .confirmation')`
  const executions = `window.smokeCalls.filter(([method]) => method === 'execute_write').length`
  const before = await evalPage(executions)
  await evalPage(`document.querySelector('.change-row input[aria-label="${file}"]').click()`)
  for (const local of [false, true]) {
    await click(local ? t('仅在本地忽略…', 'Ignore locally…') : t('添加到 .gitignore…', 'Add to .gitignore…'))
    await until(() => evalPage(`!!${dialog}`))
    assert.deepEqual(await evalPage(`window.smokeCalls.filter(([method]) => method === 'prepare_write').at(-1)[1]`), {
      id: 'fixture-repo', action: { type: 'gitIgnore', paths: [file], local },
    })
    assert.equal(await evalPage(`${dialog}.querySelector('p code').textContent`), local ? '.git/info/exclude' : '.gitignore')
    assert(await evalPage(`${dialog}.innerText.includes('${file}')`))
    assert.equal(await evalPage(executions), before)
    await click(local ? t('确认执行', 'Confirm operation') : t('取消', 'Cancel'), 'dialog[open] .dialog-actions button')
    await until(() => evalPage(`!${dialog}`))
  }
  assert.equal(await evalPage(executions), before + 1)
}

async function checkWorktreeCreation({ t, click, evalPage }) {
  const dialog = `document.querySelector('dialog[open]')`
  const calls = method => evalPage(`window.smokeCalls.filter(([method]) => method === '${method}').map(([, args]) => args)`)
  await click('Git', '.menu-bar button')
  await click(t('分支、远端引用与标签…', 'Branches, remote references and tags…'))
  await click(t('检出为工作树…', 'Check out as worktree…'), '.git-references .reference-row button')
  await evalPage('window.choosingWorktree = true')
  await click(t('选择目录…', 'Choose directory…'), 'dialog[open] button')
  await click(t('审阅此目标', 'Review this destination'), 'dialog[open] button')
  const reference = { name: 'refs/heads/main', revision: 'a'.repeat(40) }
  assert.deepEqual(await calls('prepare_git_creation'), [{ pageId: 'worktree-target',
    action: { type: 'worktree', repositoryId: 'fixture-repo', reference } }])
  const confirm = t('确认检出', 'Confirm checkout')
  await until(() => evalPage(`${dialog}?.innerText.includes(${JSON.stringify(confirm)})`))
  const approval = await evalPage(`${dialog}.innerText`)
  for (const field of ['C:/fixture/repo', 'C:/other/new worktree', reference.name, reference.revision,
    t('分离 HEAD', 'Detached HEAD')]) assert(approval.includes(field), field)
  assert.deepEqual(await calls('execute_git_creation'), [])
  await click(confirm, 'dialog[open] button')
  await until(() => evalPage(`document.querySelectorAll('.git-worktrees li').length === 3`))
  assert.deepEqual(await calls('execute_git_creation'), [{ approvalId: 'approved-worktree' }])
  assert.equal(await evalPage(`${dialog}.querySelector('[role=status]').textContent`),
    t('已创建工作树', 'Worktree created') + ' · C:/other/new worktree')
  assert(await evalPage(`document.querySelector('.git-worktrees li:last-child').innerText.includes('C:/other/new worktree')`))
  await evalPage(`${dialog}.querySelector('header button').click(); window.choosingWorktree = false`)
  await until(() => evalPage(`!${dialog}`))
}

async function checkPaths({ t, click, evalPage, send }) {
  const row = path => `document.querySelector('.change-row button[title="${path}"]')`
  const dialog = `document.querySelector('.path-dialog[open]')`
  const relative = t('复制相对路径', 'Copy relative paths')
  const full = t('复制完整路径', 'Copy full paths')
  const pathAction = text => click(text, '.path-dialog[open] button')
  const escape = async () => {
    await send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Escape', code: 'Escape', windowsVirtualKeyCode: 27 })
    await send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Escape', code: 'Escape', windowsVirtualKeyCode: 27 })
    await until(() => evalPage(`!${dialog}`))
  }
  const key = (path, modifiers) => evalPage(`!${row(path)}.dispatchEvent(new KeyboardEvent('keydown',
    { key: 'c', bubbles: true, cancelable: true, ${modifiers} }))`)
  const expected = []
  const copied = async value => {
    expected.push(value)
    await until(() => evalPage(`!${dialog}`))
    assert.deepEqual(await evalPage('window.copiedPaths'), expected)
  }
  await until(() => evalPage(`!!${row('working.txt')}`))
  assert(await evalPage(`!${row('working.txt')}.dispatchEvent(new MouseEvent('contextmenu', {bubbles:true, cancelable:true}))`))
  await until(() => evalPage(`!!${dialog}`))
  await pathAction(relative)
  await copied('working.txt')
  for (const path of ['src/示例.txt', 'working.txt']) {
    await evalPage(`document.querySelector('.change-row input[aria-label="${path}"]').click()`)
  }
  assert(await key('working.txt', 'ctrlKey:true, shiftKey:true'))
  await copied('C:\\fixture\\repo\\working.txt\r\nC:\\fixture\\repo\\src\\示例.txt')
  assert(await key('src/extra.txt', 'metaKey:true'))
  await copied('src/extra.txt')
  assert(await key('index.txt', 'ctrlKey:true'))
  await copied('index.txt')
  await evalPage(`document.querySelector('.folder-actions .path-trigger').click()`)
  await until(() => evalPage(`!!${dialog}`))
  await pathAction(full)
  await copied('C:\\fixture\\repo\\src')
  await evalPage(`window.getSelection().selectAllChildren(${row('working.txt')})`)
  assert.equal(await key('working.txt', 'ctrlKey:true'), false)
  await evalPage(`window.getSelection().removeAllRanges(); window.denyCopy = true`)
  assert(await key('working.txt', 'ctrlKey:true'))
  await until(() => evalPage(`!!document.querySelector('.path-dialog[open] [role=alert]')`))
  await escape()
  assert(await evalPage(`document.activeElement === ${row('working.txt')}.nextElementSibling`))
  await evalPage('window.denyCopy = false')
  assert.deepEqual(await evalPage('window.copiedPaths'), expected)
  assert.equal(await evalPage(`window.smokeCalls.filter(([method]) => method === 'prepare_write').length`), 1)
  assert.equal(await evalPage(`window.smokeCalls.some(([method]) => method === 'repository_diff')`), false)

  const executions = `window.smokeCalls.filter(([method]) => method === 'execute_write').length`
  const before = await evalPage(executions)
  for (const [file, type, source] of [['working.txt', 'stage', 'worktree'], ['index.txt', 'unstage', 'index']]) {
    await evalPage(`${row(file)}.click()`)
    await until(() => evalPage(`window.smokeCalls.some(([method, args]) => method === 'repository_diff' &&
      args.source.type === '${source}' && args.source.path === '${file}')`))
    await evalPage(`${row(file)}.dispatchEvent(new MouseEvent('dblclick', { bubbles:true }))`)
    await until(() => evalPage(`!!document.querySelector('dialog[open] .confirmation')`))
    assert.deepEqual(await evalPage(`window.smokeCalls.filter(([method]) => method === 'prepare_write').at(-1)[1].action`),
      { type, paths: [file] })
    await click(t('取消', 'Cancel'), 'dialog[open] .dialog-actions button')
    await until(() => evalPage(`!document.querySelector('dialog[open]')`))
  }
  assert.equal(await evalPage(executions), before)
  for (const repo of ['repo', 'svn']) {
    if (repo === 'svn') {
      await evalPage(`document.querySelector('.repository-tabs button[title="C:/fixture/svn"]').click()`)
      await until(() => evalPage(`!!${row('svn.txt')}`))
      assert(await key('svn.txt', 'metaKey:true, shiftKey:true'))
      await copied('C:\\fixture\\svn\\svn.txt')
    }
    await click(t('全部提交', 'History'), '.toolbar button')
    await until(() => evalPage(`!!document.querySelector('.history-row')`))
    await click(t('详情…', 'Details…'), '.history-row button')
    const trigger = `document.querySelector('dialog[open] .reference-row .path-trigger')`
    await until(() => evalPage(`!!${trigger}`))
    await evalPage(`${trigger}.click()`)
    await until(() => evalPage(`!!${dialog}`))
    await escape()
    assert(await evalPage(`!!${trigger} && document.activeElement === ${trigger}`),
      await evalPage(`JSON.stringify({dialogs:document.querySelectorAll('dialog[open]').length, focus:document.activeElement?.outerHTML.slice(0,120), trigger:!!${trigger}})`))
    await evalPage(`${trigger}.click()`)
    await until(() => evalPage(`!!${dialog}`))
    await pathAction(full)
    await copied(`C:\\fixture\\${repo}\\old\\previous.txt`)
    await evalPage(`document.querySelector('dialog[open] > header button').click()`)
    await click(t('版本变更', 'Changes'), '.toolbar button')
  }
  assert.equal(await evalPage(`window.smokeCalls.filter(([method]) => method === 'prepare_write').length`), 3)
  assert.equal(await evalPage(executions), before)
}

async function checkSvnLists({ t, click, evalPage }) {
  const writes = `window.smokeCalls.filter(([m]) => ['prepare_write', 'execute_write'].includes(m)).length`
  const before = await evalPage(writes)
  await click('SVN', '.menu-bar button')
  await click(t('查看变更列表…', 'View changelists…'))
  const rows = `document.querySelectorAll('.svn-lists .reference-row code')`
  await until(() => evalPage(`${rows}.length === 2`))
  assert.deepEqual(await evalPage(`window.smokeCalls.filter(([m]) => m === 'svn_changelists').at(-1)[1]`), { id: 'fixture-svn' })
  assert.equal(await evalPage(`document.querySelector('.svn-lists option').textContent`), '<review> & verify (2)')
  const colors = await evalPage(`Array.from(document.querySelectorAll('.svn-lists select, .svn-lists option'), el => {
    const style = getComputedStyle(el)
    return [style.color, style.backgroundColor]
  })`)
  for (const [fg, bg] of colors) assert(contrastRatio(fg, bg) >= 4.5)
  await evalPage(`(() => {
    const input = document.querySelector('.svn-lists input[type=search]')
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(input, 'CLEAN')
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })()`)
  await until(() => evalPage(`${rows}.length === 1`))
  assert.equal(await evalPage(`${rows}[0].textContent`), 'src/clean & 说明.txt')
  await evalPage(`document.querySelector('.svn-lists .path-trigger').click()`)
  await click(t('复制相对路径', 'Copy relative paths'), '.path-dialog[open] button')
  await until(() => evalPage(`!document.querySelector('.path-dialog[open]')`))
  assert.equal(await evalPage('window.copiedPaths.at(-1)'), 'src/clean & 说明.txt')
  await evalPage(`(() => {
    const list = document.querySelector('.svn-lists select')
    list.selectedIndex = 1
    list.dispatchEvent(new Event('change', { bubbles: true }))
  })()`)
  await until(() => evalPage(`${rows}.length === 150`))
  assert.equal(await evalPage(`document.querySelector('.svn-lists input').value`), '')
  await click(t('显示更多', 'Show more'), '.svn-lists button')
  await until(() => evalPage(`${rows}.length === 151`))
  await evalPage(`document.querySelector('dialog[open] > header button').click()`)
  await until(() => evalPage(`!document.querySelector('dialog[open]')`))
  assert.equal(await evalPage(writes), before)
}

async function checkSvnReview({ t, click, evalPage }) {
  const executions = `window.smokeCalls.filter(([method]) => method === 'execute_write').length`
  const before = await evalPage(executions)
  const prepare = async () => {
    await click('SVN', '.menu-bar button')
    await click(t('更新整个 SVN 工作副本…', 'Update entire SVN working copy…'))
    await until(() => evalPage(`!!document.querySelector('dialog[open] input[name=target]')`))
    await evalPage(`document.querySelector('dialog[open] input[name=target]').value = '43'`)
    await click(t('审阅整个工作副本的更新…', 'Review entire working copy update…'), 'dialog[open] button')
    await until(() => evalPage(`!!window.finishReview && !document.querySelector('dialog[open]')`))
    assert.deepEqual(await evalPage(`window.smokeCalls.filter(([m]) => m === 'prepare_write').at(-1)[1]`),
      { id: 'fixture-svn', action: { type: 'svnUpdateWorkingCopy', target: '43' } })
  }
  for (const fail of [false, true]) {
    await prepare()
    for (const name of ['repo', 'svn']) {
      const tab = `document.querySelector('.repository-tabs button[title="C:/fixture/${name}"]')`
      await evalPage(`${tab}.click()`)
      await until(() => evalPage(`${tab}.getAttribute('aria-pressed') === 'true'`))
    }
    await evalPage(`window.finishReview(${fail})`)
    await until(() => evalPage(`!!document.querySelector('.toolbar button:last-child:enabled')`))
    assert.equal(await evalPage(`!!document.querySelector('dialog[open]')`), false)
  }
  await prepare()
  await evalPage('window.finishReview(true)')
  const error = `document.querySelector('dialog[open] [role=alert]')?.textContent`
  await until(() => evalPage(error))
  assert.equal(await evalPage(error), t('SVN 仓库身份或修订已变化，请重新审阅。', 'The SVN repository identity or revision changed'))
  assert.equal(await evalPage(executions), before)
}

async function until(probe, attempts = 160) {
  for (let attempt = 0; attempt < attempts; attempt++) {
    const value = await probe()
    if (value) return value
    await delay(50)
  }
  throw new Error(`Timed out: ${probe}`)
}

function contrastRatio(left, right) {
  const luminance = color => color.match(/\d+/g).slice(0, 3).map(Number)
    .map(value => value / 255)
    .map(value => value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4)
    .reduce((sum, value, index) => sum + value * [0.2126, 0.7152, 0.0722][index], 0)
  const first = luminance(left)
  const second = luminance(right)
  return (Math.max(first, second) + 0.05) / (Math.min(first, second) + 0.05)
}
