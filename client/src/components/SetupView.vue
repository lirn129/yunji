<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { invoke } from '@tauri-apps/api/core'
import { MonitorSmartphone, ScanLine, Server, ShieldCheck, Users } from 'lucide-vue-next'
import { useSession } from '../stores/session'
import { errorMessage, normalizeServerUrl, platform, serverUrl, setServerUrl } from '../lib/api'

const session = useSession()
const appVersion = __APP_VERSION__
const mode = ref<'create' | 'import'>('create')
const identityInput = ref('')
const busy = ref(false)
const scanning = ref(false)
const error = ref('')

const canScan = platform() === 'android' || platform() === 'ios'

interface LocalProfile {
  account_id: string
  server: string
  active: boolean
}

const localProfiles = ref<LocalProfile[]>([])
const switchingProfile = ref('')
const forgetProfile = ref('')

async function loadLocalProfiles() {
  try {
    const res = await invoke<{ active: string; profiles: LocalProfile[] }>('identity_profiles')
    localProfiles.value = res.profiles.filter((p) => !p.active)
  } catch {
    localProfiles.value = []
  }
}

async function useLocalProfile(accountId: string) {
  switchingProfile.value = accountId
  error.value = ''
  try {
    const res = await invoke<{ server: string }>('account_activate', { accountId })
    if (res.server) setServerUrl(res.server)
    window.location.reload()
  } catch (e) {
    error.value = errorMessage(e)
    switchingProfile.value = ''
  }
}

async function removeLocalProfile(accountId: string) {
  if (forgetProfile.value !== accountId) {
    forgetProfile.value = accountId
    return
  }
  error.value = ''
  try {
    await invoke('account_forget', { accountId })
    forgetProfile.value = ''
    await loadLocalProfiles()
  } catch (e) {
    error.value = errorMessage(e)
  }
}

onMounted(loadLocalProfiles)

const serverInput = ref(serverUrl())
const testing = ref(false)
const serverState = ref<'idle' | 'ok' | 'fail'>('idle')
const serverError = ref('')

function applyServer() {
  const next = normalizeServerUrl(serverInput.value)
  serverInput.value = next
  if (next !== serverUrl()) setServerUrl(next)
  return next
}

async function testServer() {
  testing.value = true
  serverState.value = 'idle'
  serverError.value = ''
  try {
    const url = normalizeServerUrl(serverInput.value)
    const result = await invoke<{ status: number; body: string }>('http_request', {
      method: 'GET',
      url: `${url}/healthz`,
      body: null,
      headers: {},
    })
    if (result.status === 200) {
      serverState.value = 'ok'
      serverInput.value = url
    } else {
      serverState.value = 'fail'
      serverError.value = `服务器返回 ${result.status}`
    }
  } catch (e) {
    serverState.value = 'fail'
    serverError.value = errorMessage(e)
  } finally {
    testing.value = false
  }
}

async function create() {
  try { applyServer() } catch (e) { error.value = errorMessage(e); return }
  busy.value = true
  error.value = ''
  try {
    await session.createIdentity()
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    busy.value = false
  }
}

async function scanIdentity() {
  try { applyServer() } catch (e) { error.value = errorMessage(e); return }
  error.value = ''
  scanning.value = true
  try {
    const mod = await import('@tauri-apps/plugin-barcode-scanner')
    let permission = await mod.checkPermissions()
    if (permission !== 'granted') permission = await mod.requestPermissions()
    if (permission !== 'granted') {
      throw new Error('未获得相机权限，请在系统设置中允许后重试')
    }

    const timer = window.setTimeout(() => {
      // 超时后必须停掉相机，否则预览会一直占用摄像头且没有任何界面
      void mod.cancel().catch(() => undefined)
    }, 20000)
    const result = await Promise.race([
      mod.scan({ windowed: true, formats: [mod.Format.QRCode] }),
      new Promise<never>((_, reject) =>
        window.setTimeout(() => reject(new Error('无法启动相机，请检查权限，或改用粘贴身份串')), 20000),
      ),
    ]).finally(() => window.clearTimeout(timer))
    const raw = (result.content ?? '').trim()
    const identity = raw.replace(/^yunji:\/\/identity\//i, '').replace(/^yunji:/i, '').trim()
    if (!identity.startsWith('yunji1')) {
      throw new Error('二维码内容不是有效的云记身份串')
    }

    identityInput.value = identity
    await importIdentity()
  } catch (e) {
    const message = errorMessage(e)
    if (!/cancel/i.test(message)) error.value = message
  } finally {
    scanning.value = false
  }
}

async function cancelScan() {
  try {
    const mod = await import('@tauri-apps/plugin-barcode-scanner')
    await mod.cancel()
  } catch {
    // 相机可能已经关闭
  }
  scanning.value = false
}

/** windowed 模式相机预览在 WebView 背后，必须把页面背景切透明才能看到。 */
watch(scanning, (active) => {
  document.body.classList.toggle('yunji-scanning', active)
  document.documentElement.classList.toggle('yunji-scanning', active)
})

onBeforeUnmount(() => {
  document.body.classList.remove('yunji-scanning')
  document.documentElement.classList.remove('yunji-scanning')
})

async function importIdentity() {
  if (!identityInput.value.trim()) {
    error.value = '请粘贴身份串'
    return
  }
  try { applyServer() } catch (e) { error.value = errorMessage(e); return }
  busy.value = true
  error.value = ''
  try {
    await session.importIdentity(identityInput.value)
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div class="setup" :class="{ scanning }">
    <section class="hero">
      <div class="brand-line">
        <span class="logo">云</span>
        <span class="wordmark">云记</span>
        <span class="brand-version" title="云记版本">v{{ appVersion }}</span>
      </div>

      <h1>把想法记下来，<br />只属于你们。</h1>
      <p class="lead">
        跨端加密记事与待办。没有邮箱、没有密码，<br />只有一串只属于你的身份串。
      </p>

      <ul class="features">
        <li>
          <span class="feat-icon"><ShieldCheck :size="17" /></span>
          <div>
            <b>端到端加密</b>
            <p>笔记与附件在本地加解密，服务端只见密文</p>
          </div>
        </li>
        <li>
          <span class="feat-icon"><Users :size="17" /></span>
          <div>
            <b>组织协作</b>
            <p>一条邀请串即入组，可细到单条内容的读写权限</p>
          </div>
        </li>
        <li>
          <span class="feat-icon"><MonitorSmartphone :size="17" /></span>
          <div>
            <b>跨端同步</b>
            <p>桌面与手机实时同步，离线也能继续记录</p>
          </div>
        </li>
      </ul>

      <p class="footnote">身份串一旦丢失，数据将无法恢复，请务必离线备份。</p>
    </section>

    <section class="card">
      <div class="server-block">
        <div class="server-head">
          <span class="server-label"><Server :size="14" /> 服务器</span>
          <span v-if="serverState === 'ok'" class="server-state ok">连接正常</span>
          <span v-else-if="serverState === 'fail'" class="server-state fail">无法连接</span>
        </div>
        <div class="server-row">
          <input v-model="serverInput" class="input mono server-input" placeholder="http://host:8800" spellcheck="false" />
          <button class="test-btn" :disabled="testing" @click="testServer">
            {{ testing ? '测试中…' : '测试' }}
          </button>
        </div>
        <p class="server-hint">
          首次使用请填写你的云记服务端地址；可以先用「测试」确认连通性。
        </p>
        <p v-if="serverError" class="server-error">{{ serverError }}</p>
      </div>

      <div v-if="localProfiles.length" class="local-accounts">
        <p class="local-title">本机账号（移除会删除该账号在本机的缓存）</p>
        <div v-for="profile in localProfiles" :key="profile.account_id" class="local-row">
          <span class="local-main">
            <span class="local-id">
              {{ profile.account_id.slice(0, 6) }}…{{ profile.account_id.slice(-4) }}
            </span>
            <span class="local-server">{{ profile.server || '未记录服务器' }}</span>
          </span>
          <button class="local-btn" :disabled="!!switchingProfile" @click="useLocalProfile(profile.account_id)">
            {{ switchingProfile === profile.account_id ? '进入中…' : '进入' }}
          </button>
          <button class="local-btn danger" @click="removeLocalProfile(profile.account_id)">
            {{ forgetProfile === profile.account_id ? '确认移除' : '移除' }}
          </button>
        </div>
      </div>

      <h2>{{ mode === 'create' ? '创建身份' : '恢复身份' }}</h2>
      <p class="card-sub">
        {{ mode === 'create' ? '在本机生成一串身份串，作为账号与恢复码。' : '粘贴已有的身份串，恢复账号与全部组织。' }}
      </p>

      <div class="tabs">
        <button :class="{ active: mode === 'create' }" @click="mode = 'create'">创建新身份</button>
        <button :class="{ active: mode === 'import' }" @click="mode = 'import'">已有身份串</button>
      </div>

      <div v-if="mode === 'create'" class="pane">
        <ul class="points">
          <li>身份串同时是登录凭据和恢复码</li>
          <li>笔记在本地加密，服务端只见到密文</li>
          <li>可创建组织，用邀请串邀请家人或同事</li>
        </ul>
        <button class="primary" :disabled="busy" @click="create">
          {{ busy ? '正在生成…' : '生成身份串' }}
        </button>
      </div>

      <div v-else class="pane">
        <button
          v-if="canScan"
          class="scan-btn"
          :disabled="scanning || busy"
          @click="scanIdentity"
        >
          <ScanLine :size="16" />
          {{ scanning ? '正在打开相机…' : '扫码登录' }}
        </button>
        <p v-if="canScan" class="scan-hint">
          在电脑上打开云记 → 设置 → 生成登录二维码，然后扫描
        </p>

        <label class="label">身份串</label>
        <textarea
          v-model="identityInput"
          class="input textarea"
          rows="4"
          placeholder="yunji1..."
          spellcheck="false"
        />
        <p class="hint">粘贴时可用空格或换行分组，系统会自动清理。</p>
        <button class="primary" :disabled="busy" @click="importIdentity">
          {{ busy ? '正在恢复…' : '用身份串登录' }}
        </button>
      </div>

      <p v-if="error" class="error">{{ error }}</p>
    </section>

    <div v-if="scanning" class="scan-overlay">
      <div class="scan-frame" />
      <p class="scan-tip">把电脑上的身份二维码放进框内</p>
      <button class="scan-cancel" @click="cancelScan">取消扫描</button>
    </div>
  </div>
</template>

<style scoped>
.setup {
  min-height: 100%;
  display: grid;
  grid-template-columns: minmax(0, 1fr) 420px;
  align-items: center;
  gap: 64px;
  max-width: 1060px;
  margin: 0 auto;
  padding: 48px 40px;
  background:
    radial-gradient(900px 520px at 18% -10%, #ffe7d5 0%, transparent 60%),
    radial-gradient(760px 460px at 100% 110%, #fdf3e8 0%, transparent 55%),
    var(--bg);
}

.setup.scanning {
  background: transparent !important;
}

.setup.scanning > :not(.scan-overlay) {
  visibility: hidden;
}

.scan-overlay {
  position: fixed;
  inset: 0;
  z-index: 60;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 20px;
  background: transparent;
}

.scan-frame {
  width: min(68vw, 300px);
  aspect-ratio: 1;
  border: 2px solid rgba(255, 255, 255, 0.95);
  border-radius: 24px;
  box-shadow: 0 0 0 100vmax rgba(0, 0, 0, 0.42);
}

.scan-tip {
  margin: 0;
  color: #fff;
  font-size: 13px;
  text-shadow: 0 1px 4px rgba(0, 0, 0, 0.6);
}

.scan-cancel {
  padding: 9px 20px;
  border-radius: 999px;
  background: rgba(255, 255, 255, 0.92);
  color: #222;
  font-size: 13px;
}

.hero {
  min-width: 0;
}

.brand-line {
  display: flex;
  align-items: center;
  gap: 12px;
  margin-bottom: 28px;
}

.logo {
  width: 42px;
  height: 42px;
  border-radius: 13px;
  background: linear-gradient(145deg, var(--accent), var(--accent-strong));
  box-shadow: 0 10px 24px var(--accent-ring);
  color: #fff;
  display: grid;
  place-items: center;
  font-weight: 700;
  font-size: 17px;
}

.wordmark {
  font-size: 15px;
  font-weight: 650;
  letter-spacing: 0.3px;
}

.brand-version {
  margin-left: -6px;
  padding: 1px 6px;
  border-radius: 999px;
  background: rgba(33, 28, 22, 0.06);
  color: var(--text-faint);
  font-size: 10.5px;
  font-weight: 600;
  line-height: 1.5;
  letter-spacing: 0.2px;
  white-space: nowrap;
}

h1 {
  margin: 0 0 14px;
  font-size: 38px;
  line-height: 1.22;
  letter-spacing: -1px;
}

.lead {
  margin: 0 0 30px;
  color: var(--text-soft);
  line-height: 1.85;
  font-size: 14px;
}

.features {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 16px;
}

.features li {
  display: flex;
  gap: 12px;
  align-items: flex-start;
}

.feat-icon {
  width: 36px;
  height: 36px;
  border-radius: 11px;
  background: var(--bg-panel);
  border: 1px solid var(--border);
  box-shadow: var(--shadow-sm);
  color: var(--accent);
  display: grid;
  place-items: center;
  flex-shrink: 0;
}

.features b {
  display: block;
  font-size: 13.5px;
  margin-bottom: 2px;
}

.features p {
  margin: 0;
  font-size: 12.5px;
  color: var(--text-faint);
  line-height: 1.7;
}

.footnote {
  margin-top: 30px;
  font-size: 11.5px;
  color: var(--text-faint);
}

.card {
  width: 100%;
  background: var(--bg-panel);
  border: 1px solid var(--border);
  border-radius: 20px;
  padding: 30px;
  box-shadow: var(--shadow-lg);
}

.local-accounts {
  margin-bottom: 16px;
  padding: 10px 12px;
  border: 1px solid var(--border);
  border-radius: 12px;
  background: var(--bg-panel);
}

.local-title {
  margin: 0 0 6px;
  font-size: 11.5px;
  color: var(--text-soft);
}

.local-row {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 5px 0;
  border-top: 1px solid var(--border);
}

.local-row:first-of-type {
  border-top: none;
}

.local-main {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
}

.local-id {
  font-size: 12px;
  color: var(--text);
}

.local-server {
  font-size: 10.5px;
  color: var(--text-faint);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.local-btn {
  font-size: 11.5px;
  padding: 3px 9px;
  border-radius: 7px;
  border: 1px solid var(--border);
  color: var(--text-soft);
  white-space: nowrap;
}

.local-btn:hover:not(:disabled) {
  border-color: var(--accent);
  color: var(--accent);
}

.local-btn.danger:hover {
  border-color: var(--danger);
  color: var(--danger);
}

.local-btn:disabled {
  opacity: 0.6;
}

.server-block {
  margin-bottom: 18px;
  padding: 12px;
  border: 1px solid var(--border);
  border-radius: 12px;
  background: var(--bg-inset);
}

.server-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  margin-bottom: 8px;
}

.server-label {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  color: var(--text-soft);
}

.server-state {
  font-size: 11px;
}

.server-state.ok {
  color: var(--ok);
}

.server-state.fail {
  color: var(--danger);
}

.server-row {
  display: flex;
  gap: 8px;
}

.server-input {
  flex: 1;
  font-size: 12px;
}

.test-btn {
  padding: 0 14px;
  border-radius: 9px;
  background: var(--bg-panel);
  border: 1px solid var(--border);
  color: var(--text-soft);
  font-size: 12px;
  white-space: nowrap;
}

.test-btn:hover:not(:disabled) {
  border-color: var(--accent);
  color: var(--accent);
}

.test-btn:disabled {
  opacity: 0.6;
}

.server-hint {
  margin: 8px 0 0;
  font-size: 11px;
  color: var(--text-faint);
  line-height: 1.6;
}

.server-error {
  margin: 6px 0 0;
  font-size: 11.5px;
  color: var(--danger);
}

.card h2 {
  margin: 0;
  font-size: 20px;
  letter-spacing: -0.3px;
}

.card-sub {
  margin: 6px 0 18px;
  font-size: 12.5px;
  color: var(--text-faint);
  line-height: 1.7;
}

.tabs {
  display: flex;
  gap: 4px;
  background: var(--bg-soft);
  border-radius: 11px;
  padding: 4px;
  margin-bottom: 18px;
}

.tabs button {
  flex: 1;
  padding: 8px;
  border-radius: 8px;
  color: var(--text-soft);
  font-size: 12.5px;
}

.tabs button.active {
  background: var(--bg-panel);
  color: var(--text);
  box-shadow: var(--shadow-sm);
}

.points {
  margin: 0 0 20px;
  padding-left: 18px;
  color: var(--text-soft);
  line-height: 2;
  font-size: 12.5px;
}

.scan-btn {
  width: 100%;
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 8px;
  margin-bottom: 8px;
  padding: 10px;
  border-radius: 10px;
  background: var(--accent-soft);
  color: var(--accent-strong);
  font-size: 13px;
  font-weight: 600;
}

.scan-btn:disabled {
  opacity: 0.6;
}

.scan-hint {
  margin: 0 0 16px;
  font-size: 11.5px;
  color: var(--text-faint);
  text-align: center;
  line-height: 1.6;
}

.label {
  display: block;
  font-size: 12px;
  color: var(--text-soft);
  margin-bottom: 6px;
}

.input {
  width: 100%;
  border: 1px solid var(--border);
  background: var(--bg-inset);
  border-radius: 10px;
  padding: 10px 12px;
  outline: none;
  resize: vertical;
}

.input:focus {
  border-color: var(--accent);
  background: var(--bg-panel);
  box-shadow: 0 0 0 3px var(--accent-ring);
}

.textarea {
  line-height: 1.6;
}

.hint {
  color: var(--text-faint);
  font-size: 11.5px;
  margin: 8px 0 18px;
}

.primary {
  width: 100%;
  padding: 11px;
  border-radius: 10px;
  background: var(--accent);
  color: #fff;
  font-weight: 600;
  box-shadow: 0 8px 18px var(--accent-ring);
}

.primary:hover:not(:disabled) {
  background: var(--accent-strong);
}

.primary:disabled {
  opacity: 0.6;
  cursor: default;
}

.error {
  margin: 14px 0 0;
  color: var(--danger);
  font-size: 12.5px;
}

@media (max-width: 900px) {
  .setup {
    grid-template-columns: 1fr;
    gap: 28px;
    padding: 28px 20px;
    align-items: start;
  }

  .hero h1 {
    font-size: 28px;
  }

  .features,
  .footnote {
    display: none;
  }
}
</style>
