import { spawnSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { dirname, resolve } from 'node:path'

const require = createRequire(import.meta.url)
const manifest = require.resolve('@tauri-apps/cli/package.json')
const { bin } = JSON.parse(readFileSync(manifest, 'utf8'))
const args = process.argv.slice(2)

// pnpm consumes the first separator for scripts. Restore it for the documented Cargo suffix.
if (args[0] === 'build' && args.at(-1) === '--locked' && !args.includes('--')) {
  args.splice(args.length - 1, 0, '--')
}

const result = spawnSync(process.execPath, [resolve(dirname(manifest), bin.tauri), ...args], {
  stdio: 'inherit',
  windowsHide: true,
})
if (result.error) throw result.error
process.exitCode = result.status ?? 1
