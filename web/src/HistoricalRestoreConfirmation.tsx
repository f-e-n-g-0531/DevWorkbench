import type { RestoreHistoricalFileAction, WriteApproval } from './protocol'

export function HistoricalRestoreConfirmation({ action, mode, t }: {
  action: RestoreHistoricalFileAction
  mode: NonNullable<WriteApproval['restoreMode']>
  t: (chinese: string, english: string) => string
}) {
  const message = mode === 'createUntracked'
    ? t('HEAD 中没有此文件。将在原目录新建未跟踪文件，不覆盖已有文件。若路径被忽略，Git 可能不会列出它。',
      'The file is absent from HEAD. Create an untracked file in the original directory without overwriting any file. Git may not list it if the path is ignored.')
    : mode === 'recreateTracked'
      ? t('工作树中已删除此文件，但它仍由 HEAD 跟踪。将在原目录重建文件，不覆盖已有文件。',
        'The file is tracked by HEAD but deleted from the worktree. Recreate it in the original directory without overwriting any file.')
      : t('将用历史版本改写已有工作文件。', 'Rewrite the existing working file with the historical version.')
  return <>
    <p>{message} {t('索引和 HEAD 保持不变。', 'The index and HEAD remain unchanged.')}</p>
    {mode !== 'rewriteExisting' && <p>{t('直接写入历史文件的原始字节，不转换换行符或恢复可执行权限。',
      'Write the original bytes without converting line endings or restoring executable permissions.')}</p>}
    <p><code>{action.path}</code></p>
    <p>{t('来源提交', 'Source commit')} <code>{action.source}</code></p>
    <p>SHA-256 <code>{action.sha256}</code></p>
  </>
}
