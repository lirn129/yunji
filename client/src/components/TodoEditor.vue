<script setup lang="ts">
import { computed, onBeforeUnmount, reactive, ref } from 'vue'
import type { ItemRow, ItemScope, TodoEntry, TodoPayload } from '../lib/types'
import { REPEAT_OPTIONS, nextOccurrence, normalizeRepeat } from '../lib/repeat'
import { useSession } from '../stores/session'
import ItemPermissions from './ItemPermissions.vue'
import ItemHistory from './ItemHistory.vue'
import PasswordMenu from './PasswordMenu.vue'

const props = defineProps<{ item: ItemRow }>()
const session = useSession()

/** datetime-local 需要 "YYYY-MM-DDTHH:mm"；旧数据可能只有日期。 */
function normalizeDue(due?: string | null): string {
  if (!due) return ''
  return /^\d{4}-\d{2}-\d{2}$/.test(due) ? `${due}T09:00` : due
}

function parse(payload: string): TodoPayload {
  try {
    const parsed = JSON.parse(payload) as TodoPayload
    return {
      title: parsed.title ?? '',
      items: (parsed.items ?? []).map((entry) => ({
        ...entry,
        due: normalizeDue(entry.due),
        repeat: normalizeRepeat(entry.repeat),
      })),
      pinned: parsed.pinned ?? false,
    }
  } catch {
    return { title: '', items: [], pinned: false }
  }
}

const draft = reactive<TodoPayload>(parse(props.item.payload))
const scope = ref<ItemScope>(props.item.scope ?? 'org')
const saved = ref(true)
const confirming = ref(false)
let timer: number | undefined

const remaining = computed(() => draft.items.filter((i) => !i.done).length)
const hint = ref('')
const showAcl = ref(false)
const showHistory = ref(false)
const showLock = ref(false)

function isOverdue(entry: { done: boolean; due?: string | null }): boolean {
  if (entry.done || !entry.due) return false
  const ts = new Date(entry.due).getTime()
  return !Number.isNaN(ts) && ts <= Date.now()
}

async function toggleScope() {
  scope.value = scope.value === 'org' ? 'private' : 'org'
  window.clearTimeout(timer)
  await flush()
  session.status = scope.value === 'private' ? '已设为仅自己可见' : '已设为组织可见'
}

function togglePin() {
  draft.pinned = !draft.pinned
  scheduleSave()
}

function scheduleSave() {
  saved.value = false
  window.clearTimeout(timer)
  timer = window.setTimeout(flush, 400)
}

async function flush() {
  const item: ItemRow = {
    ...props.item,
    payload: JSON.stringify(draft),
    scope: scope.value,
    dirty: true,
    updated_at: new Date().toISOString(),
  }
  await session.saveItem(item)
  saved.value = true
}

function addItem() {
  draft.items.push({ id: crypto.randomUUID(), text: '', done: false, due: null })
  scheduleSave()
}

function removeItem(id: string) {
  draft.items = draft.items.filter((i) => i.id !== id)
  scheduleSave()
}

function toggle(entry: TodoEntry) {
  const repeat = normalizeRepeat(entry.repeat)
  if (!entry.done && repeat !== 'none') {
    // 重复待办：完成即顺延到下一次
    entry.due = nextOccurrence(entry.due, repeat)
    entry.done = false
    hint.value = `已顺延到 ${entry.due.replace('T', ' ')}`
    window.setTimeout(() => (hint.value = ''), 2600)
  } else {
    entry.done = !entry.done
  }
  scheduleSave()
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
      <span class="kind">待办</span>
      <span class="state">{{ saved ? '已保存' : '编辑中…' }}</span>
      <span class="count">剩余 {{ remaining }} / {{ draft.items.length }}</span>
      <span v-if="hint" class="hint">{{ hint }}</span>
      <button class="pin-toggle" :class="{ on: draft.pinned }" @click="togglePin">
        {{ draft.pinned ? '📌 已置顶' : '📌 置顶' }}
      </button>
      <button class="meta-btn" @click="showAcl = true">权限</button>
      <button class="meta-btn" @click="showHistory = true">历史</button>
      <button class="meta-btn" @click="showLock = true">{{ item.locked ? '🔑 密码' : '🔒 加密' }}</button>
      <button class="scope-toggle" :class="{ on: scope === 'private' }" @click="toggleScope">
        {{ scope === 'private' ? '🔒 仅自己' : '👥 组织可见' }}
      </button>
      <button class="danger" @click="remove">{{ confirming ? '确认删除？' : '删除' }}</button>
    </header>

    <input v-model="draft.title" class="title" placeholder="待办清单标题" @input="scheduleSave" />

    <div class="todos">
      <div
        v-for="entry in draft.items"
        :key="entry.id"
        class="todo"
        :class="{ done: entry.done, overdue: isOverdue(entry) }"
      >
        <input type="checkbox" :checked="entry.done" @change="toggle(entry)" />
        <input v-model="entry.text" class="todo-text" placeholder="要做的事…" @input="scheduleSave" />
        <input v-model="entry.due" type="datetime-local" class="due" @change="scheduleSave" />
        <select v-model="entry.repeat" class="repeat" @change="scheduleSave">
          <option v-for="option in REPEAT_OPTIONS" :key="option.value" :value="option.value">
            {{ option.label }}
          </option>
        </select>
        <button class="remove" @click="removeItem(entry.id)">✕</button>
      </div>
      <button class="add" @click="addItem">＋ 添加一项</button>
    </div>

    <ItemPermissions v-if="showAcl" :item="item" @close="showAcl = false" />
    <ItemHistory v-if="showHistory" :item="item" @close="showHistory = false" />
    <PasswordMenu
      v-if="showLock"
      :item="item"
      @close="showLock = false"
      @done="(message) => (session.status = message)"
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
  color: var(--ok);
  background: var(--bg-soft);
  padding: 3px 8px;
  border-radius: 999px;
}

.state,
.count {
  color: var(--text-faint);
  font-size: 12px;
}

.meta-btn {
  font-size: 12px;
  color: var(--text-faint);
  padding: 4px 8px;
  border-radius: 6px;
}

.meta-btn:hover {
  background: var(--bg-hover);
  color: var(--text);
}

.pin-toggle {
  margin-left: auto;
  font-size: 12px;
  color: var(--text-faint);
  padding: 4px 8px;
  border-radius: 6px;
}

.pin-toggle.on {
  color: var(--accent);
  background: var(--accent-soft);
}

.scope-toggle {
  font-size: 12px;
  color: var(--text-faint);
  padding: 4px 8px;
  border-radius: 6px;
}

.scope-toggle.on {
  color: #b45309;
  background: #fef3c7;
}

@media (prefers-color-scheme: dark) {
  .scope-toggle.on {
    color: #fcd34d;
    background: #451a03;
  }
}

.danger {
  margin-left: 4px;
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
  font-size: 24px;
  font-weight: 650;
  padding: 4px 0 14px;
}

.todos {
  flex: 1;
  overflow: auto;
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.todo {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 8px 6px;
  border-radius: 8px;
}

.todo:hover {
  background: var(--bg-soft);
}

.todo input[type='checkbox'] {
  width: 16px;
  height: 16px;
  accent-color: var(--accent);
}

.todo-text {
  flex: 1;
  border: none;
  background: transparent;
  outline: none;
  padding: 4px 0;
}

.done .todo-text {
  text-decoration: line-through;
  color: var(--text-faint);
}

.todo.overdue .todo-text {
  color: #dc2626;
}

.todo.overdue .due {
  color: #dc2626;
}

.hint {
  font-size: 11px;
  color: var(--accent);
}

.repeat {
  border: 1px solid transparent;
  background: transparent;
  color: var(--text-faint);
  font-size: 12px;
  border-radius: 6px;
  padding: 3px 4px;
}

.repeat:hover {
  border-color: var(--border);
}

.due {
  border: 1px solid transparent;
  background: transparent;
  color: var(--text-faint);
  font-size: 12px;
  border-radius: 6px;
  padding: 3px 6px;
}

.due:hover {
  border-color: var(--border);
}

.remove {
  color: var(--text-faint);
  opacity: 0;
  padding: 2px 6px;
}

.todo:hover .remove {
  opacity: 1;
}

.add {
  align-self: flex-start;
  color: var(--accent);
  padding: 8px 6px;
  margin-top: 6px;
  border-radius: 8px;
}

.add:hover {
  background: var(--accent-soft);
}
</style>
