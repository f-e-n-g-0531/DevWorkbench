import { useEffect, useState } from 'react'
import { api, type UpdateChannel, type UpdateOffer, type UpdateSettings } from './protocol'

export function UpdatePanel({ t, onError }: {
  t: (chinese: string, english: string) => string
  onError: (error: unknown) => void
}) {
  const [settings, setSettings] = useState<UpdateSettings | null>(null)
  const [offer, setOffer] = useState<UpdateOffer | null>(null)
  const [busy, setBusy] = useState(false)
  const [checked, setChecked] = useState(false)
  useEffect(() => { void api.updateSettings().then(setSettings, onError) }, [])

  async function run(operation: () => Promise<void>) {
    if (busy) return
    setBusy(true)
    try { await operation() } catch (error) { onError(error) }
    finally { setBusy(false) }
  }

  function choose(channel: UpdateChannel) {
    setOffer(null)
    setChecked(false)
    void run(async () => { setSettings(await api.saveUpdateChannel(channel)) })
  }

  if (!settings) return <p className="compact">{t('正在读取设置', 'Reading settings')}</p>
  return <div className="ai-panel">
    <fieldset><legend>{t('更新渠道', 'Update channel')}</legend>
      <button aria-pressed={settings.channel === 'release'} disabled={busy}
        onClick={() => choose('release')}>{t('正式版', 'Release')}</button>
      <button aria-pressed={settings.channel === 'preview'} disabled={busy}
        onClick={() => choose('preview')}>{t('预览版', 'Preview')}</button>
    </fieldset>
    {settings.platform && <p><code>{settings.platform}</code></p>}
    {settings.blocked && <p role="status" className="warning">
      {settings.blocked === 'missingPublicKey'
        ? t('此构建缺少受信更新公钥。检查、下载和安装已停用。', 'This build has no trusted updater key. Checking, downloading and installing updates are disabled.')
        : t('此安装格式不支持自动更新。', 'This installation format does not support automatic updating.')}
    </p>}
    {checked && !offer && <p role="status">{t('此渠道没有更新版本。', 'No newer version in this channel.')}</p>}
    {offer && <div>
      <p>{t('可安装版本', 'Available version')} {offer.version} · {offer.platform}</p>
      {offer.notes && <pre>{offer.notes}</pre>}
      <button className="primary" disabled={busy} onClick={() => void run(async () => {
        setChecked(false)
        setOffer(null)
        await api.installUpdate(offer.id)
      })}>{t('验证签名并安装', 'Verify signature and install')}</button>
    </div>}
    {!offer && <button disabled={busy || Boolean(settings.blocked)} onClick={() => void run(async () => {
      setOffer(await api.checkUpdate())
      setChecked(true)
    })}>{t('检查更新', 'Check for updates')}</button>}
  </div>
}
