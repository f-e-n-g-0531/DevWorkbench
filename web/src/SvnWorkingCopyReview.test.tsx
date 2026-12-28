import { renderToStaticMarkup } from 'react-dom/server'
import { expect, it } from 'vitest'
import type { SvnWorkingCopyPlan } from './protocol'
import { SvnWorkingCopyReview } from './RepositoryPanel'

it('shows both fixed revisions, scope and deletion risk in both languages', () => {
  const plan: SvnWorkingCopyPlan = {
    currentUrl: 'file:///fixture/trunk',
    currentRevision: '2',
    targetUrl: 'file:///fixture/branches/review',
    targetRevision: '17',
    changes: [
      { path: 'retired.txt', kind: 'file', operation: 'deleted', properties: false },
      { path: '.', kind: 'dir', operation: 'modified', properties: true },
    ],
  }
  const english = renderToStaticMarkup(<SvnWorkingCopyReview plan={plan} t={(_, value) => value}/>)
  const chinese = renderToStaticMarkup(<SvnWorkingCopyReview plan={plan} t={value => value}/>)
  for (const content of [english, chinese]) {
    expect(content).toContain('file:///fixture/trunk</code> · r2')
    expect(content).toContain('file:///fixture/branches/review</code> · r17')
    expect(content).toContain('<code>retired.txt</code>')
  }
  expect(english).toContain('Delete')
  expect(english).toContain('Properties')
  expect(english).toContain('Listed tracked deletions are removed from disk.')
  expect(chinese).toContain('删除')
  expect(chinese).toContain('属性')
  expect(chinese).toContain('已跟踪的删除项会从磁盘移除。')
})
