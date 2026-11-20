<script setup lang="ts">
import { ref } from 'vue'
import { errorMessage } from '../lib/api'
import { readPortableBackup } from '../lib/export'
import { useSession } from '../stores/session'

const props = defineProps<{ mode: 'export' | 'import' }>()
const emit = defineEmits<{ close: []; done: [message: string] }>()
const session = useSession()

const password = ref('')
const confirm = ref('')
const busy = ref(false)
const error = ref('')
const encrypted = ref('')
const fileName = ref('')

async function pickFile() {
  error.value = ''
  try {
    const picked = await readPortableBackup()
    if (!picked) return
    encrypted.value = picked.encrypted
    fileName.value = '已选择备份文件'
  } catch (e) {
    error.value = errorMessage(e)
  }
}

async function runExport() {
  error.value = ''
  if (password.value.length < 8) {
    error.value = '备份密码至少 8 位'
    return
  }
  if (password.value !== confirm.value) {
    error.value = '两次输入不一致'
    return
  }
  busy.value = true
  try {
    const result = await session.exportPortable(password.value)
    if (!result) return
    const skipped = result.skipped > 0 ? `，跳过 ${result.skipped} 条` : ''
    const locked = result.locked > 0 ? `，其中 ${result.locked} 条仍有独立密码保护` : ''
    emit('done', `已备份 ${result.items} 条记录${locked}${skipped}：${result.target}`)
    emit('close')
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    busy.value = false
  }
}

async function runImport() {
  error.value = ''
  if (!encrypted.value) {
    error.value = '请先选择备份文件'
    return
  }
  if (!password.value) {
    error.value = '请输入备份密码'
    return
  }
  busy.value = true
  try {
    const orgId = await session.importPortable(encrypted.value, password.value)
    if (orgId) {
      emit('done', '组织已恢复为新的组织')
      emit('close')
    }
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div class="overlay" @click.self="emit('close')">
    <div class="dialog">
      <header>
        <h3>{{ props.mode === 'export' ? '备份整个组织' : '从备份恢复组织' }}</h3>
        <button class="close" @click="emit('close')">✕</button>
      </header>

      <template v-if="props.mode === 'export'">
        <p class="tip">
          备份包含该组织的全部笔记、待办与附件，并用你设置的密码加密。
          文件可以交给任何账号恢复；拿到文件和密码的人即可看到全部内容。
          忘记密码将无法恢复。
          注意：恢复后内容归恢复者所有——原始作者、创建时间、权限规则与修改历史都不会保留。
        </p>
        <label class="field-label">备份密码（至少 8 位）</label>
        <input v-model="password" class="field" type="password" autofocus />
        <label class="field-label">再次输入</label>
        <input v-model="confirm" class="field" type="password" />
        <p class="hint">
          密码锁定条目会原样搬运密文，恢复后仍需原来的条目密码；其附件不会被备份。
        </p>
        <button class="submit" :disabled="busy" @click="runExport">
          {{ busy ? '正在加密打包…' : '选择保存位置并导出' }}
        </button>
      </template>

      <template v-else>
        <p class="tip">
          选择一个 <code>.knotorg</code> 备份文件，输入备份时设置的密码。
          恢复会新建一个组织（当前账号成为创建者），不会影响已有组织。
          恢复后的条目默认「所有成员可读可改」，如需限制请在恢复后重新设置权限。
        </p>
        <button class="pick" :disabled="busy" @click="pickFile">
          {{ fileName || '选择备份文件…' }}
        </button>
        <label class="field-label">备份密码</label>
        <input v-model="password" class="field" type="password" @keyup.enter="runImport" />
        <button class="submit" :disabled="busy || !encrypted" @click="runImport">
          {{ busy ? '正在恢复…' : '恢复为新组织' }}
        </button>
      </template>

      <p v-if="error" class="error">{{ error }}</p>
    </div>
  </div>
</template>

<style scoped>
.overlay {
  position: fixed;
  inset: 0;
  background: rgba(12, 14, 20, 0.45);
  backdrop-filter: blur(2px);
  display: grid;
  place-items: center;
  z-index: 70;
  padding: 24px;
}

.dialog {
  width: 100%;
  max-width: 430px;
  background: var(--bg-panel);
  border: 1px solid var(--border);
  border-radius: 14px;
  box-shadow: var(--shadow);
  padding: 20px 22px 22px;
}

header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 8px;
}

h3 {
  margin: 0;
  font-size: 16px;
}

.close {
  color: var(--text-faint);
  padding: 4px 6px;
  border-radius: 6px;
}

.close:hover {
  background: var(--bg-hover);
}

.tip {
  font-size: 12px;
  color: var(--text-faint);
  line-height: 1.7;
  margin: 0 0 12px;
}

.field-label {
  display: block;
  font-size: 12px;
  color: var(--text-soft);
  margin: 10px 0 5px;
}

.field {
  width: 100%;
  border: 1px solid var(--border);
  background: var(--bg);
  border-radius: 9px;
  padding: 9px 11px;
  outline: none;
}

.field:focus {
  border-color: var(--accent);
}

.pick {
  width: 100%;
  padding: 10px;
  border: 1px dashed var(--border);
  border-radius: 9px;
  color: var(--text-soft);
  font-size: 13px;
}

.pick:hover {
  border-color: var(--accent);
  color: var(--accent);
}

.hint {
  font-size: 11.5px;
  color: var(--text-faint);
  margin: 8px 0 0;
}

.submit {
  width: 100%;
  margin-top: 14px;
  padding: 9px;
  border-radius: 9px;
  background: var(--accent);
  color: #fff;
  font-weight: 600;
}

.submit:disabled {
  opacity: 0.6;
}

.error {
  color: var(--danger);
  font-size: 12.5px;
  margin: 10px 0 0;
}
</style>
