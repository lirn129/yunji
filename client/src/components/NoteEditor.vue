<script setup lang="ts">
import { computed, onBeforeUnmount, reactive, ref } from 'vue'
import { invoke } from '@tauri-apps/api/core'
import { open, save } from '@tauri-apps/plugin-dialog'
import { openUrl } from '@tauri-apps/plugin-opener'
import type { Attachment, ItemRow, NotePayload } from '../lib/types'
import { downloadBlob, errorMessage, uploadBlob } from '../lib/api'
import { renderMarkdown } from '../lib/markdown'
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
    return { title: '', body: '', tags: [], attachments: [], pinned: false }
  }
}

const draft = reactive<NotePayload>(parse(props.item.payload))
const saved = ref(true)
const confirming = ref(false)
const attaching = ref(false)
const attachmentError = ref('')
const mode = ref<'edit' | 'preview'>('edit')
const tagInput = ref('')
let timer: number | undefined

const previewHtml = computed(() => renderMarkdown(draft.body))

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

function togglePin() {
  draft.pinned = !draft.pinned
  scheduleSave()
}

function addTag() {
  const tag = tagInput.value.trim().replace(/^#/, '').slice(0, 24)
  tagInput.value = ''
  if (!tag || draft.tags.includes(tag)) return
  draft.tags.push(tag)
  scheduleSave()
}

function onTagKey(event: KeyboardEvent) {
  if (event.key === 'Enter' || event.key === ',') {
    event.preventDefault()
    addTag()
  }
  if (event.key === 'Backspace' && !tagInput.value && draft.tags.length > 0) {
    draft.tags.pop()
    scheduleSave()
  }
}

function removeTag(tag: string) {
  draft.tags = draft.tags.filter((t) => t !== tag)
  scheduleSave()
}

function onPreviewClick(event: MouseEvent) {
  const target = event.target as HTMLElement
  if (target.tagName !== 'A') return
  const href = target.getAttribute('href')
  if (!href) return
  event.preventDefault()
  if (/^https?:\/\//i.test(href)) void openUrl(href)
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

      <div class="mode-switch">
        <button :class="{ active: mode === 'edit' }" @click="mode = 'edit'">编辑</button>
        <button :class="{ active: mode === 'preview' }" @click="mode = 'preview'">预览</button>
      </div>

      <button class="pin-toggle" :class="{ on: draft.pinned }" @click="togglePin">
        {{ draft.pinned ? '📌 已置顶' : '📌 置顶' }}
      </button>
      <button class="danger" @click="remove">{{ confirming ? '确认删除？' : '删除' }}</button>
    </header>

    <input v-model="draft.title" class="title" placeholder="无标题" @input="scheduleSave" />

    <div class="tags">
      <span v-for="tag in draft.tags" :key="tag" class="tag">
        #{{ tag }}
        <button class="tag-x" @click="removeTag(tag)">✕</button>
      </span>
      <input
        v-model="tagInput"
        class="tag-input"
        placeholder="添加标签，回车确认"
        @keydown="onTagKey"
        @blur="addTag"
      />
    </div>

    <textarea
      v-if="mode === 'edit'"
      v-model="draft.body"
      class="body"
      placeholder="开始写点什么…支持 Markdown，可切到「预览」查看效果"
      spellcheck="false"
      @input="scheduleSave"
    />
    <div v-else class="preview markdown-body" @click="onPreviewClick" v-html="previewHtml" />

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

.mode-switch {
  display: flex;
  gap: 2px;
  background: var(--bg-soft);
  border-radius: 7px;
  padding: 2px;
}

.mode-switch button {
  font-size: 12px;
  padding: 3px 9px;
  border-radius: 5px;
  color: var(--text-soft);
}

.mode-switch button.active {
  background: var(--bg-panel);
  color: var(--text);
  box-shadow: var(--shadow);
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
  padding: 4px 0 6px;
}

.tags {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
  padding-bottom: 10px;
}

.tag {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 11.5px;
  color: var(--accent);
  background: var(--accent-soft);
  border-radius: 999px;
  padding: 2px 8px;
}

.tag-x {
  font-size: 9px;
  opacity: 0.6;
}

.tag-x:hover {
  opacity: 1;
}

.tag-input {
  border: none;
  background: transparent;
  outline: none;
  font-size: 12px;
  color: var(--text);
  min-width: 120px;
  padding: 2px 0;
}

.tag-input::placeholder {
  color: var(--text-faint);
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

.preview {
  flex: 1;
  overflow: auto;
  line-height: 1.8;
  font-size: 15px;
}

.preview :deep(h1),
.preview :deep(h2),
.preview :deep(h3) {
  line-height: 1.35;
  margin: 1em 0 0.5em;
}

.preview :deep(h1) {
  font-size: 1.6em;
}

.preview :deep(h2) {
  font-size: 1.35em;
}

.preview :deep(h3) {
  font-size: 1.15em;
}

.preview :deep(p) {
  margin: 0.6em 0;
}

.preview :deep(ul),
.preview :deep(ol) {
  padding-left: 1.4em;
  margin: 0.6em 0;
}

.preview :deep(blockquote) {
  margin: 0.8em 0;
  padding: 2px 12px;
  border-left: 3px solid var(--border);
  color: var(--text-soft);
}

.preview :deep(code) {
  background: var(--bg-soft);
  border-radius: 4px;
  padding: 1px 5px;
  font-size: 0.9em;
  font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
}

.preview :deep(pre) {
  background: var(--bg-soft);
  border-radius: 8px;
  padding: 12px;
  overflow: auto;
}

.preview :deep(pre code) {
  background: transparent;
  padding: 0;
}

.preview :deep(a) {
  color: var(--accent);
  text-decoration: underline;
}

.preview :deep(table) {
  border-collapse: collapse;
  margin: 0.8em 0;
}

.preview :deep(th),
.preview :deep(td) {
  border: 1px solid var(--border);
  padding: 4px 10px;
}

.preview :deep(img) {
  max-width: 100%;
  border-radius: 8px;
}

.preview :deep(hr) {
  border: none;
  border-top: 1px solid var(--border);
  margin: 1.2em 0;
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
