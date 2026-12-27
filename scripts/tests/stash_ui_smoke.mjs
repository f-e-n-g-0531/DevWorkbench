import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { readFile } from 'node:fs/promises'
import { createServer } from 'node:http'
import { resolve } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'

assert(process.argv[2], 'Usage: node scripts/tests/stash_ui_smoke.mjs <Chromium executable>')
const root = resolve('dist')
const server = createServer(async (req, res) => {
  const { pathname, searchParams } = new URL(req.url, 'http://127.0.0.1')
  if (pathname !== '/' && !/^\/assets\/[\w.-]+\.(js|css)$/.test(pathname)) {
    res.writeHead(404).end()
    return
  }
  const file = pathname === '/' ? 'index.html' : pathname.slice(1)
  res.setHeader('content-type', file.endsWith('.html') ? 'text/html' : file.endsWith('.css') ? 'text/css' : 'text/javascript')
  const contents = await readFile(resolve(root, file))
  if (pathname === '/') {
    const preferences = searchParams.get('language') === 'en-US' ? '"light","en-US"' : '"dark","zh-CN"'
    res.end(contents.toString('utf8').replace('<head>', `<head><script>(${mock.toString()})(${preferences})</script>`))
  } else res.end(contents)
})
await new Promise(ready => server.listen(0, '127.0.0.1', ready))

const browser = spawn(process.argv[2], [
  '--headless', '--disable-gpu', '--disable-background-networking', '--no-first-run',
  '--remote-debugging-address=127.0.0.1', '--remote-debugging-port=0',
  '--window-size=1280,800', `--user-data-dir=${resolve('artifacts/stash-ui-smoke')}`, 'about:blank',
], { windowsHide: true })
let diagnostics = ''
browser.stderr.on('data', chunk => { diagnostics += chunk })
let ws
try {
  const endpoint = await until(() => diagnostics.match(/DevTools listening on ws:\/\/(127\.0\.0\.1:\d+)/)?.[1])
  const [page] = await (await fetch(`http://${endpoint}/json/list`)).json()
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
      assert(await evalPage(`(() => {
        const button = Array.from(document.querySelectorAll(${JSON.stringify(selector)})).find(b => b.textContent.trim() === ${JSON.stringify(text)})
        if (!button || button.disabled) return false
        button.click()
        return true
      })()`), text)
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
  }
  await checkTheme({ language: 'zh-CN', theme: 'dark', menu: '贮藏…', open: 'Git 贮藏',
    action: '弹出…', dialog: '弹出 Git 贮藏', cancel: '取消', actionType: 'popStash' })
  await checkTheme({ language: 'en-US', theme: 'light', menu: 'Stashes…', open: 'Git stashes',
    action: 'Apply…', dialog: 'Apply Git stash', confirm: 'Confirm operation', actionType: 'applyStash' })
} catch (error) {
  console.error(diagnostics)
  throw error
} finally {
  ws?.close()
  browser.kill()
  server.close()
}

function mock(theme, language) {
  window.smokeCalls = []
  window.__TAURI_INTERNALS__ = { invoke: async (method, args) => {
    window.smokeCalls.push([method, args])
    const repository = { id: 'fixture-repo', kind: 'git', name: 'fixture', path: 'C:/fixture/repo' }
    const status = { branch: 'main', version: 'a'.repeat(40),
      changes: [{ path: 'working.txt', index: ' ', worktree: 'M', untracked: false, conflicted: false }] }
    if (method === 'preferences') return { theme, language }
    if (method === 'workspace_state') return { current: { id: 'ws', path: 'C:/fixture', availability: 'available', depth: 1 },
      repositories: [repository], recent: [], scanLimited: false }
    if (method === 'repository_status') return status
    if (method === 'git_stashes') return [{ entry: 0, revision: 'b'.repeat(40), base: status.version,
      snapshot: 'c'.repeat(64), subject: 'fixture stash' }]
    if (method === 'prepare_write') return { id: 'approved-stash', repositoryId: repository.id, repository: repository.path,
      action: args.action, version: status.version, branch: status.branch, patch: null, affectedPaths: ['touched.txt'] }
    if (method === 'execute_write') return
    throw new Error(`Unexpected fixture command: ${method}`)
  } }
}

async function until(probe) {
  for (let attempt = 0; attempt < 160; attempt++) {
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
