<script setup lang="ts">
import { ref } from 'vue'
import { useSession } from '../stores/session'
import { errorMessage } from '../lib/api'

const session = useSession()
const mode = ref<'create' | 'import'>('create')
const identityInput = ref('')
const busy = ref(false)
const error = ref('')

async function create() {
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

async function importIdentity() {
  if (!identityInput.value.trim()) {
    error.value = '请粘贴身份串'
    return
  }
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
  <div class="setup">
    <div class="card">
      <div class="logo">Knot</div>
      <h1>结记</h1>
      <p class="subtitle">
        跨端加密记事与待办。没有邮箱、没有密码，<br />
        只有一串只属于你的身份串。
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
        <label class="label">身份串</label>
        <textarea
          v-model="identityInput"
          class="input textarea"
          rows="4"
          placeholder="knot1..."
          spellcheck="false"
        />
        <p class="hint">粘贴时可用空格或换行分组，系统会自动清理。</p>
        <button class="primary" :disabled="busy" @click="importIdentity">
          {{ busy ? '正在恢复…' : '用身份串登录' }}
        </button>
      </div>

      <p v-if="error" class="error">{{ error }}</p>
    </div>
    <p class="footer-note">身份串一旦丢失，数据将无法恢复，请务必备份。</p>
  </div>
</template>

<style scoped>
.setup {
  min-height: 100%;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 18px;
  padding: 32px;
  background:
    radial-gradient(900px 520px at 50% -8%, #ffe7d5 0%, transparent 62%),
    radial-gradient(700px 420px at 100% 100%, #fdf3e8 0%, transparent 55%),
    var(--bg);
}

.card {
  width: 100%;
  max-width: 440px;
  background: var(--bg-panel);
  border: 1px solid var(--border);
  border-radius: 20px;
  padding: 34px;
  box-shadow: var(--shadow-lg);
}

.logo {
  width: 44px;
  height: 44px;
  border-radius: 13px;
  background: linear-gradient(145deg, #f08344, #d94f0c);
  box-shadow: 0 8px 20px rgba(217, 79, 12, 0.28);
  color: #fff;
  display: grid;
  place-items: center;
  font-weight: 700;
  letter-spacing: 0.5px;
  margin-bottom: 18px;
}

h1 {
  margin: 0;
  font-size: 26px;
  letter-spacing: 2px;
}

.subtitle {
  color: var(--text-soft);
  line-height: 1.7;
  margin: 10px 0 22px;
}

.tabs {
  display: flex;
  gap: 4px;
  background: var(--bg-soft);
  border-radius: 10px;
  padding: 4px;
  margin-bottom: 18px;
}

.tabs button {
  flex: 1;
  padding: 8px;
  border-radius: 8px;
  color: var(--text-soft);
}

.tabs button.active {
  background: var(--bg-panel);
  color: var(--text);
  box-shadow: var(--shadow);
}

.points {
  margin: 0 0 20px;
  padding-left: 18px;
  color: var(--text-soft);
  line-height: 2;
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
  background: var(--bg);
  border-radius: 10px;
  padding: 10px 12px;
  outline: none;
  resize: vertical;
}

.input:focus {
  border-color: var(--accent);
}

.textarea {
  line-height: 1.6;
}

.hint {
  color: var(--text-faint);
  font-size: 12px;
  margin: 8px 0 18px;
}

.primary {
  width: 100%;
  padding: 11px;
  border-radius: 10px;
  background: var(--accent);
  color: #fff;
  font-weight: 600;
}

.primary:disabled {
  opacity: 0.6;
  cursor: default;
}

.error {
  margin: 14px 0 0;
  color: var(--danger);
  font-size: 13px;
}

.footer-note {
  color: var(--text-faint);
  font-size: 12px;
}
</style>
