import { useEffect, useState, type FormEvent } from 'react'
import { api, type AiApproval, type AiConfiguration, type AiFinding, type AiOutput, type AiProfile,
  type AiResult, type AiSettings, type AiScope, type ReviewCommit, type ReviewPath, type TaskPage,
  type HistoryItem, type Repository } from './protocol'

type Translate = (zh: string, en: string) => string
type CommitSelection = ReviewCommit & { parents: string[]; subject: string }
const protocolLabels: Record<AiSettings['protocol'], string> = {
  chatCompletions: 'OpenAI-compatible Chat Completions', responses: 'OpenAI Responses',
  messages: 'Anthropic Messages', geminiGenerateContent: 'Gemini GenerateContent',
}

export function AiPanel({ workspaceId, repositoryId, repositories, reviewPaths, comparison, t, onError, onExport }: {
  workspaceId: string; repositoryId?: string; repositories: Repository[]; reviewPaths: ReviewPath[];
  comparison?: Extract<AiScope, { type: 'historicalReview' }>;
  t: Translate; onError: (error: unknown) => void; onExport: (workspaceId: string, id: string) => void
}) {
  const [tab, setTab] = useState<'review' | 'report' | 'settings' | 'history'>('review')
  const [configuration, setConfiguration] = useState<AiConfiguration | null>(null)
  const [approval, setApproval] = useState<AiApproval | null>(null)
  const [history, setHistory] = useState<AiResult[]>([])
  const [output, setOutput] = useState<AiOutput | null>(null)
  const [outputId, setOutputId] = useState('')
  const [busy, setBusy] = useState(false)
  const [running, setRunning] = useState<string | null>(null)
  const [stopping, setStopping] = useState<'pause' | 'cancel' | null>(null)
  const [message, setMessage] = useState('')
  const [requestError, setRequestError] = useState('')
  const [exclusions, setExclusions] = useState({ review: '', report: '' })
  const [commitSelection, setCommitSelection] = useState<{ repositoryId: string; commits: CommitSelection[] }>()
  const [projects, setProjects] = useState([{ repositoryId: repositoryId ?? '', base: '', target: '' }])
  const [capturePage, setCapturePage] = useState<TaskPage | null>(null)
  const [captureCursors, setCaptureCursors] = useState<string[]>([])
  const [selectedCaptures, setSelectedCaptures] = useState<string[]>([])
  const captureBefore = captureCursors.at(-1)
  const savedCaptures = capturePage?.tasks.filter(task => task.state === 'succeeded' && task.evidenceId) ?? []
  const activeProfile = configuration?.profiles.find(profile => profile.id === configuration.activeId)

  async function run(action: () => Promise<void>) {
    if (busy) return
    setBusy(true)
    try { await action() } catch (error) { onError(error) }
    finally { setBusy(false) }
  }

  async function loadConfiguration() {
    setConfiguration(await api.aiConfiguration())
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

  function prepare(scope: AiScope) {
    setMessage('')
    setRequestError('')
    setOutput(null)
    setOutputId('')
    void run(async () => {
      const rules = scope.type === 'evidenceReport' ? [] :
        exclusions[scope.type === 'report' ? 'report' : 'review'].split('\n').map(line => line.trim()).filter(Boolean)
      setApproval(await api.prepareAi(workspaceId, scope, rules))
    })
  }

  function showHistory() {
    setTab('history')
    setMessage('')
    setRequestError('')
    void run(async () => { setHistory(await api.aiHistory(workspaceId)) })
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
    setStopping(null)
    void run(async () => {
      try {
        const result = await api.executeAi(id)
        setOutput(result.output)
        setOutputId(result.completedBatches ? result.id : '')
        setRequestError(result.error ?? '')
        setMessage(result.paused
          ? t('已停止。再次核对相同范围可继续。', 'Stopped. Review the same scope to resume.')
          : result.incomplete
            ? t('请求中断。以相同配置和范围再次准备，可从未成功的批次继续。', 'Request interrupted. Prepare the same scope and settings to resume.')
            : t('已完成', 'Completed'))
      } finally { setRunning(null) }
    })
  }

  async function stop(id: string, action: 'pause' | 'cancel') {
    setStopping(action)
    try {
      const accepted = await (action === 'cancel' ? api.cancelAi(id) : api.pauseAi(id))
      if (!accepted) setStopping(null)
    } catch (error) { setStopping(null); onError(error) }
  }

  function setProject(index: number, key: 'repositoryId' | 'base' | 'target', value: string) {
    setProjects(previous => previous.map((project, current) => current === index ? { ...project, [key]: value } : project))
  }

  if (approval) return <div className="ai-panel">
    <h3>{t('确认发送原始差异', 'Confirm sending raw differences')}</h3>
    <dl>
      <dt>{t('接收方', 'Recipient')}</dt><dd>{approval.endpoint}</dd>
      <dt>{t('服务档案', 'Service profile')}</dt><dd>{approval.profileName} · {protocolLabels[approval.protocol]}</dd>
      <dt>{t('模型', 'Model')}</dt><dd>{approval.model}</dd>
      <dt>{t('已完成批次 / 总批次', 'Completed / total batches')}</dt><dd>{approval.completedBatches} / {approval.batches}</dd>
      <dt>{t('估算输入 Token / 预留输出 Token', 'Estimated input / reserved output tokens')}</dt>
      <dd>{approval.estimatedTokens} / {approval.reservedOutputTokens}</dd>
      <dt>{t('剩余估算总 Token', 'Estimated total tokens remaining')}</dt><dd>{approval.estimatedRemainingTotalTokens}</dd>
      <dt>{t('证据字节', 'Evidence bytes')}</dt><dd>{approval.bytes}</dd>
    </dl>
    <ul>{approval.scope.map((item, index) => <li key={index}>{item}</li>)}</ul>
    {approval.payloads.map((payload, index) => <details key={index}>
      <summary>{t('查看发送原文', 'View outgoing text')} {index + 1}</summary><pre>{payload}</pre>
    </details>)}
    <div className="dialog-actions"><button onClick={() => {
      setApproval(null)
      void api.cancelAi(approval.id, true).catch(onError)
    }}>{t('取消', 'Cancel')}</button>
      <button className="primary" onClick={confirm}>{t('确认向该服务发送', 'Send to this service')}</button></div>
  </div>

  return <div className="ai-panel">
    <div className="actions">
      <button disabled={busy} aria-pressed={tab === 'review'} onClick={() => setTab('review')}>{t('代码审查', 'Code review')}</button>
      <button disabled={busy} aria-pressed={tab === 'report'} onClick={() => setTab('report')}>{t('代码报告', 'Code report')}</button>
      <button disabled={busy} aria-pressed={tab === 'settings'} onClick={() => setTab('settings')}>{t('AI 配置', 'AI settings')}</button>
      <button disabled={busy} aria-pressed={tab === 'history'} onClick={showHistory}>{t('历史', 'History')}</button>
    </div>
    {(tab === 'review' || tab === 'report') && <p>
      {activeProfile
        ? <>{t('当前服务', 'Active service')} · {activeProfile.value.name} · {activeProfile.value.model}</>
        : t('请先在 AI 配置中保存服务档案。', 'Save a service profile in AI settings first.')}
    </p>}
    {tab === 'review' && <>
      <p>{reviewPaths.length} {t('个所选文件', 'selected files')}</p>
      {exclusionField('review')}
      <button disabled={!activeProfile || !repositoryId || !reviewPaths.length || busy} onClick={() => {
        if (repositoryId) prepare({ type: 'review', repositoryId, paths: reviewPaths })
      }}>{t('预览审查范围', 'Preview review scope')}</button>
      {comparison && <>
        <p><code>{comparison.base} → {comparison.target}</code>{comparison.path && <> · <code>{comparison.path}</code></>}</p>
        <button disabled={busy || !activeProfile} onClick={() => prepare(comparison)}>{t('预览历史比较审查范围', 'Preview historical review scope')}</button>
      </>}
      {repositoryId && repositories.some(repo => repo.id === repositoryId && repo.kind === 'git') &&
        <CommitReviewPicker key={repositoryId} repositoryId={repositoryId} disabled={busy || !activeProfile}
          selected={commitSelection?.repositoryId === repositoryId ? commitSelection.commits : []}
          onSelection={commits => setCommitSelection({ repositoryId, commits })}
          t={t} onError={onError} onPrepare={commits => prepare({ type: 'commitReview', repositoryId, commits })}/>}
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
      <button className="primary" disabled={busy || !activeProfile}>{t('采集并核对差异', 'Capture and review scope')}</button>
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
          <button disabled={busy || !activeProfile || selectedCaptures.length === 0} onClick={() => prepare({ type: 'evidenceReport', ids: selectedCaptures })}>
            {t('核对所选证据', 'Review selected evidence')} · {selectedCaptures.length}</button>
        </div>
      </fieldset>
    </>}
    {tab === 'settings' && configuration && <AiProfiles configuration={configuration} t={t} busy={busy}
      run={run} onChange={setConfiguration} onMessage={setMessage}/>}
    {tab === 'history' && <div>
      {!history.length && <p>{t('没有已保存结果', 'No saved results')}</p>}
      {history.map(item => <button key={item.id} disabled={busy} onClick={() => {
        void run(async () => {
          setOutput(await api.readAiResult(workspaceId, item.id))
          setOutputId(item.completedBatches ? item.id : '')
          setMessage(item.incomplete ? t('此结果只包含已完成的批次。', 'This result contains completed batches only.') : '')
        })
      }}>{item.report ? t('报告', 'Report') : t('审查', 'Review')} · {item.model} · {item.completedBatches}/{item.batches}</button>)}
    </div>}
    {busy && <p role="status">{stopping === 'cancel' && running ? t('正在中止请求', 'Stopping request')
      : stopping === 'pause' && running ? t('等待当前批次结束', 'Waiting for the current batch')
        : t('正在处理', 'Working')}</p>}
    {running && <div className="actions">
      <button disabled={stopping === 'cancel'} onClick={() => void stop(running, 'cancel')}>{t('立即停止请求', 'Stop request now')}</button>
      <button disabled={!!stopping} onClick={() => void stop(running, 'pause')}>{t('当前批次结束后暂停', 'Pause after current batch')}</button>
    </div>}
    {requestError && <p role="alert">{t('AI 服务错误', 'AI service error')} · {requestError}</p>}
    {message && <p role="status">{message}</p>}
    {output && (output.structured || output.legacyParts.length > 0) && <div className="ai-output">
      {outputId && <button disabled={busy} onClick={() => onExport(workspaceId, outputId)}>{t('另存 Markdown…', 'Save Markdown as…')}</button>}
      <AiOutputView output={output} t={t}/>
    </div>}
  </div>
}

function AiOutputView({ output, t }: { output: AiOutput; t: Translate }) {
  const result = output.structured
  const severity: Record<AiFinding['severity'], string> = {
    critical: t('严重', 'Critical'), high: t('高', 'High'), medium: t('中', 'Medium'),
    low: t('低', 'Low'), info: t('提示', 'Info'),
  }
  return <>
    {result?.type === 'review' && <>
      <h3>{t('审查发现', 'Review findings')}</h3>
      {!result.findings.length && <p>{t('模型未报告问题。', 'The model reported no findings.')}</p>}
      {result.findings.map((finding, index) => <details key={index}>
        <summary>{severity[finding.severity]} · {finding.title}</summary>
        <p><code>{finding.path}{finding.line && `:${finding.line}`}</code></p>
        <pre>{finding.explanation}</pre>
        <h4>{t('修复建议', 'Suggested correction')}</h4><pre>{finding.suggestion}</pre>
      </details>)}
    </>}
    {result?.type === 'report' && <>
      <h3>{t('比较范围', 'Comparison scope')}</h3>
      <ul>{result.scope.map(item => <li key={item}>{item}</li>)}</ul>
      <h3>{t('按模块归纳改动', 'Changes by module')}</h3>
      {result.modules.map(module => <details key={module.name} open>
        <summary>{module.name}</summary><ul>{module.changes.map(change => <li key={change}>{change}</li>)}</ul>
      </details>)}
      <h3>{t('QA 场景', 'QA scenarios')}</h3>
      <ul>{result.qa.map(item => <li key={item}>{item}</li>)}</ul>
    </>}
    {output.legacyParts.map((part, index) => <pre key={index}>{part}</pre>)}
  </>
}

function CommitReviewPicker({ repositoryId, selected, onSelection, disabled, t, onError, onPrepare }: {
  repositoryId: string; selected: CommitSelection[]; onSelection: (commits: CommitSelection[]) => void
  disabled: boolean; t: Translate; onError: (error: unknown) => void; onPrepare: (commits: ReviewCommit[]) => void
}) {
  const [pages, setPages] = useState<number[]>([])
  const [history, setHistory] = useState<HistoryItem[]>([])
  const [loading, setLoading] = useState(false)
  async function load(offsets: number[]) {
    setLoading(true)
    try {
      setHistory(await api.history(repositoryId, offsets.at(-1) ?? 0))
      setPages(offsets)
    } catch (error) { onError(error) } finally { setLoading(false) }
  }
  async function add(commit: HistoryItem) {
    setLoading(true)
    try {
      const { parents } = await api.revisionDetails(repositoryId, commit.id)
      onSelection([...selected, { revision: commit.id, parents, subject: commit.message }])
    } catch (error) { onError(error) } finally { setLoading(false) }
  }
  const locked = disabled || loading
  return <fieldset>
    <legend>{t('组合审查 Git 提交', 'Review selected Git commits together')}</legend>
    {selected.map(commit => <div className="actions" key={commit.revision}>
      <code>{commit.revision.slice(0, 12)}</code><span>{commit.subject}</span>
      {commit.parents.length > 1 && <label className="field">{t('比较父提交', 'Comparison parent')}
        <select disabled={locked} value={commit.parent ?? commit.parents[0]} onChange={event => {
          const parent = event.target.value
          onSelection(selected.map(item => item.revision === commit.revision ? { ...item, parent } : item))
        }}>
          {commit.parents.map(parent => <option key={parent} value={parent}>{parent}</option>)}
        </select>
      </label>}
      <button disabled={locked} onClick={() => onSelection(selected.filter(item => item.revision !== commit.revision))}>
        {t('移除提交', 'Remove commit')}
      </button>
    </div>)}
    <div className="actions">
      <button disabled={locked} onClick={() => void load([0])}>{t('读取最近提交', 'Load recent commits')}</button>
      {pages.length > 1 && <button disabled={locked} onClick={() => void load(pages.slice(0, -1))}>
        {t('较新提交', 'Newer commits')}</button>}
      {history.length === 100 && (pages.at(-1) ?? 0) < 900 &&
        <button disabled={locked} onClick={() => void load([...pages, (pages.at(-1) ?? 0) + 100])}>
        {t('较旧提交', 'Older commits')}</button>}
      <button disabled={locked || !selected.length} onClick={() => onPrepare(selected.map(({ revision, parent }) => ({ revision, parent })))}>
        {t('核对组合审查范围', 'Preview combined review scope')} · {selected.length}/12</button>
    </div>
    {!!pages.length && !history.length && <p>{t('此页没有提交', 'No commits on this page')}</p>}
    {loading && <p role="status">{t('正在读取提交…', 'Loading commits…')}</p>}
    {history.map(commit => <div className="actions" key={commit.id}>
      <button disabled={locked || selected.length >= 12 || selected.some(item => item.revision === commit.id)}
        onClick={() => void add(commit)}>{t('选择', 'Select')} · {commit.id.slice(0, 12)}</button>
      <span>{commit.message}</span>
    </div>)}
  </fieldset>
}

function AiProfiles({ configuration, busy, t, run, onChange, onMessage }: {
  configuration: AiConfiguration; busy: boolean; t: Translate
  run: (action: () => Promise<void>) => Promise<void>
  onChange: (configuration: AiConfiguration) => void; onMessage: (message: string) => void
}) {
  const [editing, setEditing] = useState(configuration.activeId ?? '')
  const [removing, setRemoving] = useState(false)
  const [savedVersion, setSavedVersion] = useState(0)
  const profile = configuration.profiles.find(item => item.id === editing)

  async function refresh() {
    const next = await api.aiConfiguration()
    onChange(next)
    return next
  }

  function changeProfile(remove: boolean) {
    if (!profile) return
    onMessage('')
    void run(async () => {
      try { await api.changeAiProfile(profile.id, remove) }
      finally {
        const next = await refresh()
        if (remove) setEditing(next.activeId ?? '')
        setRemoving(false)
      }
      onMessage(remove ? t('已移除档案', 'Profile removed') : t('已切换当前服务', 'Active service changed'))
    })
  }

  return <>
    <label className="field">{t('服务档案', 'Service profile')}
      <select value={editing} disabled={busy} onChange={event => {
        setEditing(event.target.value)
        setRemoving(false)
        onMessage('')
      }}>
        <option value="" disabled={configuration.profiles.length >= 16}>{t('新建档案', 'New profile')}</option>
        {configuration.profiles.map(item => <option key={item.id} value={item.id}>
          {item.value.name}{configuration.activeId === item.id ? ` · ${t('当前', 'Active')}` : ''}
        </option>)}
      </select>
    </label>
    {profile && <div className="actions">
      <button disabled={busy || profile.id === configuration.activeId} onClick={() => changeProfile(false)}>
        {t('设为当前服务', 'Set as active service')}
      </button>
      {removing ? <>
        <button disabled={busy} onClick={() => changeProfile(true)}>{t('确认移除档案和 Token', 'Remove profile and token')}</button>
        <button disabled={busy} onClick={() => setRemoving(false)}>{t('取消', 'Cancel')}</button>
      </> : <button disabled={busy} onClick={() => setRemoving(true)}>{t('移除档案…', 'Remove profile…')}</button>}
    </div>}
    <AiProfileForm key={`${editing}/${savedVersion}`} profile={profile} busy={busy} t={t}
      listModels={async () => profile ? api.listAiModels(profile.id) : []} run={run}
      save={async (value, token) => {
        onMessage('')
        await api.saveAiConfiguration(profile?.id ?? null, value, token)
        const next = await refresh()
        if (!profile) setEditing(next.profiles.at(-1)?.id ?? '')
        setSavedVersion(previous => previous + 1)
        onMessage(t('已保存档案', 'Profile saved'))
      }}/>
  </>
}

function AiProfileForm({ profile, busy, t, run, listModels, save }: {
  profile?: AiProfile; busy: boolean; t: Translate; run: (action: () => Promise<void>) => Promise<void>
  listModels: () => Promise<string[]>; save: (value: AiSettings, token: string | null) => Promise<void>
}) {
  const configuration = profile?.value
  const budget = configuration?.budget
  const [models, setModels] = useState<string[] | null>(null)
  const [model, setModel] = useState(configuration?.model ?? '')
  const [protocol, setProtocol] = useState<AiSettings['protocol']>(configuration?.protocol ?? 'chatCompletions')
  const reasoning = protocol === 'chatCompletions' || protocol === 'responses'
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const fields = new FormData(event.currentTarget)
    const token = String(fields.get('token') ?? '')
    const readBudget = (key: string) => fields.get(key) ? Number(fields.get(key)) : null
    const value: AiSettings = {
      name: String(fields.get('name')).trim(), endpoint: String(fields.get('endpoint')).trim(), protocol, model: model.trim(),
      contextTokens: Number(fields.get('context')), outputTokens: Number(fields.get('output')),
      budget: {
        maxInputTokens: readBudget('input'), maxTotalTokens: readBudget('total'),
        maxBatches: Number(fields.get('batches')), maxRequestBytes: Number(fields.get('bytes')),
        reasoningEffort: fields.get('reasoning') as AiSettings['budget']['reasoningEffort'] || null,
        chatLegacyMaxTokens: fields.get('legacy') === 'on',
      },
    }
    const tokenInput = event.currentTarget.elements.namedItem('token') as HTMLInputElement
    tokenInput.value = ''
    void run(() => save(value, fields.get('clear') === 'on' ? '' : token || null))
  }

  return <form onSubmit={submit}><fieldset disabled={busy}>
    <label className="field">{t('档案名称', 'Profile name')}
      <input name="name" required maxLength={96} defaultValue={configuration?.name}/></label>
    <label className="field">{t('协议', 'Protocol')}
      <select value={protocol} onChange={event => { setProtocol(event.target.value as AiSettings['protocol']); setModels(null) }}>
        {Object.entries(protocolLabels).map(([id, label]) => <option key={id} value={id}>{label}</option>)}
      </select>
    </label>
    <label className="field">{t('服务基础地址（包含 API 版本）', 'Service base URL (include API version)')}
      <input name="endpoint" required type="url" maxLength={2048} defaultValue={configuration?.endpoint}
        placeholder={protocol === 'geminiGenerateContent' ? 'https://generativelanguage.googleapis.com/v1beta' : 'https://service.example/v1'}/>
    </label>
    <label className="field">{t('模型 ID', 'Model ID')}
      <input name="model" required maxLength={128} value={model} onChange={event => setModel(event.target.value)}/>
    </label>
    {models && models.length > 0 && <label className="field">{t('模型列表', 'Model list')}
      <select value={models.includes(model) ? model : ''} onChange={event => setModel(event.target.value)}>
        <option value="" disabled>{t('选择模型', 'Choose model')}</option>
        {models.map(item => <option key={item} value={item}>{item}</option>)}
      </select>
    </label>}
    {models?.length === 0 && <p role="status">{t('服务没有返回可选模型，可手动填写模型 ID。', 'The service returned no selectable models. Enter a model ID manually.')}</p>}
    <label className="field">{t('上下文 Token', 'Context tokens')}
      <input name="context" type="number" min="1024" max="512000" required defaultValue={configuration?.contextTokens ?? 32_768}/></label>
    <label className="field">{t('每批最大输出 Token', 'Maximum output tokens per batch')}
      <input name="output" type="number" min="32" max="16384" required defaultValue={configuration?.outputTokens ?? 2_048}/></label>
    <label className="field">{t('每批估算输入 Token 上限（可选）', 'Estimated input token limit per batch (optional)')}
      <input name="input" type="number" min="512" max="512000" defaultValue={budget?.maxInputTokens ?? ''}/></label>
    <label className="field">{t('本次任务估算总 Token 上限（可选）', 'Estimated total token limit per run (optional)')}
      <input name="total" type="number" min="1" max="12288000" defaultValue={budget?.maxTotalTokens ?? ''}/></label>
    <label className="field">{t('最大批次数', 'Maximum batches')}
      <input name="batches" type="number" min="1" max="24" required defaultValue={budget?.maxBatches ?? 24}/></label>
    <label className="field">{t('每批 JSON 请求体字节上限', 'Maximum JSON request body bytes per batch')}
      <input name="bytes" type="number" min="1024" max="4194304" required defaultValue={budget?.maxRequestBytes ?? 4_194_304}/></label>
    {reasoning && <label className="field">{t('推理强度', 'Reasoning effort')}
      <select name="reasoning" defaultValue={budget?.reasoningEffort ?? ''}>
        <option value="">{t('使用服务默认值', 'Use service default')}</option>
        <option value="minimal">{t('最低', 'Minimal')}</option>
        <option value="low">{t('低', 'Low')}</option>
        <option value="medium">{t('中', 'Medium')}</option>
        <option value="high">{t('高', 'High')}</option>
      </select>
    </label>}
    {protocol === 'chatCompletions' && <label className="field"><span>
      <input name="legacy" type="checkbox" defaultChecked={budget?.chatLegacyMaxTokens}/>
      {' '}{t('兼容使用旧版 max_tokens 字段', 'Use the legacy max_tokens field')}
    </span></label>}
    <label className="field">{t('服务 Token', 'Service token')}
      <input name="token" type="password" autoComplete="new-password" placeholder={profile?.hasToken ? t('已保存', 'Stored') : ''}/></label>
    {profile?.hasToken && <label className="field"><span>
      <input name="clear" type="checkbox"/>{' '}{t('移除已存 Token', 'Remove stored token')}
    </span></label>}
    <div className="actions">
      <button type="button" disabled={!profile} onClick={() => void run(async () => { setModels(await listModels()) })}>
        {t('请求此档案已保存服务的模型列表', 'Request models from this saved profile')}
      </button>
      <button className="primary">{t('保存', 'Save')}</button>
    </div>
  </fieldset></form>
}
