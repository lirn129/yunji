<script setup lang="ts">
import { ref } from 'vue'
import type { ItemRow } from '../lib/types'
import { errorMessage } from '../lib/api'
import { useSession } from '../stores/session'

defineProps<{ item: ItemRow }>()
const session = useSession()

const password = ref('')
const busy = ref(false)
const error = ref('')
const confirmingDelete = ref(false)

async function remove() {
  if (!confirmingDelete.value) {
    confirmingDelete.value = true
    window.setTimeout(() => (confirmingDelete.value = false), 3000)
    return
  }
  await session.deleteItem(session.selectedItemId)
}

async function unlock() {
  if (!password.value) {
    error.value = '请输入密码'
    return
  }
  busy.value = true
  error.value = ''
  try {
    await session.unlockItem(session.selectedItemId, password.value)
    password.value = ''
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div class="locked">
    <div class="lock-card">
      <div class="lock-icon">🔒</div>
      <h3>该条目已加密</h3>
      <p class="tip">
        内容使用你设置的密码加密，服务端与其他成员都无法解开。<br />
        忘记密码将永久无法恢复。
      </p>
      <input
        v-model="password"
        class="field"
        type="password"
        placeholder="输入密码解锁"
        autofocus
        @keyup.enter="unlock"
      />
      <p v-if="error" class="error">{{ error }}</p>
      <button class="submit" :disabled="busy" @click="unlock">
        {{ busy ? '正在解密…' : '解锁' }}
      </button>
      <button class="remove-link" @click="remove">
        {{ confirmingDelete ? '再次点击确认删除' : '忘记密码？删除此条目' }}
      </button>
    </div>
  </div>
</template>

<style scoped>
.locked {
  height: 100%;
  display: grid;
  place-items: center;
  padding: 24px;
}

.lock-card {
  width: 100%;
  max-width: 360px;
  text-align: center;
  padding: 28px 24px;
  border: 1px solid var(--border);
  border-radius: 14px;
  background: var(--bg-panel);
  box-shadow: var(--shadow);
}

.lock-icon {
  font-size: 30px;
  margin-bottom: 10px;
}

h3 {
  margin: 0 0 8px;
  font-size: 16px;
}

.tip {
  font-size: 12px;
  color: var(--text-faint);
  line-height: 1.7;
  margin: 0 0 16px;
}

.field {
  width: 100%;
  border: 1px solid var(--border);
  background: var(--bg);
  border-radius: 9px;
  padding: 9px 11px;
  outline: none;
  text-align: center;
}

.field:focus {
  border-color: var(--accent);
}

.submit {
  width: 100%;
  margin-top: 12px;
  padding: 9px;
  border-radius: 9px;
  background: var(--accent);
  color: #fff;
  font-weight: 600;
}

.submit:disabled {
  opacity: 0.6;
}

.remove-link {
  margin-top: 14px;
  font-size: 12px;
  color: var(--text-faint);
}

.remove-link:hover {
  color: var(--danger);
}

.error {
  color: var(--danger);
  font-size: 12.5px;
  margin: 10px 0 0;
}
</style>
