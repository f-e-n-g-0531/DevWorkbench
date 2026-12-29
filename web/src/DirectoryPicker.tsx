import type { PickerPage } from './protocol'

export function DirectoryPicker({ page, busy, onNavigate, t }: {
  page: PickerPage | null
  busy: boolean
  onNavigate: (id?: string) => void
  t: (chinese: string, english: string) => string
}) {
  return <>
    <div className="picker-location">
      <button aria-label={t('上一级目录', 'Parent directory')}
        disabled={!page?.hasParent || busy} onClick={() => onNavigate()}>↑</button>
      <span>{page?.location ?? t('选择位置', 'Choose a location')}</span>
    </div>
    <div className="picker-list">
      {page?.entries.map(item => <button key={item.id} disabled={busy}
        onClick={() => onNavigate(item.id)}>{item.label}</button>)}
      {page?.truncated && <p className="warning">{t('只显示限定数量的目录。', 'Directory listing is limited.')}</p>}
    </div>
  </>
}
