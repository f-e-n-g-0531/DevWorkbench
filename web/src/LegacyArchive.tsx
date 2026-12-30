import { useEffect, useState } from 'react'
import { api, type ArchivedItem, type ArchivedReport, type ImportMode, type ImportSummary, type Workspace } from './protocol'

type Translate = (zh: string, en: string) => string
const pageSize = 50

export function ImportResult({ mode, summary: s, t }: { mode: ImportMode; summary: ImportSummary; t: Translate }) {
  if (mode === 'gitReferences') return <div className="field" role="status">
    <span>{t(`已导入：固定分支 ${s.gitPins}，隐藏分支 ${s.gitHidden}，展开设置 ${s.gitFolders}。`,
      `Imported — pins: ${s.gitPins}, hidden branches: ${s.gitHidden}, folder settings: ${s.gitFolders}.`)}</span>
    <span>{t(`已跳过：固定分支 ${s.skippedGitPins}，隐藏分支 ${s.skippedGitHidden}，展开设置 ${s.skippedGitFolders}。`,
      `Skipped — pins: ${s.skippedGitPins}, hidden branches: ${s.skippedGitHidden}, folder settings: ${s.skippedGitFolders}.`)}</span>
    <span>{t('已有设置按组保留。重复项、失效引用、默认展开状态和不支持的节点也会跳过。',
      'Existing settings are kept by group. Duplicates, stale references, default folder states and unsupported nodes are also skipped.')}</span>
  </div>
  const changed = (flag: boolean) => flag ? t('已导入', 'imported') : t('保留当前值', 'kept')
  return <div className="field" role="status">
    {s.ai ? t('AI 配置已导入。', 'Imported the AI profile.')
      : s.svn ? t('已将 SVN 账号导入当前项目。', 'Imported the SVN account for this repository.')
      : <>
        {mode === 'profile' && <span>{t(
          `导入 ${s.workspaces} 个工作区，跳过 ${s.skippedWorkspaces} 个。外观与语言：${changed(s.preferences)}；更新渠道：${changed(s.channel)}；窗口布局：${changed(s.window)}。`,
          `Imported ${s.workspaces} workspaces, skipped ${s.skippedWorkspaces}. Appearance and language: ${changed(s.preferences)}. Update channel: ${changed(s.channel)}. Window layout: ${changed(s.window)}.`)}</span>}
        <span>{t(`已归档：文档 ${s.documents}，任务 ${s.tasks}，快照 ${s.snapshots}，证据 ${s.evidence}。跳过重复项 ${s.skippedArtifacts}，未关联快照 ${s.unboundSnapshots}。`,
          `Archived: ${s.documents} documents, ${s.tasks} tasks, ${s.snapshots} snapshots, ${s.evidence} evidence items. Skipped ${s.skippedArtifacts} duplicates and ${s.unboundSnapshots} unbound snapshots.`)}</span>
        <span>{t('归档仅供查阅，不会重放任务或向 AI 发送内容。', 'Archives are read-only. Tasks are not replayed and content is not sent to AI.')}</span>
      </>}
  </div>
}

function Report({ workspaceId, entry, t }: { workspaceId: string; entry: ArchivedItem; t: Translate }) {
  const [report, setReport] = useState<ArchivedReport | null>(null)
  const [error, setError] = useState('')
  useEffect(() => {
    let live = true
    void api.legacyReport(workspaceId, entry.item, entry.sha256).then(
      result => { if (live) setReport(result) },
      reason => { if (live) setError(String(reason)) },
    )
    return () => { live = false }
  }, [workspaceId, entry])
  if (error) return <p className="error-text" role="alert">{error}</p>
  if (!report) return <p role="status">{t('正在校验文档…', 'Verifying document…')}</p>
  return <>
    {report.truncated && <p role="status">{t('仅显示开头最多 512 KiB。', 'Showing only the first 512 KiB or less.')}</p>}
    <pre tabIndex={0}>{report.text}</pre>
  </>
}

function ArchivePage({ workspaceId, offset, changePage, t }: {
  workspaceId: string; offset: number; changePage: (offset: number) => void; t: Translate
}) {
  const [items, setItems] = useState<ArchivedItem[] | null>(null)
  const [error, setError] = useState('')
  const [selected, setSelected] = useState<ArchivedItem | null>(null)
  const labels = { document: t('文档', 'Document'), task: t('任务', 'Task'), snapshot: t('快照', 'Snapshot'), evidence: t('证据', 'Evidence') }
  useEffect(() => {
    let live = true
    void api.legacyArchive(workspaceId, offset).then(
      result => { if (live) setItems(result) },
      reason => { if (live) setError(String(reason)) },
    )
    return () => { live = false }
  }, [workspaceId, offset])
  if (selected) return <>
    <button onClick={() => setSelected(null)}>{t('返回列表', 'Back to list')}</button> <strong>{selected.item}</strong>
    <Report workspaceId={workspaceId} entry={selected} t={t}/>
  </>
  return <>
    <div className="scroll-list">
      {error ? <p role="alert" className="error-text">{error}</p>
        : !items ? <p role="status">{t('正在读取归档…', 'Loading archive…')}</p>
        : !items.length ? <p>{t('没有归档记录。', 'No archived items.')}</p>
        : items.slice(0, pageSize).map(entry => <div className="archive-row" key={`${entry.kind}:${entry.item}`}>
          {labels[entry.kind]} · {entry.kind === 'document'
            ? <button onClick={() => setSelected(entry)}>{entry.item}</button> : entry.item} · {entry.bytes} B
          <code>SHA-256: {entry.sha256}</code>
        </div>)}
    </div>
    <div className="dialog-actions">
      <button disabled={!offset} onClick={() => changePage(offset - pageSize)}>{t('上一页', 'Previous')}</button>
      <span>{t('第 ', 'Page ')}{offset / pageSize + 1}{t(' 页', '')}</span>
      <button disabled={!items || items.length <= pageSize} onClick={() => changePage(offset + pageSize)}>{t('下一页', 'Next')}</button>
    </div>
  </>
}

export function LegacyArchive({ workspace, t }: { workspace: Workspace; t: Translate }) {
  const [offset, setOffset] = useState(0)
  return <section className="repository-panel legacy-archive">
    <strong>{workspace.path}</strong>
    <p>{t('仅文档可打开。任务、快照和证据只显示标识、大小和摘要。', 'Only documents can be opened. Tasks, snapshots and evidence show only IDs, sizes and digests.')}</p>
    <ArchivePage key={offset} workspaceId={workspace.id} offset={offset} changePage={setOffset} t={t}/>
  </section>
}
