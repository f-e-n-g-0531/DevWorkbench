import { renderToStaticMarkup } from 'react-dom/server'
import { expect, it } from 'vitest'
import { HistoricalRestoreConfirmation } from './HistoricalRestoreConfirmation'
import type { RestoreHistoricalFileAction } from './protocol'

const english = (_: string, value: string) => value
const chinese = (value: string) => value
const action: RestoreHistoricalFileAction = {
  type: 'restoreHistoricalFile', path: 'src/removed.bin', source: 'a'.repeat(40), sha256: 'b'.repeat(64),
}

it('renders all historical restore modes with explicit bilingual review text', () => {
  const expected = [
    ['rewriteExisting', 'Rewrite the existing working file', '改写已有工作文件'],
    ['recreateTracked', 'tracked by HEAD but deleted from the worktree', '仍由 HEAD 跟踪'],
    ['createUntracked', 'absent from HEAD', 'HEAD 中没有此文件'],
  ] as const
  for (const [mode, englishText, chineseText] of expected) {
    const en = renderToStaticMarkup(<HistoricalRestoreConfirmation action={action} mode={mode} t={english}/>)
    const zh = renderToStaticMarkup(<HistoricalRestoreConfirmation action={action} mode={mode} t={chinese}/>)
    expect(en).toContain(englishText)
    expect(zh).toContain(chineseText)
    expect(en.includes('original bytes')).toBe(mode !== 'rewriteExisting')
    expect(zh.includes('路径被忽略')).toBe(mode === 'createUntracked')
    for (const text of [en, zh]) {
      expect(text).toContain(action.path)
      expect(text).toContain(action.source)
      expect(text).toContain(action.sha256)
    }
  }
})
