<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { invoke } from '@tauri-apps/api/core'
import { listen, type UnlistenFn } from '@tauri-apps/api/event'
import { open, save } from '@tauri-apps/plugin-dialog'
import type { Attachment, ItemRow, ItemScope, OrgDetail, TodoEntry, TodoPayload } from '../lib/types'
import { REPEAT_OPTIONS, nextOccurrence, normalizeRepeat } from '../lib/repeat'
import { useSession } from '../stores/session'
import { formatMetaTime, loadItemMeta, loadOrgMembers } from '../lib/meta'
import { sortMembers } from '../lib/members'
import { useEditLock } from '../lib/editLock'
import { api, downloadBlob, errorMessage } from '../lib/api'
import { openAttachment } from '../lib/blobCrypto'
import { mimeFromName } from '../lib/files'
import { humanSize, kindOfAttachment, MAX_ATTACHMENT_BYTES } from '../lib/attachments'
import { removeCachedAttachment, resolveAttachmentUrl, resolveThumbnailUrl } from '../lib/mediaCache'
import ItemPermissions from './ItemPermissions.vue'
import ItemHistory from './ItemHistory.vue'
import CommentPanel from './CommentPanel.vue'
import FilePreviewDialog from './FilePreviewDialog.vue'
import ActionSheet from './ActionSheet.vue'
import { CalendarClock, EyeOff, GitMerge, Globe, History, KeyRound, Lock, MessageSquare, MoreHorizontal, Pin, ShieldCheck, Trash2, Unlock, Users } from 'lucide-vue-next'
import PasswordMenu from './PasswordMenu.vue'
import LockConfirm from './LockConfirm.vue'
import ConflictDialog from './ConflictDialog.vue'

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
        assignee: entry.assignee ?? '',
      })),
      pinned: parsed.pinned ?? false,
      editingLocked: parsed.editingLocked ?? false,
      attachments: parsed.attachments ?? [],
      ...(parsed.tags ? { tags: parsed.tags } : {}),
      conflictOf: parsed.conflictOf,
      conflictAt: parsed.conflictAt,
    }
  } catch {
    return { title: '', items: [], pinned: false }
  }
}

const draft = reactive<TodoPayload>(parse(props.item.payload))
const scope = ref<ItemScope>(props.item.scope ?? 'org')
/** 编辑器自己的同步基线：保存时只用它，不跟随 props.item 的最新 rev，避免旧草稿覆盖新版本 */
const baseRev = ref(props.item.rev)
const basePayload = ref(props.item.base_payload)
const saved = ref(true)
const confirming = ref(false)
let timer: number | undefined

const remaining = computed(() => draft.items.filter((i) => !i.done).length)
const hint = ref('')
const showAcl = ref(false)
const metaLine = ref('')
const showHistory = ref(false)
const showSheet = ref(false)
/** 手机端每行待办的「截止/重复」默认收起，按需展开。 */
const expandedMeta = ref<Record<string, boolean>>({})
const titleRef = ref<HTMLTextAreaElement | null>(null)
const members = ref<OrgDetail['members']>([])
const attaching = ref(false)
const attachmentError = ref('')
const previewAttachment = ref<Attachment | null>(null)
const thumbs = reactive<Record<string, string>>({})
const uploadProgress = ref<{ stage: string; progress: number } | null>(null)
const activeUploadId = ref('')
const pendingUpload = ref<{ path: string; name: string; blobId: string } | null>(null)
let unlistenUpload: UnlistenFn | undefined

function memberName(accountId: string): string {
  const member = members.value.find((m) => m.accountId === accountId)
  return member?.displayName || `${accountId.slice(0, 6)}…`
}

function isKnownMember(accountId: string): boolean {
  return members.value.some((m) => m.accountId === accountId)
}

function memberNameIncludingLeaver(accountId: string): string {
  const name = memberName(accountId)
  return isKnownMember(accountId) ? name : `${name}（已离开）`
}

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

function focusFirstTodo() {
  document.querySelector<HTMLInputElement>('.todo-text')?.focus()
}

onMounted(resizeTitle)

function metaVisible(entry: TodoEntry): boolean {
  return (
    Boolean(expandedMeta.value[entry.id]) ||
    Boolean(entry.due) ||
    Boolean(entry.assignee) ||
    normalizeRepeat(entry.repeat) !== 'none'
  )
}

function toggleMeta(entry: TodoEntry) {
  expandedMeta.value = { ...expandedMeta.value, [entry.id]: !expandedMeta.value[entry.id] }
}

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

function isOverdue(entry: { done: boolean; due?: string | null }): boolean {
  if (entry.done || !entry.due) return false
  const ts = new Date(entry.due).getTime()
  return !Number.isNaN(ts) && ts <= Date.now()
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

/** 只拦截“修改”动作；选中与复制不受影响。 */
function blockEdit(event: Event) {
  if (!readOnly.value) return
  event.preventDefault()
  requestUnlock()
}

function onToggleClick(event: MouseEvent) {
  if (readOnly.value) {
    event.preventDefault()
    requestUnlock()
  }
}

function addItem() {
  if (readOnly.value) {
    requestUnlock()
    return
  }
  draft.items.push({ id: crypto.randomUUID(), text: '', done: false, due: null, assignee: '' })
  scheduleSave()
}

function removeItem(id: string) {
  if (readOnly.value) return requestUnlock()
  draft.items = draft.items.filter((i) => i.id !== id)
  scheduleSave()
}

function toggle(entry: TodoEntry) {
  if (readOnly.value) return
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

/** ACL 变更后按新的读取成员重新封装条目密钥并同步 */
async function onAclSaved() {
  await flush()
  await session.sync()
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

async function resolveAttachment(attachment: Attachment): Promise<string> {
  const org = session.currentOrg
  if (!org) throw new Error('尚未选择组织')
  return resolveAttachmentUrl(org, scope.value, attachment)
}

async function loadTodoThumb(attachment: Attachment) {
  if (thumbs[attachment.id]) return
  if ((attachment.kind ?? kindOfAttachment(attachment)) !== 'image') return
  const org = session.currentOrg
  if (!org) return
  try {
    thumbs[attachment.id] = await resolveThumbnailUrl(org, scope.value, attachment)
  } catch {
    // 缩略图失败时在列表中显示占位
  }
}

function loadTodoThumbs() {
  for (const attachment of draft.attachments ?? []) void loadTodoThumb(attachment)
}

function releaseAttachmentUrl(id: string) {
  const org = session.currentOrg
  if (org) removeCachedAttachment(org.org_id, id)
  delete thumbs[id]
}

async function runTodoUpload(path: string, name: string, blobId: string) {
  const org = session.currentOrg
  if (!org) return
  activeUploadId.value = blobId
  pendingUpload.value = { path, name, blobId }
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
    const attachment: Attachment = { id: blobId, name, size, mime, kind: kindOfAttachment({ name, mime }), format: 'chunked' }
    draft.attachments = [...(draft.attachments ?? []), attachment]
    scheduleSave()
    if (attachment.kind === 'image') void loadTodoThumb(attachment)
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

async function addTodoAttachment() {
  if (readOnly.value) return requestUnlock()
  if (attaching.value) return
  attachmentError.value = ''
  const picked = await open({ multiple: false, title: '选择要加密上传的附件' })
  const path = Array.isArray(picked) ? picked[0] : picked
  if (!path) return
  const name = path.split(/[\\/]/).pop() || '附件'
  await runTodoUpload(path, name, crypto.randomUUID())
}

function cancelUpload() {
  if (activeUploadId.value) void invoke('cancel_attachment_upload', { blobId: activeUploadId.value })
}

function retryUpload() {
  const pending = pendingUpload.value
  if (!pending || attaching.value) return
  void runTodoUpload(pending.path, pending.name, pending.blobId)
}

async function downloadTodoAttachment(attachment: Attachment) {
  const org = session.currentOrg
  if (!org) return
  attachmentError.value = ''
  try {
    const sealed = await downloadBlob(org.org_id, attachment.id)
    const plain = await openAttachment(org, scope.value, attachment.id, sealed, attachment.format)
    const target = await save({ defaultPath: attachment.name })
    if (!target) return
    await invoke('save_file', { path: target, data: plain })
  } catch (error) {
    attachmentError.value = errorMessage(error)
  }
}

function openTodoAttachmentPreview(attachment: Attachment) {
  previewAttachment.value = attachment
}

async function removeTodoAttachment(attachment: Attachment) {
  if (readOnly.value) return requestUnlock()
  draft.attachments = (draft.attachments ?? []).filter((a) => a.id !== attachment.id)
  scheduleSave()
  const org = session.currentOrg
  if (org) {
    const usedElsewhere =
      session.items.some((item) => item.item_id !== props.item.item_id && item.payload.includes(attachment.id)) ||
      session.deletedItems.some((item) => item.item_id !== props.item.item_id && item.payload.includes(attachment.id))
    if (!usedElsewhere) {
      try {
        await api.deleteBlob(org.org_id, attachment.id)
      } catch {
        // 忽略：可能已被其他设备删除
      }
    }
  }
  releaseAttachmentUrl(attachment.id)
}

onMounted(async () => {
  loadTodoThumbs()
  unlistenUpload = await listen<{ blobId: string; stage: string; progress: number }>(
    'attachment-upload',
    (event) => {
      if (event.payload.blobId !== activeUploadId.value) return
      uploadProgress.value = { stage: event.payload.stage, progress: event.payload.progress }
    },
  )
  const org = session.currentOrg
  if (!org) return
  const [meta, list] = await Promise.all([
    loadItemMeta(org.org_id, props.item.item_id, props.item.updated_at),
    loadOrgMembers(org.org_id).catch(() => [] as OrgDetail['members']),
  ])
  members.value = sortMembers(list)
  const who = meta.author ? `最后由 ${meta.author} 修改` : '最后修改'
  metaLine.value = `${who} · ${formatMetaTime(meta.updatedAt)}`
})

watch(
  () => (draft.attachments ?? []).map((a) => a.id).join(','),
  () => loadTodoThumbs(),
)

onBeforeUnmount(() => {
  window.clearTimeout(timer)
  if (!saved.value) void flush()
  unlistenUpload?.()
})
</script>

<template>
  <div class="editor-shell">
    <header class="bar">
      <span class="kind">待办</span>
      <span class="state">{{ saved ? '已保存' : '编辑中…' }}</span>
      <span class="count">剩余 {{ remaining }} / {{ draft.items.length }}</span>
      <span v-if="hint" class="hint">{{ hint }}</span>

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
      placeholder="待办清单标题"
      :readonly="readOnly"
      @input="onTitleInput"
      @keydown.enter.exact.prevent="focusFirstTodo"
      @beforeinput="blockEdit"
    />

    <div class="todos">
      <div
        v-for="entry in draft.items"
        :key="entry.id"
        class="todo"
        :class="{ done: entry.done, overdue: isOverdue(entry) }"
      >
        <input type="checkbox" :checked="entry.done" @click="onToggleClick($event)" @change="toggle(entry)" />
        <input
          v-model="entry.text"
          class="todo-text"
          placeholder="要做的事…"
          :readonly="readOnly"
          @input="scheduleSave"
          @beforeinput="blockEdit"
        />
        <span v-if="entry.assignee" class="assignee-chip" :title="`负责人：${memberNameIncludingLeaver(entry.assignee)}`">
          <Users :size="12" />
          {{ entry.assignee === session.identity?.account_id ? '我负责' : memberName(entry.assignee) }}
        </span>
        <button
          class="meta-toggle"
          :class="{ on: metaVisible(entry) }"
          title="负责人、截止时间与重复"
          @click="toggleMeta(entry)"
        >
          <CalendarClock :size="15" />
        </button>
        <div v-show="metaVisible(entry)" class="todo-meta">
          <span class="meta-label">负责人</span>
          <select v-model="entry.assignee" class="assignee-select" :disabled="readOnly" @change="scheduleSave">
            <option value="">未指派</option>
            <option v-if="entry.assignee && !isKnownMember(entry.assignee)" :value="entry.assignee">
              {{ memberNameIncludingLeaver(entry.assignee) }}
            </option>
            <option v-for="member in members" :key="member.accountId" :value="member.accountId">
              {{ member.displayName || `${member.accountId.slice(0, 6)}…` }}{{ member.accountId === session.identity?.account_id ? '（我）' : '' }}
            </option>
          </select>
          <span class="meta-label">截止</span>
          <input v-model="entry.due" type="datetime-local" class="due" :disabled="readOnly" @change="scheduleSave" />
          <span class="meta-label">重复</span>
          <select v-model="entry.repeat" class="repeat" :disabled="readOnly" @change="scheduleSave">
            <option v-for="option in REPEAT_OPTIONS" :key="option.value" :value="option.value">
              {{ option.label }}
            </option>
          </select>
        </div>
        <button class="remove" @click="removeItem(entry.id)">✕</button>
      </div>
      <button class="add" @click="addItem">＋ 添加一项</button>
    </div>

    <div class="attach">
      <div class="attach-head">
        <span>附件 {{ draft.attachments?.length ?? 0 }}</span>
        <button class="attach-add" :disabled="attaching" @click="addTodoAttachment">
          {{ attaching ? '加密上传中…' : '＋ 添加附件' }}
        </button>
      </div>
      <div v-if="attaching && uploadProgress" class="upload-row">
        <div class="upload-bar">
          <span :style="{ width: `${Math.round(uploadProgress.progress * 100)}%` }" />
        </div>
        <span class="upload-stage">{{ uploadProgress.stage }} {{ Math.round(uploadProgress.progress * 100) }}%</span>
        <button class="upload-cancel" @click="cancelUpload">取消</button>
      </div>
      <div v-for="attachment in draft.attachments ?? []" :key="attachment.id" class="attach-row">
        <img
          v-if="thumbs[attachment.id]"
          :src="thumbs[attachment.id]"
          class="attach-thumb"
          :alt="attachment.name"
        />
        <span class="attach-name">{{ attachment.name }}</span>
        <span class="attach-size">{{ humanSize(attachment.size) }}</span>
        <button @click="openTodoAttachmentPreview(attachment)">预览</button>
        <button @click="downloadTodoAttachment(attachment)">保存</button>
        <button class="attach-remove" @click="removeTodoAttachment(attachment)">✕</button>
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
      :download="downloadTodoAttachment"
      @close="previewAttachment = null"
    />

    <ItemPermissions v-if="showAcl" :item="item" @close="showAcl = false" @saved="onAclSaved" />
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

.meta-btn.locked {
  color: #b45309;
  background: #fef3c7;
}



.meta-btn:disabled,
.pin-toggle:disabled,
.scope-toggle:disabled,
.remove:disabled {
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
  margin-left: 4px;
  color: var(--danger);
  font-size: 12px;
  padding: 4px 8px;
  border-radius: 6px;
}

.danger:hover {
  background: var(--bg-hover);
}

.meta-line {
  margin: -6px 0 8px;
  font-size: 11.5px;
  color: var(--text-faint);
  font-variant-numeric: tabular-nums;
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
  flex-wrap: wrap;
  gap: 6px 10px;
  padding: 8px 6px;
  border-radius: 8px;
}

.meta-toggle {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 28px;
  height: 28px;
  border-radius: 7px;
  color: var(--text-faint);
  flex-shrink: 0;
}

.meta-toggle.on {
  color: var(--accent);
  background: var(--accent-soft);
}

.todo-meta {
  display: flex;
  align-items: center;
  gap: 6px;
  margin-left: 26px;
  flex-wrap: wrap;
}

.meta-label {
  font-size: 11px;
  color: var(--text-faint);
}

.assignee-chip {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  max-width: 140px;
  padding: 1px 7px;
  border-radius: 999px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 11px;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  flex-shrink: 0;
}

.assignee-select {
  border: 1px solid transparent;
  background: transparent;
  color: var(--text-soft);
  font-size: 12px;
  border-radius: 6px;
  padding: 3px 4px;
  max-width: 150px;
}

.assignee-select:hover:not(:disabled) {
  border-color: var(--border);
}

.assignee-select:focus {
  border-color: var(--accent);
  outline: none;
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
  flex-shrink: 0;
}

.todo:hover .remove {
  opacity: 1;
}

@media (hover: none) {
  .remove {
    opacity: 1;
  }
}

.add {
  align-self: flex-start;
  color: var(--accent);
  padding: 8px 6px;
  margin-top: 6px;
  border-radius: 8px;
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
  gap: 8px;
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
  gap: 8px;
  padding: 5px 4px;
  font-size: 12.5px;
}

.attach-row:hover {
  background: var(--bg-soft);
  border-radius: 6px;
}

.attach-thumb {
  width: 32px;
  height: 32px;
  border-radius: 6px;
  object-fit: cover;
  border: 1px solid var(--border);
  background: var(--bg-soft);
  flex-shrink: 0;
}

.attach-name {
  flex: 1;
  min-width: 0;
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

.add:hover {
  background: var(--accent-soft);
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
  color: var(--ok);
  background: var(--ok-soft);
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

  .todo {
    display: grid;
    grid-template-columns: 20px minmax(0, 1fr) 30px 30px;
    grid-template-areas:
      'check text toggle remove'
      '.     meta meta   meta';
    align-items: center;
    gap: 4px 6px;
    padding: 9px 2px;
  }

  .todo > input[type='checkbox'] {
    grid-area: check;
  }

  .todo-text {
    grid-area: text;
    min-width: 0;
  }

  .meta-toggle {
    grid-area: toggle;
    width: 30px;
    height: 30px;
  }

  .remove {
    grid-area: remove;
    opacity: 1;
    font-size: 14px;
  }

  .todo-meta {
    grid-area: meta;
    grid-column: 2 / -1;
    margin-left: 0;
    gap: 4px 8px;
  }

  .todo-meta .due,
  .todo-meta .repeat {
    font-size: 12px;
    min-height: 32px;
    padding: 3px 7px;
  }

  .todo-meta .due {
    min-width: 150px;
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
