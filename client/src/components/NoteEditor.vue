<script setup lang="ts">
import { onBeforeUnmount, reactive, ref } from 'vue'
import type { ItemRow, NotePayload } from '../lib/types'
import { useSession } from '../stores/session'

const props = defineProps<{ item: ItemRow }>()
const session = useSession()

function parse(payload: string): NotePayload {
  try {
    const parsed = JSON.parse(payload) as NotePayload
    return { title: parsed.title ?? '', body: parsed.body ?? '', tags: parsed.tags ?? [] }
  } catch {
    return { title: '', body: '', tags: [] }
  }
}

const draft = reactive<NotePayload>(parse(props.item.payload))
const saved = ref(true)
const confirming = ref(false)
let timer: number | undefined

function scheduleSave() {
  saved.value = false
  window.clearTimeout(timer)
  timer = window.setTimeout(flush, 400)
}

async function flush() {
  const item: ItemRow = {
    ...props.item,
    payload: JSON.stringify(draft),
    dirty: true,
    updated_at: new Date().toISOString(),
  }
  await session.saveItem(item)
  saved.value = true
}

async function remove() {
  if (!confirming.value) {
    confirming.value = true
    window.setTimeout(() => (confirming.value = false), 3000)
    return
  }
  window.clearTimeout(timer)
  await session.deleteItem(props.item.item_id)
}

onBeforeUnmount(() => {
  window.clearTimeout(timer)
  if (!saved.value) void flush()
})
</script>

<template>
  <div class="editor-shell">
    <header class="bar">
      <span class="kind">笔记</span>
      <span class="state">{{ saved ? '已保存' : '编辑中…' }}</span>
      <span v-if="item.dirty" class="dirty">待同步</span>
      <button class="danger" @click="remove">{{ confirming ? '确认删除？' : '删除' }}</button>
    </header>

    <input v-model="draft.title" class="title" placeholder="无标题" @input="scheduleSave" />
    <textarea
      v-model="draft.body"
      class="body"
      placeholder="开始写点什么…（支持 Markdown 纯文本记录）"
      spellcheck="false"
      @input="scheduleSave"
    />
  </div>
</template>

<style scoped>
.editor-shell {
  display: flex;
  flex-direction: column;
  height: 100%;
  padding: 18px 26px 22px;
}

.bar {
  display: flex;
  align-items: center;
  gap: 10px;
  margin-bottom: 10px;
}

.kind {
  font-size: 11px;
  letter-spacing: 1px;
  color: var(--accent);
  background: var(--accent-soft);
  padding: 3px 8px;
  border-radius: 999px;
}

.state {
  color: var(--text-faint);
  font-size: 12px;
}

.dirty {
  font-size: 12px;
  color: var(--text-faint);
}

.danger {
  margin-left: auto;
  color: var(--danger);
  font-size: 12px;
  padding: 4px 8px;
  border-radius: 6px;
}

.danger:hover {
  background: var(--bg-hover);
}

.title {
  border: none;
  background: transparent;
  outline: none;
  font-size: 26px;
  font-weight: 650;
  padding: 4px 0 10px;
}

.body {
  flex: 1;
  border: none;
  background: transparent;
  outline: none;
  resize: none;
  line-height: 1.85;
  font-size: 15px;
  color: var(--text);
}
</style>
