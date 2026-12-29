import type { WriteApproval } from './protocol'

type Translate = (chinese: string, english: string) => string

export function HistoricalRestoreConfirmation({ approval, t }: {
  approval: WriteApproval & { action: Extract<WriteApproval['action'], { type: 'restoreHistoricalFile' }> }
  t: Translate
}) {
  const message = approval.restoreMode === 'createUntracked'
    ? t('HEAD 中已删除，将在安全的已有父目录中排他新建未跟踪工作文件。索引保持不变，若路径被忽略，Git 可能不会在未跟踪列表中显示。',
      'The file is absent from HEAD. Create a new untracked working file exclusively in its existing safe parent directory. The index remains unchanged. An ignored path may not appear in Git’s untracked list.')
    : approval.restoreMode === 'recreateTracked'
      ? t('工作树中删除但仍由 HEAD 跟踪，将在安全的已有父目录中排他重建已跟踪工作文件。索引保持不变。',
        'The file is tracked by HEAD but deleted from the worktree. Recreate the tracked working file exclusively in its existing safe parent directory. The index remains unchanged.')
      : t('改写已有工作文件为历史版本，保持未暂存状态。索引和 HEAD 保持不变。',
        'Rewrite the existing working file with the historical version and keep it unstaged. The index and HEAD remain unchanged.')
  return <>
    <p>{message}</p>
    <p><code>{approval.action.path}</code></p>
    <p>{t('来源提交', 'Source commit')} <code>{approval.action.source}</code></p>
    <p>SHA-256 <code>{approval.action.sha256}</code></p>
  </>
}
