<script setup lang="ts">
import { ref } from 'vue'
import type { ItemRow } from '../lib/types'
import { errorMessage } from '../lib/api'
import { useSession } from '../stores/session'

const props = defineProps<{ item: ItemRow }>()
const emit = defineEmits<{ close: []; done: [message: string] }>()
const session = useSession()

const mode = ref<'set' | 'change' | 'remove'>(props.item.locked ? 'change' : 'set')
const password = ref('')
const confirm = ref('')
const newPassword = ref('')
const busy = ref(false)
const error = ref('')

async function run() {
  error.value = ''
  if (mode.value === 'set') {
    if (password.value.length < 6) return (error.value = '密码至少 6 位')
    if (password.value !== confirm.value) return (error.value = '两次输入不一致')
  }
  if (mode.value !== 'set' && !password.value) return (error.value = '请输入当前密码')
  if (mode.value === 'change' && newPassword.value.length < 6) return (error.value = '新密码至少 6 位')

  busy.value = true
  try {
    if (mode.value === 'set') {
      await session.lockItem(props.item.item_id, password.value)
      emit('done', '已设置密码，只有输入密码才能查看')
    } else if (mode.value === 'change') {
      await session.changeItemPassword(props.item.item_id, password.value, newPassword.value)
      emit('done', '密码已更新')
    } else {
      await session.removeItemPassword(props.item.item_id, password.value)
      emit('done', '已取消密码保护')
    }
    emit('close')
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
        <h3>{{ item.locked ? '密码保护' : '设置密码' }}</h3>
        <button class="close" @click="emit('close')">✕</button>
      </header>

      <template v-if="mode === 'set'">
        <p class="tip danger">
          密码用于加密条目内容，忘记后无法恢复，也无法由组织管理员重置。
          请确认已妥善保存。
        </p>
        <label class="field-label">密码（至少 6 位）</label>
        <input v-model="password" class="field" type="password" autofocus />
        <label class="field-label">再次输入</label>
        <input v-model="confirm" class="field" type="password" />
      </template>

      <template v-else-if="mode === 'change'">
        <label class="field-label">当前密码</label>
        <input v-model="password" class="field" type="password" autofocus />
        <label class="field-label">新密码（至少 6 位）</label>
        <input v-model="newPassword" class="field" type="password" />
      </template>

      <template v-else>
        <p class="tip">取消后条目恢复为组织密钥加密，组织成员可再次查看。</p>
        <label class="field-label">当前密码</label>
        <input v-model="password" class="field" type="password" autofocus />
      </template>

      <p v-if="error" class="error">{{ error }}</p>

      <button class="submit" :disabled="busy" @click="run">
        {{ busy ? '处理中…' : mode === 'set' ? '设置密码' : mode === 'change' ? '更新密码' : '取消密码' }}
      </button>

      <div v-if="item.locked" class="switch">
        <button v-if="mode !== 'change'" @click="mode = 'change'">修改密码</button>
        <button v-if="mode !== 'remove'" class="danger-link" @click="mode = 'remove'">取消密码保护</button>
      </div>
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
  max-width: 400px;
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

.tip.danger {
  color: #b45309;
  background: #fef3c7;
  padding: 9px 11px;
  border-radius: 9px;
}

@media (prefers-color-scheme: dark) {
  .tip.danger {
    color: #fcd34d;
    background: #451a03;
  }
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

.switch {
  display: flex;
  gap: 12px;
  justify-content: center;
  margin-top: 12px;
}

.switch button {
  font-size: 12px;
  color: var(--accent);
}

.switch .danger-link {
  color: var(--danger);
}

.error {
  color: var(--danger);
  font-size: 12.5px;
  margin: 10px 0 0;
}
</style>
