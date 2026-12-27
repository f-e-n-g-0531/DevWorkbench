import { useEffect, useState, type FormEvent } from 'react'
import { api, type AiApproval, type AiResult, type AiSettings, type AiScope, type ReviewPath, type TaskPage,
  type Repository } from './protocol'

type Translate = (zh: string, en: string) => string

export function AiPanel({ workspaceId, repositoryId, repositories, reviewPaths, comparison, t, onError, onExport }: {
  workspaceId: string; repositoryId?: string; repositories: Repository[]; reviewPaths: ReviewPath[];
  comparison?: Extract<AiScope, { type: 'historicalReview' }>;
  t: Translate; onError: (error: unknown) => void; onExport: (workspaceId: string, id: string) => void
}) {
  const [tab, setTab] = useState<'review' | 'report' | 'settings' | 'history'>('review')
  const [configuration, setConfiguration] = useState<AiSettings | null>(null)
  const [hasToken, setHasToken] = useState(false)
  const [models, setModels] = useState<string[]>([])
  const [model, setModel] = useState('')
  const [approval, setApproval] = useState<AiApproval | null>(null)
  const [history, setHistory] = useState<AiResult[]>([])
  const [output, setOutput] = useState<string[]>([])
  const [outputId, setOutputId] = useState('')
  const [busy, setBusy] = useState(false)
  const [running, setRunning] = useState<string | null>(null)
  const [pausing, setPausing] = useState(false)
  const [message, setMessage] = useState('')
  const [exclusions, setExclusions] = useState({ review: '', report: '' })
  const [projects, setProjects] = useState([{ repositoryId: repositoryId ?? '', base: '', target: '' }])
  const [capturePage, setCapturePage] = useState<TaskPage | null>(null)
  const [captureCursors, setCaptureCursors] = useState<string[]>([])
  const [selectedCaptures, setSelectedCaptures] = useState<string[]>([])
  const captureBefore = captureCursors.at(-1)
  const savedCaptures = capturePage?.tasks.filter(task => task.state === 'succeeded' && task.evidenceId) ?? []

  async function run(action: () => Promise<void>) {
    if (busy) return
    setBusy(true)
    try { await action() } catch (error) { onError(error) }
    finally { setBusy(false) }
  }

  async function loadConfiguration() {
    const next = await api.aiConfiguration()
    setConfiguration(next.settings)
    setHasToken(next.hasToken)
    setModel(next.settings?.model ?? '')
  }

  useEffect(() => { void loadConfiguration().catch(onError) }, [])
  useEffect(() => {
    if (tab !== 'report') return
    let live = true
    void api.tasks(workspaceId, captureBefore).then(page => {
      if (live) setCapturePage(page)
    }, error => { if (live) onError(error) })
    return () => { live = false }
  }, [tab, workspaceId, captureBefore])

  function moveCaptures(next?: string) {
    setCapturePage(null)
    setCaptureCursors(previous => next ? [...previous, next] : previous.slice(0, -1))
  }

  function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const fields = new FormData(event.currentTarget)
    const token = String(fields.get('token') ?? '')
    const clear = fields.get('clear') === 'on'
    const value: AiSettings = {
      endpoint: String(fields.get('endpoint')), model,
      protocol: fields.get('protocol') as AiSettings['protocol'],
      contextTokens: Number(fields.get('context')), outputTokens: Number(fields.get('output')),
    }
    const form = event.currentTarget
    void run(async () => {
      await api.saveAiConfiguration(value, clear ? '' : token || null)
      const tokenInput = form.elements.namedItem('token') as HTMLInputElement
      tokenInput.value = ''
      await loadConfiguration()
      setMessage(t('已保存配置', 'Configuration saved'))
    })
  }

  function prepare(scope: AiScope) {
    setMessage('')
    setOutput([])
    setOutputId('')
    void run(async () => {
      const rules = scope.type === 'evidenceReport' ? [] :
        exclusions[scope.type === 'report' ? 'report' : 'review'].split('\n').map(line => line.trim()).filter(Boolean)
      setApproval(await api.prepareAi(workspaceId, scope, rules))
    })
  }

  function exclusionField(scope: 'review' | 'report') {
    return <>
      <label className="field">{t('排除规则（每行一项）', 'Exclusions (one per line)')}
        <textarea rows={3} value={exclusions[scope]} onChange={event =>
          setExclusions(previous => ({ ...previous, [scope]: event.target.value }))}/>
      </label>
      <button type="button" disabled={busy} onClick={() => void run(async () => {
        const rules = await api.legacyExclusions(workspaceId, scope)
        setExclusions(previous => ({
          ...previous,
          [scope]: [...new Set([...previous[scope].split('\n').map(line => line.trim()).filter(Boolean), ...rules])].join('\n'),
        }))
        setMessage(rules.length ? t('已添加旧版排除规则', 'Legacy exclusions added') :
          t('旧版配置未启用排除规则', 'The legacy configuration has no active exclusions'))
      })}>{t('读取此工作区的旧版排除规则', 'Load legacy exclusions from this workspace')}</button>
    </>
  }

  function confirm() {
    if (!approval || busy) return
    const id = approval.id
    setApproval(null)
    setRunning(id)
    setPausing(false)
    void run(async () => {
      try {
        const result = await api.executeAi(id)
        setOutput(result.parts)
        setOutputId(result.id)
        setMessage(result.paused
          ? t('已暂停。再次核对相同范围可继续。', 'Paused. Review the same scope to resume.')
          : result.incomplete
            ? t('请求中断。以相同配置和范围再次准备，可从未成功的批次继续。', 'Request interrupted. Prepare the same scope and settings to resume.')
            : t('已完成', 'Completed'))
      } finally { setRunning(null) }
    })
  }

  async function pause(id: string) {
    setPausing(true)
    try { await api.pauseAi(id) }
    catch (error) { setPausing(false); onError(error) }
  }

  function setProject(index: number, key: 'repositoryId' | 'base' | 'target', value: string) {
    setProjects(previous => previous.map((project, current) => current === index ? { ...project, [key]: value } : project))
  }

  if (approval) return <div className="ai-panel">
    <h3>{t('确认发送原始差异', 'Confirm sending raw differences')}</h3>
    <dl>
      <dt>{t('接收方', 'Recipient')}</dt><dd>{approval.endpoint}</dd>
      <dt>{t('模型', 'Model')}</dt><dd>{approval.model}</dd>
      <dt>{t('批次 / 估算 Token / 字节', 'Batches / estimated tokens / bytes')}</dt>
      <dd>{approval.batches} / {approval.estimatedTokens} / {approval.bytes}</dd>
      <dt>{t('已完成批次', 'Previously completed batches')}</dt><dd>{approval.completedBatches}</dd>
    </dl>
    <ul>{approval.scope.map((item, index) => <li key={index}>{item}</li>)}</ul>
    {approval.payloads.map((payload, index) => <details key={index}>
      <summary>{t('查看发送原文', 'View outgoing text')} {index + 1}</summary><pre>{payload}</pre>
    </details>)}
    <div className="dialog-actions"><button onClick={() => {
      setApproval(null)
      void api.pauseAi(approval.id).catch(onError)
    }}>{t('取消', 'Cancel')}</button>
      <button className="primary" onClick={confirm}>{t('确认向该服务发送', 'Send to this service')}</button></div>
  </div>

  return <div className="ai-panel">
    <div className="actions">
      <button disabled={busy} aria-pressed={tab === 'review'} onClick={() => setTab('review')}>{t('代码审查', 'Code review')}</button>
      <button disabled={busy} aria-pressed={tab === 'report'} onClick={() => setTab('report')}>{t('代码报告', 'Code report')}</button>
      <button disabled={busy} aria-pressed={tab === 'settings'} onClick={() => setTab('settings')}>{t('AI 配置', 'AI settings')}</button>
      <button disabled={busy} aria-pressed={tab === 'history'} onClick={() => {
        setTab('history')
        void run(async () => { setHistory(await api.aiHistory(workspaceId)) })
      }}>{t('历史', 'History')}</button>
    </div>
    {tab === 'review' && <>
      <p>{reviewPaths.length} {t('个所选文件', 'selected files')}</p>
      {exclusionField('review')}
      <button disabled={!repositoryId || !reviewPaths.length || busy} onClick={() => {
        if (repositoryId) prepare({ type: 'review', repositoryId, paths: reviewPaths })
      }}>{t('预览审查范围', 'Preview review scope')}</button>
      {comparison && <>
        <p><code>{comparison.base} → {comparison.target}</code>{comparison.path && <> · <code>{comparison.path}</code></>}</p>
        <button disabled={busy} onClick={() => prepare(comparison)}>{t('预览历史比较审查范围', 'Preview historical review scope')}</button>
      </>}
    </>}
    {tab === 'report' && <>
      <form onSubmit={event => { event.preventDefault(); prepare({ type: 'report', projects }) }}>
      {projects.map((project, index) => <fieldset key={index}>
        <label className="field">{t('项目', 'Project')}<select value={project.repositoryId}
          onChange={event => setProject(index, 'repositoryId', event.target.value)} required>
          <option value="" disabled>{t('选择仓库', 'Select repository')}</option>
          {repositories.map(repo => <option key={repo.id} value={repo.id}>{repo.name}</option>)}
        </select></label>
        <label className="field">{t('基线 A', 'Base A')}<input value={project.base} required
          onChange={event => setProject(index, 'base', event.target.value)}/></label>
        <label className="field">{t('目标 B', 'Target B')}<input value={project.target} required
          onChange={event => setProject(index, 'target', event.target.value)}/></label>
        {projects.length > 1 && <button type="button" onClick={() => setProjects(previous => previous.filter((_, i) => i !== index))}>
          {t('移除项目', 'Remove project')}</button>}
      </fieldset>)}
      <button type="button" disabled={projects.length >= 12} onClick={() => setProjects(previous => [...previous, {
        repositoryId: '', base: '', target: '',
      }])}>{t('添加项目', 'Add project')}</button>
      {exclusionField('report')}
      <button className="primary" disabled={busy}>{t('采集并核对差异', 'Capture and review scope')}</button>
      </form>
      <fieldset><legend>{t('复用已采集证据', 'Reuse captured evidence')}</legend>
        {!capturePage && <p role="status">{t('正在读取采集记录…', 'Reading capture records…')}</p>}
        {capturePage && !savedCaptures.length && <p>{t('此页没有完成的采集', 'No completed captures on this page')}</p>}
        {savedCaptures.map(task => {
          const id = task.evidenceId ?? ''
          const checked = selectedCaptures.includes(id)
          return <label className="field" key={id}>
            <span><input type="checkbox" checked={checked} disabled={busy || (!checked && selectedCaptures.length === 12)}
              onChange={() => setSelectedCaptures(previous => checked ? previous.filter(value => value !== id) : [...previous, id])}/>
            {' '}{new Date((task.finished ?? 0) * 1000).toLocaleString()} · {id.slice(0, 12)}</span>
          </label>
        })}
        <div className="actions">
          {captureCursors.length > 0 && <button disabled={busy} onClick={() => moveCaptures()}>{t('较新任务', 'Newer tasks')}</button>}
          {capturePage?.next && <button disabled={busy} onClick={() => { if (capturePage.next) moveCaptures(capturePage.next) }}>
            {t('较旧任务', 'Older tasks')}</button>}
          <button disabled={busy || selectedCaptures.length === 0} onClick={() => prepare({ type: 'evidenceReport', ids: selectedCaptures })}>
            {t('核对所选证据', 'Review selected evidence')} · {selectedCaptures.length}</button>
        </div>
      </fieldset>
    </>}
    {tab === 'settings' && <form key={configuration?.endpoint ?? 'empty'} onSubmit={save}>
      <label className="field">{t('服务基础地址', 'Service base URL')}
        <input name="endpoint" required type="url" defaultValue={configuration?.endpoint ?? ''}/></label>
      <label className="field">{t('协议', 'Protocol')}
        <select name="protocol" defaultValue={configuration?.protocol ?? 'chatCompletions'}>
          <option value="chatCompletions">OpenAI Chat Completions</option>
          <option value="responses">OpenAI Responses</option>
          <option value="messages">Anthropic Messages</option>
        </select></label>
      <label className="field">{t('模型', 'Model')}<input name="model" required value={model}
        onChange={event => setModel(event.target.value)}/></label>
      {models.length > 0 && <label className="field">{t('模型列表', 'Model list')}
        <select value={models.includes(model) ? model : ''} onChange={event => setModel(event.target.value)}>
          <option value="" disabled>{t('选择模型', 'Choose model')}</option>
          {models.map(item => <option key={item} value={item}>{item}</option>)}
        </select></label>}
      <label className="field">{t('上下文 Token', 'Context tokens')}
        <input name="context" type="number" min="1024" max="512000" required defaultValue={configuration?.contextTokens ?? 32_768}/></label>
      <label className="field">{t('最大输出 Token', 'Maximum output tokens')}
        <input name="output" type="number" min="32" max="16384" required defaultValue={configuration?.outputTokens ?? 2_048}/></label>
      <label className="field">{t('服务 Token', 'Service token')}
        <input name="token" type="password" autoComplete="new-password" placeholder={hasToken ? t('已保存', 'Stored') : ''}/></label>
      {hasToken && <label className="field"><span><input name="clear" type="checkbox"/>{t('移除已存 Token', 'Remove stored token')}</span></label>}
      <div className="actions">
        <button type="button" disabled={busy || !configuration} onClick={() =>
          void run(async () => { setModels(await api.listAiModels()) })}>{t('请求已保存服务的模型列表', 'Request models from saved service')}</button>
        <button className="primary" disabled={busy}>{t('保存', 'Save')}</button>
      </div>
    </form>}
    {tab === 'history' && <div>
      {!history.length && <p>{t('没有已保存结果', 'No saved results')}</p>}
      {history.map(item => <button key={item.id} disabled={busy} onClick={() => {
        void run(async () => {
          setOutput(await api.readAiResult(workspaceId, item.id))
          setOutputId(item.id)
        })
      }}>{item.report ? t('报告', 'Report') : t('审查', 'Review')} · {item.model} · {item.completedBatches}/{item.batches}</button>)}
    </div>}
    {busy && <p role="status">{pausing && running
      ? t('等待当前批次结束', 'Waiting for the current batch') : t('正在处理', 'Working')}</p>}
    {running && <button disabled={pausing} onClick={() => void pause(running)}>
      {t('当前批次结束后暂停', 'Pause after current batch')}</button>}
    {message && <p role="status">{message}</p>}
    {output.length > 0 && <div className="ai-output">
      {outputId && <button disabled={busy} onClick={() => onExport(workspaceId, outputId)}>{t('另存 Markdown…', 'Save Markdown as…')}</button>}
      {output.map((part, index) => <pre key={index}>{part}</pre>)}
    </div>}
  </div>
}
