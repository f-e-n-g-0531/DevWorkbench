import { renderToStaticMarkup } from 'react-dom/server'
import { expect, it } from 'vitest'
import { HistoricalRestoreConfirmation } from './HistoricalRestoreConfirmation'
import type { WriteApproval } from './protocol'

const english = (_: string, value: string) => value
const chinese = (value: string) => value

const approval = (restoreMode: NonNullable<WriteApproval['restoreMode']>): WriteApproval => ({
  id: 'opaque-review', repositoryId: 'git-repository', repository: '/fixture/repository',
  action: { type: 'restoreHistoricalFile', path: 'src/removed.bin', source: 'a'.repeat(40), sha256: 'b'.repeat(64) },
  version: 'HEAD', branch: 'main', patch: null, affectedPaths: ['src/removed.bin'], restoreMode,
})

it('renders all historical restore modes with explicit bilingual review text', () => {
  const expected = [
    ['rewriteExisting', 'Rewrite the existing working file', '改写已有工作文件'],
    ['recreateTracked', 'tracked by HEAD but deleted from the worktree', '仍由 HEAD 跟踪'],
    ['createUntracked', 'absent from HEAD', 'HEAD 中已删除'],
  ] as const
  for (const [mode, englishText, chineseText] of expected) {
    const review = approval(mode)
    expect(renderToStaticMarkup(<HistoricalRestoreConfirmation approval={review} t={english}/>)).toContain(englishText)
    expect(renderToStaticMarkup(<HistoricalRestoreConfirmation approval={review} t={chinese}/>)).toContain(chineseText)
  }
})
