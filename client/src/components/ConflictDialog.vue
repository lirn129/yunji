<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { invoke } from '@tauri-apps/api/core'
import { Check, Copy, Merge } from 'lucide-vue-next'
import Modal from './Modal.vue'
import { errorMessage } from '../lib/api'
import type { ItemRow, NotePayload, TodoPayload } from '../lib/types'
import { useSession } from '../stores/session'

const props = defineProps<{ item: ItemRow; originalId: string }>()
const emit = defineEmits<{ close: []; resolved: [] }>()
const session = useSession()

const original = ref<ItemRow | null>(null)
const loading = ref(true)
const error = ref('')
const busy = ref(false)

const copyText = computed(() => parseText(props.item))
const originalText = computed(() => (original.value ? parseText(original.value) : '（原条目已被删除）'))

function parseText(item: ItemRow): string {
  try {
    const payload = JSON.parse(item.payload) as NotePayload & TodoPayload
    if (item.item_type === 'todo') {
      const lines = (payload.items ?? []).map(
        (entry) => `${entry.done ? '[x]' : '[ ]'} ${entry.text}${entry.due ? `  ⏰ ${entry.due.replace('T', ' ')}` : ''}`,
      )
      return [`# ${payload.title || '未命名'}`, '', ...lines].join('\n')
    }
    return `# ${payload.title || '未命名'}\n\n${payload.body || ''}`
  } catch {
    return '（无法解析内容）'
  }
}

function stripConflict(payload: string): string {
  try {
    const parsed = JSON.parse(payload) as { conflictOf?: string; conflictAt?: string; title?: string }
    delete parsed.conflictOf
    delete parsed.conflictAt
    if (parsed.title) parsed.title = parsed.title.replace(/（冲突副本）$/, '')
    return JSON.stringify(parsed)
  } catch {
    return payload
  }
}

onMounted(async () => {
  try {
    const row = await invoke<ItemRow | null>('item_get', { itemId: props.originalId })
    original.value = row
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    loading.value = false
  }
})

async function adoptCopy() {
  if (!original.value) return
  busy.value = true
  try {
    await session.saveItem({
      ...original.value,
      payload: stripConflict(props.item.payload),
      dirty: true,
      updated_at: new Date().toISOString(),
    })
    await session.deleteItem(props.item.item_id)
    emit('resolved')
    emit('close')
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    busy.value = false
  }
}

async function keepBoth() {
  busy.value = true
  try {
    await session.saveItem({
      ...props.item,
      payload: stripConflict(props.item.payload),
      dirty: true,
      updated_at: new Date().toISOString(),
    })
    emit('resolved')
    emit('close')
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    busy.value = false
  }
}

async function keepOriginal() {
  busy.value = true
  try {
    await session.deleteItem(props.item.item_id)
    emit('resolved')
    emit('close')
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <Modal title="合并冲突" size="lg" @close="emit('close')">
    <p class="tip">
      其他成员或设备同时修改了同一处内容，自动合并未能解决。可以保留两份，或选择其中一个版本。
    </p>

    <p v-if="loading" class="hint">加载中…</p>

    <div v-else class="compare">
      <div class="pane">
        <div class="pane-head"><Copy :size="14" /> 本地冲突副本</div>
        <pre class="content">{{ copyText }}</pre>
      </div>
      <div class="pane">
        <div class="pane-head"><Merge :size="14" /> 另一设备版本</div>
        <pre class="content">{{ originalText }}</pre>
      </div>
    </div>

    <p v-if="error" class="error">{{ error }}</p>

    <div class="actions">
      <button class="ghost" :disabled="busy" @click="keepOriginal">保留另一版本</button>
      <button class="ghost" :disabled="busy" @click="keepBoth">保留两份</button>
      <button class="primary" :disabled="busy || !original" @click="adoptCopy">
        <Check :size="14" /> 采用副本内容
      </button>
    </div>
  </Modal>
</template>

<style scoped>
.tip {
  margin: 0 0 12px;
  font-size: 12px;
  color: var(--text-faint);
  line-height: 1.7;
}

.compare {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 10px;
}

.pane {
  border: 1px solid var(--border);
  border-radius: 10px;
  overflow: hidden;
  background: var(--bg-inset);
  min-width: 0;
}

.pane-head {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 7px 10px;
  font-size: 11.5px;
  color: var(--text-soft);
  background: var(--bg-soft);
  border-bottom: 1px solid var(--border);
}

.content {
  margin: 0;
  padding: 10px;
  max-height: 300px;
  overflow: auto;
  font-size: 12px;
  line-height: 1.7;
  white-space: pre-wrap;
  word-break: break-word;
  font-family: var(--font-sans);
  color: var(--text);
}

.actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
  margin-top: 16px;
  padding-top: 14px;
  border-top: 1px solid var(--border);
  flex-wrap: wrap;
}

.ghost {
  padding: 8px 14px;
  border-radius: 9px;
  background: var(--bg-soft);
  color: var(--text-soft);
  font-size: 12.5px;
}

.primary {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  padding: 8px 16px;
  border-radius: 9px;
  background: var(--accent);
  color: #fff;
  font-size: 12.5px;
  font-weight: 600;
}

.primary:disabled,
.ghost:disabled {
  opacity: 0.5;
}

.hint {
  font-size: 12.5px;
  color: var(--text-faint);
}

.error {
  color: var(--danger);
  font-size: 12.5px;
  margin-top: 10px;
}

@media (max-width: 700px) {
  .compare {
    grid-template-columns: 1fr;
  }
}
</style>
