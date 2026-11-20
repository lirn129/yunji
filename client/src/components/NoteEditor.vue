<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { invoke } from '@tauri-apps/api/core'
import { open, save } from '@tauri-apps/plugin-dialog'
import { openUrl } from '@tauri-apps/plugin-opener'
import type { Attachment, ItemRow, ItemScope, NotePayload } from '../lib/types'
import { api, downloadBlob, errorMessage, uploadBlob } from '../lib/api'
import { b64ToBlobUrl, formatSize, isImageMime, mimeFromName } from '../lib/files'
import { renderMarkdown } from '../lib/markdown'
import { useSession } from '../stores/session'
import { useEditLock } from '../lib/editLock'
import ItemPermissions from './ItemPermissions.vue'
import ItemHistory from './ItemHistory.vue'
import PasswordMenu from './PasswordMenu.vue'
import LockConfirm from './LockConfirm.vue'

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
      editingLocked: parsed.editingLocked ?? false,
    }
  } catch {
    return { title: '', body: '', tags: [], attachments: [], pinned: false }
  }
}

const draft = reactive<NotePayload>(parse(props.item.payload))
const scope = ref<ItemScope>(props.item.scope ?? 'org')
const saved = ref(true)
const confirming = ref(false)
const attaching = ref(false)
const attachmentError = ref('')
// 默认渲染 Markdown；空白笔记才直接进源码，避免空白页无从下手
const mode = ref<'edit' | 'preview'>(draft.body.trim() ? 'preview' : 'edit')
const bodyEl = ref<HTMLTextAreaElement | null>(null)

async function showSource() {
  mode.value = 'edit'
  await nextTick()
  bodyEl.value?.focus()
}

function showPreview() {
  mode.value = 'preview'
}
const tagInput = ref('')
const thumbs = reactive<Record<string, string>>({})
const zoom = ref<{ attachment: Attachment; url: string } | null>(null)
const showAcl = ref(false)
const showHistory = ref(false)
const showLock = ref(false)
let timer: number | undefined

const previewHtml = computed(() => renderMarkdown(draft.body))

const imageAttachments = computed(() =>
  (draft.attachments ?? []).filter((a) => isImageMime(a.mime ?? mimeFromName(a.name))),
)
const fileAttachments = computed(() =>
  (draft.attachments ?? []).filter((a) => !isImageMime(a.mime ?? mimeFromName(a.name))),
)

function scheduleSave() {
  if (readOnly.value) return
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

const {
  locked: editLocked,
  readOnly,
  confirming: lockConfirming,
  lock: lockEditing,
  removeLock,
  requestUnlock,
  confirmUnlock,
  cancelUnlock,
  relock,
} = useEditLock(draft, flush)

/** 只拦截“修改”动作；点击、拖选、复制不受影响。 */
function blockEdit(event: Event) {
  if (!readOnly.value) return
  event.preventDefault()
  requestUnlock()
}

async function toggleScope() {
  if (readOnly.value) return requestUnlock()
  scope.value = scope.value === 'org' ? 'private' : 'org'
  window.clearTimeout(timer)
  await flush()
  session.status = scope.value === 'private' ? '已设为仅自己可见' : '已设为组织可见'
}

function togglePin() {
  if (readOnly.value) return requestUnlock()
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
  if (readOnly.value) return requestUnlock()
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

async function loadThumb(attachment: Attachment) {
  if (thumbs[attachment.id]) return
  const org = session.currentOrg
  if (!org) return
  const mime = attachment.mime ?? mimeFromName(attachment.name)
  if (!isImageMime(mime)) return
  try {
    const sealed = await downloadBlob(org.org_id, attachment.id)
    const plain = await invoke<string>('open_blob', { omk: org.omk, blobId: attachment.id, data: sealed })
    thumbs[attachment.id] = b64ToBlobUrl(plain, mime)
  } catch {
    // 解密失败或网络异常时显示占位
  }
}

function loadAllThumbs() {
  for (const attachment of draft.attachments ?? []) void loadThumb(attachment)
}

function openZoom(attachment: Attachment) {
  const url = thumbs[attachment.id]
  if (url) zoom.value = { attachment, url }
}

async function addAttachment() {
  if (readOnly.value) return requestUnlock()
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

    draft.attachments = [
      ...(draft.attachments ?? []),
      { id, name: file.name, size: file.size, mime: mimeFromName(file.name) },
    ]
    scheduleSave()
    await loadThumb(draft.attachments[draft.attachments.length - 1])
  } catch (error) {
    attachmentError.value = errorMessage(error)
  } finally {
    attaching.value = false
  }
}

async function saveAttachmentToDisk(attachment: Attachment): Promise<void> {
  const org = session.currentOrg
  if (!org) return
  const sealed = await downloadBlob(org.org_id, attachment.id)
  const plain = await invoke<string>('open_blob', { omk: org.omk, blobId: attachment.id, data: sealed })
  const target = await save({ defaultPath: attachment.name })
  if (!target) return
  await invoke('save_file', { path: target, data: plain })
}

async function downloadAttachment(attachment: Attachment) {
  attachmentError.value = ''
  try {
    await saveAttachmentToDisk(attachment)
  } catch (error) {
    attachmentError.value = errorMessage(error)
  }
}

async function removeAttachment(attachment: Attachment) {
  if (readOnly.value) return requestUnlock()
  draft.attachments = (draft.attachments ?? []).filter((a) => a.id !== attachment.id)
  scheduleSave()
  const org = session.currentOrg
  if (!org) return
  try {
    await api.deleteBlob(org.org_id, attachment.id)
  } catch {
    // 服务端可能已被其他设备删除，忽略
  }
  if (thumbs[attachment.id]) {
    URL.revokeObjectURL(thumbs[attachment.id])
    delete thumbs[attachment.id]
  }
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

onMounted(loadAllThumbs)
watch(
  () => (draft.attachments ?? []).map((a) => a.id).join(','),
  () => loadAllThumbs(),
)
onBeforeUnmount(() => {
  window.clearTimeout(timer)
  if (!saved.value) void flush()
  for (const url of Object.values(thumbs)) URL.revokeObjectURL(url)
})
</script>

<template>
  <div class="editor-shell">
    <header class="bar">
      <span class="kind">笔记</span>
      <span class="state">{{ saved ? '已保存' : '编辑中…' }}</span>
      <span v-if="item.dirty" class="dirty">待同步</span>

      <button
        v-if="mode === 'preview'"
        class="source-link"
        title="查看/编辑 Markdown 源码"
        @click="showSource"
      >
        &lt;/&gt; 源码
      </button>
      <button v-else class="source-link active" @click="showPreview">预览</button>

      <button class="pin-toggle" :class="{ on: draft.pinned }" @click="togglePin">
        {{ draft.pinned ? '📌 已置顶' : '📌 置顶' }}
      </button>
      <button class="meta-btn" @click="showAcl = true">权限</button>
      <button class="meta-btn" @click="showHistory = true">历史</button>
      <button v-if="!editLocked" class="meta-btn" @click="lockEditing">🔒 锁定编辑</button>
      <button v-else class="meta-btn locked" @click="requestUnlock">🔓 已锁定</button>
      <button class="meta-btn" @click="showLock = true">{{ item.locked ? '🔑 密码' : '🔒 加密' }}</button>
      <button class="scope-toggle" :class="{ on: scope === 'private' }" @click="toggleScope">
        {{ scope === 'private' ? '🔒 仅自己' : '👥 组织可见' }}
      </button>
      <button class="danger" @click="remove">{{ confirming ? '确认删除？' : '删除' }}</button>
    </header>

    <div v-if="editLocked" class="lock-banner">
      <template v-if="readOnly">
        <span>🔒 已锁定编辑，防止误改</span>
        <button @click="requestUnlock">临时解锁</button>
        <button class="link" @click="removeLock">取消锁定</button>
      </template>
      <template v-else>
        <span>🔓 已临时解锁，离开该条目后自动重新锁定</span>
        <button @click="relock">重新锁定</button>
      </template>
    </div>

    <input
      v-model="draft.title"
      class="title"
      placeholder="无标题"
      :readonly="readOnly"
      @input="scheduleSave"
      @beforeinput="blockEdit"
    />

    <div class="tags">
      <span v-for="tag in draft.tags" :key="tag" class="tag">
        #{{ tag }}
        <button class="tag-x" @click="removeTag(tag)">✕</button>
      </span>
      <input
        v-model="tagInput"
        class="tag-input"
        placeholder="添加标签，回车确认"
        :readonly="readOnly"
        @keydown="onTagKey"
        @beforeinput="blockEdit"
        @blur="addTag"
      />
    </div>

    <textarea
      v-if="mode === 'edit'"
      ref="bodyEl"
      v-model="draft.body"
      class="body"
      placeholder="开始写点什么…支持 Markdown，可切到「预览」查看效果"
      spellcheck="false"
      :readonly="readOnly"
      @input="scheduleSave"
      @beforeinput="blockEdit"
    />
    <div v-else class="preview markdown-body" @click="onPreviewClick" v-html="previewHtml" />

    <div class="attach">
      <div class="attach-head">
        <span>附件 {{ draft.attachments?.length ?? 0 }}</span>
        <button class="attach-add" :disabled="attaching" @click="addAttachment">
          {{ attaching ? '加密上传中…' : '＋ 添加附件' }}
        </button>
      </div>

      <div v-if="imageAttachments.length" class="thumbs">
        <button
          v-for="attachment in imageAttachments"
          :key="attachment.id"
          class="thumb"
          :title="attachment.name"
          @click="openZoom(attachment)"
        >
          <img v-if="thumbs[attachment.id]" :src="thumbs[attachment.id]" :alt="attachment.name" />
          <span v-else class="thumb-loading">解密中…</span>
        </button>
      </div>

      <div v-for="attachment in fileAttachments" :key="attachment.id" class="attach-row">
        <span class="attach-name">{{ attachment.name }}</span>
        <span class="attach-size">{{ formatSize(attachment.size) }}</span>
        <button @click="downloadAttachment(attachment)">保存</button>
        <button class="attach-remove" @click="removeAttachment(attachment)">✕</button>
      </div>

      <p v-if="attachmentError" class="attach-error">{{ attachmentError }}</p>
    </div>

    <ItemPermissions v-if="showAcl" :item="item" @close="showAcl = false" />
    <ItemHistory v-if="showHistory" :item="item" @close="showHistory = false" />
    <LockConfirm v-if="lockConfirming" @confirm="confirmUnlock" @cancel="cancelUnlock" />
    <PasswordMenu
      v-if="showLock"
      :item="item"
      @close="showLock = false"
      @done="(message) => (session.status = message)"
    />

    <div v-if="zoom" class="lightbox" @click="zoom = null">
      <img :src="zoom.url" :alt="zoom.attachment.name" />
      <div class="lightbox-bar">
        <span>{{ zoom.attachment.name }}</span>
        <button @click.stop="downloadAttachment(zoom.attachment)">保存到本地</button>
      </div>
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
  gap: 8px;
  margin-bottom: 10px;
  flex-wrap: wrap;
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

.source-link {
  font-size: 11px;
  color: var(--text-faint);
  padding: 4px 7px;
  border-radius: 6px;
  opacity: 0.75;
}

.source-link:hover {
  opacity: 1;
  background: var(--bg-hover);
  color: var(--text-soft);
}

.source-link.active {
  color: var(--accent);
  opacity: 1;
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

.meta-btn.locked {
  color: #b45309;
  background: #fef3c7;
}

@media (prefers-color-scheme: dark) {
  .meta-btn.locked {
    color: #fcd34d;
    background: #451a03;
  }
}

.meta-btn:disabled,
.pin-toggle:disabled,
.scope-toggle:disabled {
  opacity: 0.45;
  cursor: not-allowed;
}

.lock-banner {
  display: flex;
  align-items: center;
  gap: 12px;
  flex-wrap: wrap;
  font-size: 12px;
  color: var(--text-soft);
  background: var(--bg-soft);
  border: 1px dashed var(--border);
  border-radius: 9px;
  padding: 7px 12px;
  margin-bottom: 10px;
}

.lock-banner button {
  color: var(--accent);
  font-size: 12px;
}

.lock-banner .link {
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

.thumbs {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  padding: 8px 0;
}

.thumb {
  width: 88px;
  height: 88px;
  border-radius: 8px;
  overflow: hidden;
  border: 1px solid var(--border);
  background: var(--bg-soft);
  display: grid;
  place-items: center;
  padding: 0;
}

.thumb img {
  width: 100%;
  height: 100%;
  object-fit: cover;
}

.thumb-loading {
  font-size: 10px;
  color: var(--text-faint);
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

.lightbox {
  position: fixed;
  inset: 0;
  background: rgba(8, 10, 16, 0.82);
  display: grid;
  place-items: center;
  z-index: 200;
  padding: 40px;
}

.lightbox img {
  max-width: 90vw;
  max-height: 78vh;
  border-radius: 10px;
  box-shadow: 0 20px 60px rgba(0, 0, 0, 0.5);
}

.lightbox-bar {
  position: absolute;
  bottom: 24px;
  display: flex;
  align-items: center;
  gap: 14px;
  color: #e5e7eb;
  font-size: 12.5px;
}

.lightbox-bar button {
  color: #fff;
  background: rgba(255, 255, 255, 0.16);
  padding: 6px 12px;
  border-radius: 999px;
}
</style>
