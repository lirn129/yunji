<script setup lang="ts">
import { onBeforeUnmount, reactive, ref } from 'vue'
import { invoke } from '@tauri-apps/api/core'
import { open, save } from '@tauri-apps/plugin-dialog'
import type { Attachment, ItemRow, NotePayload } from '../lib/types'
import { downloadBlob, errorMessage, uploadBlob } from '../lib/api'
import { useSession } from '../stores/session'

const props = defineProps<{ item: ItemRow }>()
const session = useSession()

function parse(payload: string): NotePayload {
  try {
    const parsed = JSON.parse(payload) as NotePayload
    return {
      title: parsed.title ?? '',
      body: parsed.body ?? '',
      tags: parsed.tags ?? [],
      attachments: parsed.attachments ?? [],
      pinned: parsed.pinned ?? false,
    }
  } catch {
    return { title: '', body: '', tags: [] }
  }
}

const draft = reactive<NotePayload>(parse(props.item.payload))
const saved = ref(true)
const confirming = ref(false)
const attaching = ref(false)
const attachmentError = ref('')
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

function humanSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
  return `${(bytes / 1024 / 1024).toFixed(2)} MB`
}

async function addAttachment() {
  const org = session.currentOrg
  if (!org) return
  attachmentError.value = ''
  const picked = await open({ multiple: false, title: '选择要加密上传的附件' })
  const path = Array.isArray(picked) ? picked[0] : picked
  if (!path) return

  attaching.value = true
  try {
    const file = await invoke<{ name: string; size: number; data: string }>('read_file', { path })
    const id = crypto.randomUUID()
    const sealed = await invoke<string>('seal_blob', { omk: org.omk, blobId: id, data: file.data })
    await uploadBlob(org.org_id, id, sealed)

    draft.attachments = [...(draft.attachments ?? []), { id, name: file.name, size: file.size }]
    scheduleSave()
  } catch (error) {
    attachmentError.value = errorMessage(error)
  } finally {
    attaching.value = false
  }
}

async function downloadAttachment(attachment: Attachment) {
  const org = session.currentOrg
  if (!org) return
  attachmentError.value = ''
  try {
    const sealed = await downloadBlob(org.org_id, attachment.id)
    const plain = await invoke<string>('open_blob', { omk: org.omk, blobId: attachment.id, data: sealed })
    const target = await save({ defaultPath: attachment.name })
    if (!target) return
    await invoke('save_file', { path: target, data: plain })
  } catch (error) {
    attachmentError.value = errorMessage(error)
  }
}

function removeAttachment(id: string) {
  draft.attachments = (draft.attachments ?? []).filter((a) => a.id !== id)
  scheduleSave()
}

function togglePin() {
  draft.pinned = !draft.pinned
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
      <span class="kind">笔记</span>
      <span class="state">{{ saved ? '已保存' : '编辑中…' }}</span>
      <span v-if="item.dirty" class="dirty">待同步</span>
      <button class="pin-toggle" :class="{ on: draft.pinned }" @click="togglePin">
        {{ draft.pinned ? '📌 已置顶' : '📌 置顶' }}
      </button>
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

    <div class="attach">
      <div class="attach-head">
        <span>附件 {{ draft.attachments?.length ?? 0 }}</span>
        <button class="attach-add" :disabled="attaching" @click="addAttachment">
          {{ attaching ? '加密上传中…' : '＋ 添加附件' }}
        </button>
      </div>
      <div v-for="attachment in draft.attachments" :key="attachment.id" class="attach-row">
        <span class="attach-name">{{ attachment.name }}</span>
        <span class="attach-size">{{ humanSize(attachment.size) }}</span>
        <button @click="downloadAttachment(attachment)">保存</button>
        <button class="attach-remove" @click="removeAttachment(attachment.id)">✕</button>
      </div>
      <p v-if="attachmentError" class="attach-error">{{ attachmentError }}</p>
    </div>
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
.attach {
  border-top: 1px solid var(--border);
  padding-top: 10px;
  margin-top: 10px;
}

.attach-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  font-size: 12px;
  color: var(--text-faint);
}

.attach-add {
  font-size: 12px;
  color: var(--accent);
  padding: 3px 8px;
  border-radius: 6px;
}

.attach-add:hover:not(:disabled) {
  background: var(--accent-soft);
}

.attach-row {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 5px 4px;
  font-size: 12.5px;
}

.attach-row:hover {
  background: var(--bg-soft);
  border-radius: 6px;
}

.attach-name {
  flex: 1;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.attach-size {
  color: var(--text-faint);
  font-size: 11px;
}

.attach-row button {
  color: var(--accent);
  font-size: 12px;
  padding: 2px 6px;
  border-radius: 5px;
}

.attach-remove {
  color: var(--text-faint) !important;
}

.attach-error {
  color: var(--danger);
  font-size: 12px;
  margin: 6px 0 0;
}
</style>
