import { renderToStaticMarkup } from 'react-dom/server'
import { expect, it, vi } from 'vitest'
import { App } from './App'
import { GitCreationConfirmation, GitCreationPanel, gitCreationLogLabel } from './GitCreationPanel'
import type { GitCreationReview } from './protocol'

const english = (_: string, value: string) => value
const chinese = (value: string) => value
const noop = () => {}

it('shows Git creation entry points in an empty workspace and starts without confirmation', () => {
  const app = renderToStaticMarkup(<App/>)
  expect(app).toContain('尚未打开工作区')
  expect(app).toContain('初始化 Git 仓库')
  expect(app).toContain('克隆 Git 仓库')
  const clone = renderToStaticMarkup(<GitCreationPanel operation="clone" busy={false}
    onBusy={noop} onClose={noop} onCreated={noop} t={english}/>)
  expect(clone).toContain('Credential-free HTTPS')
  expect(clone).toContain('Local bare repository')
  expect(clone).toContain('Choose parent directory…')
  expect(clone).not.toContain('Confirm clone')
})

it('shows the fixed destination and source before confirmation in both languages', () => {
  const approval: GitCreationReview = {
    id: 'opaque-review', operation: 'clone', expiresInSeconds: 120,
    destination: '/fixture/project',
    source: { type: 'https', url: 'https://example.invalid/project.git' },
  }
  const confirm = vi.fn()
  for (const translate of [english, chinese]) {
    const html = renderToStaticMarkup(<GitCreationConfirmation review={approval} busy={false}
      onBack={noop} onConfirm={confirm} t={translate}/>)
    expect(html).toContain(approval.destination)
    expect(html).toContain('https://example.invalid/project.git')
    expect(html).toContain(translate('确认克隆', 'Confirm clone'))
    expect(html).toContain('120')
    expect(html).not.toContain(approval.id)
  }
  expect(confirm).not.toHaveBeenCalled()
  expect(gitCreationLogLabel('gitCloneTimedOut', chinese)).toBe('克隆 Git 仓库超时')
})
