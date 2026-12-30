<script setup lang="ts">
import { computed, defineAsyncComponent, nextTick, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { invoke } from '@tauri-apps/api/core'
import { listen, type UnlistenFn } from '@tauri-apps/api/event'
import { open, save } from '@tauri-apps/plugin-dialog'
import type { Attachment, ItemRow, ItemScope, NotePayload } from '../lib/types'
import { api, downloadBlob, errorMessage, uploadBlob } from '../lib/api'
import { openAttachment, sealAttachment } from '../lib/blobCrypto'
import { b64ToBlobUrl, bytesToB64, formatSize, mimeFromName } from '../lib/files'
import {
  attachmentRef,
  humanSize,
  kindOfAttachment,
  MAX_ATTACHMENT_BYTES,
  referencedAttachmentIds,
  removeAttachmentRefs,
} from '../lib/attachments'
import { useSession } from '../stores/session'
import { formatMetaTime, loadItemMeta } from '../lib/meta'
import { useEditLock } from '../lib/editLock'
import ItemPermissions from './ItemPermissions.vue'
import ItemHistory from './ItemHistory.vue'
import CommentPanel from './CommentPanel.vue'
import FilePreviewDialog from './FilePreviewDialog.vue'
import ActionSheet from './ActionSheet.vue'
import { EyeOff, GitMerge, Globe, History, KeyRound, Lock, MessageSquare, MoreHorizontal, Pin, ShieldCheck, Trash2, Unlock } from 'lucide-vue-next'
import PasswordMenu from './PasswordMenu.vue'
import LockConfirm from './LockConfirm.vue'
import ConflictDialog from './ConflictDialog.vue'
// Milkdown 体积较大，按需加载，避免拖慢启动
const MarkdownEditor = defineAsyncComponent(() => import('./MarkdownEditor.vue'))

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
      conflictOf: parsed.conflictOf,
      conflictAt: parsed.conflictAt,
    }
  } catch {
    return { title: '', body: '', tags: [], attachments: [], pinned: false }
  }
}

const draft = reactive<NotePayload>(parse(props.item.payload))
const scope = ref<ItemScope>(props.item.scope ?? 'org')
/** 编辑器自己的同步基线：保存时只用它，不跟随 props.item 的最新 rev，避免旧草稿覆盖新版本 */
const baseRev = ref(props.item.rev)
const basePayload = ref(props.item.base_payload)
const saved = ref(true)
const confirming = ref(false)
const attaching = ref(false)
const attachmentError = ref('')

const tagInput = ref('')
const thumbs = reactive<Record<string, string>>({})
const zoom = ref<{ attachment: Attachment; url: string } | null>(null)
const previewAttachment = ref<Attachment | null>(null)
const storageInfo = ref<{ used: number; quota: number } | null>(null)
const uploadProgress = ref<{ stage: string; progress: number } | null>(null)
const activeUploadId = ref('')
const pendingUpload = ref<{ path: string; name: string; insertInline: boolean; blobId: string } | null>(null)
let unlistenUpload: UnlistenFn | undefined
const showAcl = ref(false)
const metaLine = ref('')
const showHistory = ref(false)
const showSheet = ref(false)
const titleRef = ref<HTMLTextAreaElement | null>(null)
const markdownRef = ref<{
  insertAttachment: (id: string, label: string) => void
  removeAttachment: (id: string) => void
} | null>(null)
function lookupAttachment(id: string): Attachment | undefined {
  return (draft.attachments ?? []).find((item) => item.id === id)
}
const mediaUrls = new Map<string, Promise<string>>()
const insertedIds = computed(() => referencedAttachmentIds(draft.body))

/** 标题用 textarea 自动增高，手机上长标题可以换行而不是被截断。 */
function resizeTitle() {
  const element = titleRef.value
  if (!element) return
  element.style.height = 'auto'
  element.style.height = `${element.scrollHeight}px`
}

function onTitleInput() {
  scheduleSave()
  resizeTitle()
}

function focusBody() {
  const editor = document.querySelector<HTMLElement>('.milkdown .ProseMirror')
  editor?.focus()
}

onMounted(resizeTitle)
watch(() => draft.title, () => void nextTick(resizeTitle))

const sheetActions = computed(() => [
  { key: 'pin', label: draft.pinned ? '取消置顶' : '置顶' },
  { key: 'scope', label: scope.value === 'private' ? '改为组织可见' : '改为仅自己可见' },
  { key: 'lock', label: editLocked.value ? '临时解锁编辑' : '锁定编辑' },
  { key: 'password', label: props.item.locked ? '修改 / 移除条目密码' : '设置条目密码' },
  { key: 'acl', label: '条目权限' },
  { key: 'comments', label: '讨论' },
  { key: 'history', label: '修改历史' },
  { key: 'delete', label: confirming.value ? '再次点击确认删除' : '删除', danger: true },
])

function onSheetAction(key: string) {
  showSheet.value = false
  switch (key) {
    case 'pin': togglePin(); break
    case 'scope': void toggleScope(); break
    case 'lock': editLocked.value ? requestUnlock() : lockEditing(); break
    case 'password': showLock.value = true; break
    case 'acl': showAcl.value = true; break
    case 'comments': showComments.value = true; break
    case 'history': showHistory.value = true; break
    case 'delete': void remove(); break
  }
}
const showComments = ref(false)
const showLock = ref(false)
const showConflict = ref(false)
let timer: number | undefined

const imageAttachments = computed(() =>
  (draft.attachments ?? []).filter((a) => (a.kind ?? kindOfAttachment(a)) === 'image'),
)
const fileAttachments = computed(() =>
  (draft.attachments ?? []).filter((a) => (a.kind ?? kindOfAttachment(a)) !== 'image'),
)

function scheduleSave() {
  if (readOnly.value) return
  saved.value = false
  window.clearTimeout(timer)
  timer = window.setTimeout(flush, 400)
}

async function flush() {
  const item: ItemRow = {
    item_id: props.item.item_id,
    org_id: props.item.org_id,
    item_type: props.item.item_type,
    payload: JSON.stringify(draft),
    scope: scope.value,
    base_payload: basePayload.value,
    locked: props.item.locked,
    rev: baseRev.value,
    dirty: true,
    deleted: false,
    updated_at: new Date().toISOString(),
  }
  await session.saveItem(item)
  saved.value = true
}

/**
 * 同步结果回写时更新编辑器：
 * - 内容与当前草稿一致：只是本地保存/推送成功的回显，推进基线；
 * - 内容不同且本地没有待保存改动：载入远端或自动合并后的内容；
 * - 内容不同但本地正在编辑：保留草稿和旧基线，稍后保存时由同步层做三方合并。
 */
watch(
  () => [props.item.rev, props.item.payload, props.item.base_payload, props.item.scope] as const,
  () => {
    const incoming = parse(props.item.payload)
    if (JSON.stringify(incoming) === JSON.stringify(draft)) {
      baseRev.value = props.item.rev
      basePayload.value = props.item.base_payload
      if (props.item.scope) scope.value = props.item.scope
      return
    }
    if (!saved.value) return
    Object.assign(draft, incoming)
    baseRev.value = props.item.rev
    basePayload.value = props.item.base_payload
    scope.value = props.item.scope ?? scope.value
    saved.value = true
  },
)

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

/** 附件明文只解密到内存 Blob URL，并在同一笔记内复用缓存。 */
async function resolveAttachment(attachment: Attachment): Promise<string> {
  const cached = mediaUrls.get(attachment.id)
  if (cached) return cached
  const org = session.currentOrg
  if (!org) throw new Error('尚未选择组织')
  const pending = (async () => {
    const sealed = await downloadBlob(org.org_id, attachment.id)
    const plain = await openAttachment(org, scope.value, attachment.id, sealed)
    return b64ToBlobUrl(plain, attachment.mime || mimeFromName(attachment.name))
  })()
  mediaUrls.set(attachment.id, pending)
  try {
    return await pending
  } catch (error) {
    mediaUrls.delete(attachment.id)
    throw error
  }
}

function releaseAttachmentUrl(id: string) {
  const pending = mediaUrls.get(id)
  if (pending) {
    mediaUrls.delete(id)
    void pending.then((url) => URL.revokeObjectURL(url)).catch(() => undefined)
  }
  delete thumbs[id]
}

async function loadThumb(attachment: Attachment) {
  if (thumbs[attachment.id]) return
  if ((attachment.kind ?? kindOfAttachment(attachment)) !== 'image') return
  try {
    thumbs[attachment.id] = await resolveAttachment(attachment)
  } catch {
    // 解密失败或网络异常时显示占位
  }
}

function loadAllThumbs() {
  for (const attachment of draft.attachments ?? []) void loadThumb(attachment)
}

async function openAttachmentPreview(attachment: Attachment) {
  attachmentError.value = ''
  if ((attachment.kind ?? kindOfAttachment(attachment)) === 'image') {
    try {
      const url = thumbs[attachment.id] ?? (await resolveAttachment(attachment))
      thumbs[attachment.id] = url
      zoom.value = { attachment, url }
    } catch (error) {
      attachmentError.value = errorMessage(error)
    }
    return
  }
  previewAttachment.value = attachment
}

function openZoom(attachment: Attachment) {
  void openAttachmentPreview(attachment)
}

async function loadStorageInfo() {
  const org = session.currentOrg
  if (!org) return
  try {
    const res = await api.storage(org.org_id)
    storageInfo.value = { used: res.data.used, quota: res.data.quota }
  } catch {
    // 配额信息不可用时不影响编辑
  }
}

function insertAttachmentIntoBody(attachment: Attachment) {
  if (readOnly.value) return requestUnlock()
  attachmentError.value = ''
  if (!markdownRef.value) {
    attachmentError.value = '编辑器尚未就绪，请稍后再试'
    return
  }
  markdownRef.value.insertAttachment(attachment.id, attachment.name)
}

/** 文件选择上传：加密与上传在 Rust 侧完成，正文可以立即插入引用。 */
async function runAttachmentUpload(path: string, name: string, insertInline: boolean, blobId: string) {
  const org = session.currentOrg
  if (!org) return
  activeUploadId.value = blobId
  pendingUpload.value = { path, name, insertInline, blobId }
  uploadProgress.value = { stage: '准备上传', progress: 0 }
  attaching.value = true
  attachmentError.value = ''
  try {
    const mime = mimeFromName(name)
    const size = await invoke<number>('upload_attachment_file', {
      path,
      orgId: org.org_id,
      blobId,
      scope: scope.value,
      omk: scope.value === 'org' ? org.omk : null,
    })
    if (size > MAX_ATTACHMENT_BYTES) throw new Error('文件超过 100 MiB 限制')
    const attachment: Attachment = {
      id: blobId,
      name,
      size,
      mime,
      kind: kindOfAttachment({ name, mime }),
    }
    draft.attachments = [...(draft.attachments ?? []), attachment]
    if (insertInline) insertAttachmentIntoBody(attachment)
    scheduleSave()
    if (attachment.kind === 'image') void loadThumb(attachment)
    void loadStorageInfo()
    pendingUpload.value = null
  } catch (error) {
    const message = errorMessage(error)
    attachmentError.value = message.includes('已取消上传') ? '已取消上传，可点击重试' : message
  } finally {
    attaching.value = false
    activeUploadId.value = ''
    uploadProgress.value = null
  }
}

async function addAttachment(insertInline = false) {
  if (readOnly.value) return requestUnlock()
  if (attaching.value) return
  attachmentError.value = ''
  const picked = await open({ multiple: false, title: '选择要加密上传的文件' })
  const path = Array.isArray(picked) ? picked[0] : picked
  if (!path) return
  const name = path.split(/[\\/]/).pop() || '附件'
  await runAttachmentUpload(path, name, insertInline, crypto.randomUUID())
}

function cancelUpload() {
  if (activeUploadId.value) void invoke('cancel_attachment_upload', { blobId: activeUploadId.value })
}

function retryUpload() {
  const pending = pendingUpload.value
  if (!pending || attaching.value) return
  void runAttachmentUpload(pending.path, pending.name, pending.insertInline, pending.blobId)
}

/** 编辑器内粘贴/拖拽图片上传，返回可写入 Markdown 的 yunji:// 引用。 */
async function uploadImageFile(file: File): Promise<string> {
  if (readOnly.value) {
    requestUnlock()
    throw new Error('当前笔记已锁定')
  }
  if (file.size > MAX_ATTACHMENT_BYTES) throw new Error('文件超过 100 MiB 限制')
  const org = session.currentOrg
  if (!org) throw new Error('尚未选择组织')
  const id = crypto.randomUUID()
  const name = file.name || `图片-${new Date().toISOString().slice(0, 19).replace(/[:T]/g, '-')}.png`
  const mime = file.type || mimeFromName(name)
  const raw = new Uint8Array(await file.arrayBuffer())
  const sealed = await sealAttachment(org, scope.value, id, bytesToB64(raw))
  await uploadBlob(org.org_id, id, sealed)
  const attachment: Attachment = {
    id,
    name,
    size: file.size,
    mime,
    kind: kindOfAttachment({ name, mime }),
  }
  draft.attachments = [...(draft.attachments ?? []), attachment]
  scheduleSave()
  if (attachment.kind === 'image') void loadThumb(attachment)
  void loadStorageInfo()
  return attachmentRef(id)
}

async function saveAttachmentToDisk(attachment: Attachment): Promise<void> {
  const org = session.currentOrg
  if (!org) return
  const sealed = await downloadBlob(org.org_id, attachment.id)
  const plain = await openAttachment(org, scope.value, attachment.id, sealed)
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
  if (markdownRef.value) markdownRef.value.removeAttachment(attachment.id)
  else draft.body = removeAttachmentRefs(draft.body, attachment.id)
  scheduleSave()
  const org = session.currentOrg
  if (!org) return
  // 冲突副本/其他条目仍引用同一附件时不能删除服务端密文
  const usedElsewhere =
    session.items.some((item) => item.item_id !== props.item.item_id && item.payload.includes(attachment.id)) ||
    session.deletedItems.some((item) => item.item_id !== props.item.item_id && item.payload.includes(attachment.id))
  if (!usedElsewhere) {
    try {
      await api.deleteBlob(org.org_id, attachment.id)
    } catch {
      // 服务端可能已被其他设备删除，忽略
    }
  }
  releaseAttachmentUrl(attachment.id)
  void loadStorageInfo()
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

onMounted(async () => {
  loadAllThumbs()
  void loadStorageInfo()
  unlistenUpload = await listen<{ blobId: string; stage: string; progress: number }>(
    'attachment-upload',
    (event) => {
      if (event.payload.blobId !== activeUploadId.value) return
      uploadProgress.value = { stage: event.payload.stage, progress: event.payload.progress }
    },
  )
  const org = session.currentOrg
  if (!org) return
  const meta = await loadItemMeta(org.org_id, props.item.item_id, props.item.updated_at)
  const who = meta.author ? `最后由 ${meta.author} 修改` : '最后修改'
  metaLine.value = `${who} · ${formatMetaTime(meta.updatedAt)}`
})
watch(
  () => (draft.attachments ?? []).map((a) => a.id).join(','),
  () => loadAllThumbs(),
)
onBeforeUnmount(() => {
  window.clearTimeout(timer)
  if (!saved.value) void flush()
  unlistenUpload?.()
  for (const pending of mediaUrls.values()) {
    void pending.then((url) => URL.revokeObjectURL(url)).catch(() => undefined)
  }
  mediaUrls.clear()
})
</script>

<template>
  <div class="editor-shell">
    <header class="bar">
      <span class="kind">笔记</span>
      <span class="state">{{ saved ? '已保存' : '编辑中…' }}</span>
      <span v-if="item.dirty" class="dirty">待同步</span>

      <div class="bar-actions">
        <button class="icon-btn" :class="{ on: draft.pinned }" title="置顶" @click="togglePin">
          <Pin :size="15" />
        </button>
        <button
          class="icon-btn"
          :class="{ on: scope === 'private' }"
          :title="scope === 'private' ? '仅自己可见' : '组织可见'"
          @click="toggleScope"
        >
          <EyeOff v-if="scope === 'private'" :size="15" />
          <Globe v-else :size="15" />
        </button>
        <button
          class="icon-btn"
          :class="{ locked: editLocked }"
          :title="editLocked ? '已锁定编辑（点击临时解锁）' : '锁定编辑'"
          @click="editLocked ? requestUnlock() : lockEditing()"
        >
          <Lock v-if="editLocked" :size="15" />
          <Unlock v-else :size="15" />
        </button>
        <button
          class="icon-btn"
          :class="{ on: item.locked }"
          :title="item.locked ? '密码保护' : '设置密码'"
          @click="showLock = true"
        >
          <KeyRound :size="15" />
        </button>
        <button class="icon-btn" title="权限" @click="showAcl = true">
          <ShieldCheck :size="15" />
        </button>
        <button class="icon-btn" title="讨论" @click="showComments = true">
          <MessageSquare :size="15" />
        </button>
        <button class="icon-btn" title="修改历史" @click="showHistory = true">
          <History :size="15" />
        </button>
        <span class="bar-sep" />
        <button
          class="icon-btn danger"
          :title="confirming ? '再次点击确认删除' : '删除'"
          @click="remove"
        >
          <Trash2 :size="15" />
        </button>
        <button class="icon-btn mobile-more" title="更多操作" @click="showSheet = true">
          <MoreHorizontal :size="17" />
        </button>
      </div>
    </header>

    <div v-if="draft.conflictOf" class="conflict-banner">
      <GitMerge :size="15" />
      <span>这条内容与另一台设备的修改发生冲突</span>
      <button @click="showConflict = true">对比合并</button>
    </div>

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

    <textarea
      ref="titleRef"
      v-model="draft.title"
      class="title"
      rows="1"
      placeholder="无标题"
      :readonly="readOnly"
      @input="onTitleInput"
      @keydown.enter.exact.prevent="focusBody"
      @beforeinput="blockEdit"
    />
    <p v-if="metaLine" class="meta-line">{{ metaLine }}</p>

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

    <MarkdownEditor
      ref="markdownRef"
      v-model="draft.body"
      :readonly="readOnly"
      :attachments="draft.attachments ?? []"
      :lookup-attachment="lookupAttachment"
      :resolve-attachment="resolveAttachment"
      :open-attachment="openAttachmentPreview"
      :download-attachment="downloadAttachment"
      :upload-image="uploadImageFile"
      @update:model-value="scheduleSave"
      @request-unlock="requestUnlock"
    />

    <div class="attach">
      <div class="attach-head">
        <span>
          附件 {{ draft.attachments?.length ?? 0 }} · 支持图片/音频/视频/文档
          <template v-if="storageInfo">
            · 组织空间 {{ humanSize(storageInfo.used) }} / {{ humanSize(storageInfo.quota) }}
          </template>
        </span>
        <div class="attach-actions">
          <button class="attach-add" :disabled="attaching" @click="addAttachment(true)">
            {{ attaching ? '加密上传中…' : '＋ 插入文件' }}
          </button>
          <button class="attach-add secondary" :disabled="attaching" @click="addAttachment(false)">
            添加附件
          </button>
        </div>
      </div>
      <div v-if="attaching && uploadProgress" class="upload-row">
        <div class="upload-bar">
          <span :style="{ width: `${Math.round(uploadProgress.progress * 100)}%` }" />
        </div>
        <span class="upload-stage">{{ uploadProgress.stage }} {{ Math.round(uploadProgress.progress * 100) }}%</span>
        <button class="upload-cancel" @click="cancelUpload">取消</button>
      </div>

      <div v-if="imageAttachments.length" class="thumbs">
        <div v-for="attachment in imageAttachments" :key="attachment.id" class="thumb-wrap">
          <button class="thumb" :title="attachment.name" @click="openZoom(attachment)">
            <img v-if="thumbs[attachment.id]" :src="thumbs[attachment.id]" :alt="attachment.name" />
            <span v-else class="thumb-loading">解密中…</span>
          </button>
          <button
            class="thumb-insert"
            :class="{ done: insertedIds.has(attachment.id) }"
            @click="insertAttachmentIntoBody(attachment)"
          >
            {{ insertedIds.has(attachment.id) ? '已插入' : '插入正文' }}
          </button>
        </div>
      </div>

      <div v-for="attachment in fileAttachments" :key="attachment.id" class="attach-row">
        <span class="attach-name">{{ attachment.name }}</span>
        <span v-if="insertedIds.has(attachment.id)" class="attach-badge">已插入</span>
        <span class="attach-size">{{ formatSize(attachment.size) }}</span>
        <button @click="insertAttachmentIntoBody(attachment)">插入正文</button>
        <button @click="openAttachmentPreview(attachment)">预览</button>
        <button @click="downloadAttachment(attachment)">保存</button>
        <button class="attach-remove" @click="removeAttachment(attachment)">✕</button>
      </div>

      <div v-if="attachmentError" class="attach-error">
        <span>{{ attachmentError }}</span>
        <button v-if="pendingUpload && !attaching" class="upload-retry" @click="retryUpload">重试上传</button>
      </div>
    </div>

    <FilePreviewDialog
      v-if="previewAttachment"
      :attachment="previewAttachment"
      :resolve="resolveAttachment"
      :download="downloadAttachment"
      @close="previewAttachment = null"
    />

    <ItemPermissions v-if="showAcl" :item="item" @close="showAcl = false" />
    <CommentPanel v-if="showComments" :item="item" @close="showComments = false" />
    <ItemHistory v-if="showHistory" :item="item" @close="showHistory = false" />
    <ActionSheet
      v-if="showSheet"
      title="条目操作"
      :actions="sheetActions"
      @close="showSheet = false"
      @select="onSheetAction"
    />
    <LockConfirm v-if="lockConfirming" @confirm="confirmUnlock" @cancel="cancelUnlock" />
    <ConflictDialog
      v-if="showConflict && draft.conflictOf"
      :item="item"
      :original-id="draft.conflictOf"
      @close="showConflict = false"
      @resolved="
        () => {
          showConflict = false
          session.unlockNonce += 1
        }
      "
    />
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
  min-height: 0;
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



.meta-btn:disabled,
.pin-toggle:disabled,
.scope-toggle:disabled {
  opacity: 0.45;
  cursor: not-allowed;
}

.conflict-banner {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
  margin-bottom: 10px;
  padding: 8px 12px;
  border-radius: 10px;
  border: 1px solid #f3d9b8;
  background: #fffaf2;
  color: #8a5a1e;
  font-size: 12px;
}

.conflict-banner button {
  margin-left: auto;
  padding: 3px 10px;
  border-radius: 999px;
  background: #f7e3c8;
  color: #7a4a12;
  font-size: 11.5px;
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

.preview :deep(h1),
.preview :deep(h2),
.preview :deep(ul),
.preview :deep(th),
.attach {
  border-top: 1px solid var(--border);
  padding-top: 10px;
  margin-top: 10px;
}

.attach-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  flex-wrap: wrap;
  font-size: 12px;
  color: var(--text-faint);
}

.attach-actions {
  display: flex;
  align-items: center;
  gap: 4px;
}

.attach-add {
  font-size: 12px;
  color: var(--accent);
  padding: 3px 8px;
  border-radius: 6px;
}

.attach-add.secondary {
  color: var(--text-soft);
}

.attach-add:hover:not(:disabled) {
  background: var(--accent-soft);
}

.thumbs {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
  padding: 8px 0;
}

.thumb-wrap {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 4px;
  width: 88px;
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

.thumb-insert {
  font-size: 11px;
  color: var(--accent);
  padding: 2px 6px;
  border-radius: 6px;
  white-space: nowrap;
}

.thumb-insert:hover {
  background: var(--accent-soft);
}

.thumb-insert.done {
  color: var(--text-faint);
}

.attach-badge {
  font-size: 10.5px;
  color: var(--accent);
  background: var(--accent-soft);
  border-radius: 999px;
  padding: 1px 7px;
  flex-shrink: 0;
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
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
  color: var(--danger);
  font-size: 12px;
  margin: 6px 0 0;
}

.upload-row {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: 8px;
  font-size: 11.5px;
  color: var(--text-soft);
}

.upload-bar {
  flex: 1;
  height: 6px;
  border-radius: 999px;
  background: var(--bg-hover);
  overflow: hidden;
}

.upload-bar span {
  display: block;
  height: 100%;
  border-radius: inherit;
  background: var(--accent);
  transition: width 0.15s linear;
}

.upload-stage {
  flex-shrink: 0;
  font-variant-numeric: tabular-nums;
}

.upload-cancel,
.upload-retry {
  font-size: 11.5px;
  color: var(--accent);
  padding: 2px 7px;
  border-radius: 6px;
  flex-shrink: 0;
}

.upload-cancel:hover,
.upload-retry:hover {
  background: var(--accent-soft);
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

/* ---------- 视觉精修 ---------- */
.editor-shell {
  padding: 20px 32px 20px;
}

.bar {
  gap: 8px;
  padding-bottom: 14px;
  margin-bottom: 16px;
  border-bottom: 1px solid var(--border);
  flex-wrap: wrap;
}

.kind {
  white-space: nowrap;
  flex-shrink: 0;
  font-size: 10.5px;
  letter-spacing: 1.2px;
  font-weight: 650;
  color: var(--accent-strong);
  background: var(--accent-soft);
  padding: 3px 9px;
}

.state,
.dirty,
.count {
  font-size: 11.5px;
  color: var(--text-faint);
}

.bar-actions {
  margin-left: auto;
  display: flex;
  align-items: center;
  gap: 2px;
}

.bar-sep {
  width: 1px;
  height: 18px;
  background: var(--border);
  margin: 0 5px;
}

.mobile-more {
  display: none;
}

@media (max-width: 900px) {
  .bar-actions .icon-btn:not(.mobile-more),
  .bar-actions .bar-sep {
    display: none;
  }

  .mobile-more {
    display: inline-flex;
  }

  /* 手机端「更多」固定在右上角，状态文字可以自然换行，避免挤压标题/分类 */
  .bar {
    position: relative;
    flex-wrap: wrap;
    padding-right: 46px;
  }

  .bar-actions {
    position: absolute;
    top: 0;
    right: 0;
    margin-left: 0;
  }

  .state,
  .dirty,
  .count {
    white-space: nowrap;
    font-size: 11px;
  }
}

.icon-btn.on {
  color: var(--accent);
  background: var(--accent-soft);
}

.title {
  font-size: 30px;
  font-weight: 700;
  letter-spacing: -0.4px;
  padding: 2px 0 8px;
}

.meta-line {
  margin: -4px 0 8px;
  font-size: 11.5px;
  color: var(--text-faint);
  font-variant-numeric: tabular-nums;
}

.tags {
  gap: 6px;
  padding-bottom: 12px;
}

.tag {
  background: var(--bg-soft);
  color: var(--text-soft);
  font-size: 11px;
}

.tag:hover {
  color: var(--accent-strong);
}

.tag-input {
  font-size: 12px;
}

.attach {
  margin-top: 14px;
  padding-top: 12px;
  border-top: 1px dashed var(--border);
}

.attach-head {
  color: var(--text-faint);
  font-size: 11.5px;
}

.attach-add {
  border-radius: 999px;
  padding: 3px 10px;
}

.lock-banner {
  border: 1px solid #f2d3ba;
  background: #fff8f1;
  border-radius: 10px;
  padding: 8px 12px;
}

.todo {
  border-radius: 10px;
  padding: 8px 6px;
}

.todo:hover {
  background: var(--bg-inset);
}

.todo input[type='checkbox'] {
  accent-color: var(--accent);
}

.add {
  border-radius: 10px;
  padding: 8px 10px;
}

.submit {
  border-radius: 10px;
}

@media (max-width: 900px) {
  .editor-shell {
    padding: 14px 16px calc(44px + env(safe-area-inset-bottom, 0px));
  }

  .is-android .editor-shell {
    padding-bottom: 76px;
  }

  .title {
    font-size: 24px;
  }

  .bar {
    gap: 6px;
    padding-bottom: 10px;
    margin-bottom: 12px;
  }

  .bar-actions {
    width: auto;
    margin-left: 0;
    justify-content: flex-end;
    padding-top: 0;
    border-top: none;
  }
}

.title {
  display: block;
  width: 100%;
  resize: none;
  overflow: hidden;
  line-height: 1.25;
  font-family: inherit;
}
</style>
