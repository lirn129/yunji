<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { invoke } from '@tauri-apps/api/core'
import { getVersion } from '@tauri-apps/api/app'
import { save } from '@tauri-apps/plugin-dialog'
import {
  Activity as ActivityIcon,
  Bell,
  CheckSquare,
  EyeOff,
  FilePlus2,
  FileText,
  KeyRound,
  ListChecks,
  ListPlus,
  ListTodo,
  Check,
  Lock,
  Pin,
  LogIn,
  MoreHorizontal,
  Plus,
  Search,
  Settings,
  Settings2,
  ShieldAlert,
  Trash2,
  UserCheck,
  UserPlus,
  Users,
} from 'lucide-vue-next'
import { useSession } from './stores/session'
import { api, errorMessage, platform, serverUrl, setServerUrl } from './lib/api'
import { loadActivity, type DecryptedActivity } from './lib/activity'
import { humanSize } from './lib/attachments'
import { exportArchive, exportPlaintext } from './lib/export'
import { sortMembers } from './lib/members'
import { notifyLocal } from './lib/reminders'
import { ACCENTS, prefs, setAccent, setDensity } from './lib/appearance'
import QRCode from 'qrcode'
import type { InviteRow, ItemRow, OrgDetail, TodoView } from './lib/types'
import SetupView from './components/SetupView.vue'
import NoteEditor from './components/NoteEditor.vue'
import TodoEditor from './components/TodoEditor.vue'
import Modal from './components/Modal.vue'
import ActionSheet from './components/ActionSheet.vue'
import ActivityFeed from './components/ActivityFeed.vue'
import VirtualList from './components/VirtualList.vue'
import UnlockPanel from './components/UnlockPanel.vue'
import EmptyState from './components/EmptyState.vue'
import Onboarding from './components/Onboarding.vue'
import ShortcutsDialog from './components/ShortcutsDialog.vue'
import IdentityQrDialog from './components/IdentityQrDialog.vue'
import BackupDialog from './components/BackupDialog.vue'

const session = useSession()
const appVersion = ref(__APP_VERSION__)
let feedTimer: number | undefined

onMounted(() => {
  void getVersion()
    .then((value) => {
      if (value) appVersion.value = value
    })
    .catch(() => undefined)
  applyListWidth()
  mobileQuery = window.matchMedia('(max-width: 900px)')
  isMobile.value = mobileQuery.matches
  mobileQuery.addEventListener('change', onMobileQueryChange)
  if (isDesktop) {
    invoke<boolean>('get_close_to_tray')
      .then((value) => (closeToTray.value = value))
      .catch(() => undefined)
  }
  window.addEventListener('keydown', onGlobalKey)
  void session.init().finally(() => void refreshFeedBadge())
  feedTimer = window.setInterval(() => {
    if (document.visibilityState === 'visible' && session.identity) void refreshFeedBadge()
  }, 90_000)
})

function onMobileQueryChange(event: MediaQueryListEvent) {
  isMobile.value = event.matches
}

onBeforeUnmount(() => {
  window.removeEventListener('keydown', onGlobalKey)
  window.clearInterval(feedTimer)
  mobileQuery?.removeEventListener('change', onMobileQueryChange)
})

watch(
  () => session.lastSyncAt,
  () => void refreshFeedBadge(),
)

watch(
  () => session.commentEvent,
  () => void refreshFeedBadge(),
)

watch(
  () => session.selectedItemId,
  () => void session.syncPresence(),
)

watch(
  () => [session.ready, session.identity, session.orgs.length] as const,
  () => {
    if (!session.ready || !session.identity) return
    if (localStorage.getItem('yunji.onboarded')) return
    if (session.orgs.length > 0) {
      localStorage.setItem('yunji.onboarded', '1')
      return
    }
    showOnboarding.value = true
  },
  { immediate: true },
)

const showCreateOrg = ref(false)
const showJoin = ref(false)
const showInvite = ref(false)
const showSettings = ref(false)
const showMembers = ref(false)
const showOrgSettings = ref(false)
const showTrash = ref(false)
const showShortcuts = ref(false)
const showIdentityQr = ref(false)
const showServerSwitch = ref(false)
const pendingServer = ref('')
const confirmRotateIdentity = ref(false)
const newIdentityText = ref('')
const showNewIdentity = ref(false)
const showFeed = ref(false)
const feedUnread = ref(0)
const showOrgSheet = ref(false)
const showOrgAdd = ref(false)
const closeToTray = ref(true)
const profiles = ref<Array<{ account_id: string; server: string; active: boolean }>>([])
const forgetTarget = ref('')
const activeAccount = ref('')
const showAddAccount = ref(false)
const addIdentityInput = ref('')
const showDeleteAccount = ref(false)
const deleteConfirm = ref('')
const isDesktop = platform() !== 'android' && platform() !== 'ios'
const isMobile = ref(false)
let mobileQuery: MediaQueryList | null = null

const presenceLabel = computed(() => {
  const others = session.presence.filter((p) => p.accountId !== session.identity?.account_id)
  if (others.length === 0) return ''
  const names = Array.from(
    new Set(others.map((p) => session.presenceNames[p.accountId] || `${p.accountId.slice(0, 4)}…`)),
  )
  const label = names.slice(0, 2).join('、') + (names.length > 2 ? ` 等 ${names.length} 人` : '')
  const onThisItem = others.some((p) => p.itemId && p.itemId === session.selectedItemId)
  return onThisItem ? `${label} 也在看这条` : `${label} 在线`
})
const showOnboarding = ref(false)
const selectMode = ref(false)
const selectedIds = ref<string[]>([])
const confirmBatchDelete = ref(false)
const searchInput = ref<HTMLInputElement | null>(null)
const listWidth = ref(Number(localStorage.getItem('yunji.listWidth')) || 336)
const resizing = ref(false)
const SNAP_POINTS = [300, 336, 400, 480]
const DEFAULT_LIST_WIDTH = 336
const inviteQr = ref('')

const isMac = /Mac|iPhone|iPad/.test(navigator.userAgent)

const query = ref('')
const orgName = ref('')
const joinText = ref('')
const inviteText = ref('')
const inviteHours = ref(72)
const inviteUses = ref(1)
const busy = ref(false)
const modalError = ref('')
const serverInput = ref(serverUrl())
const nicknameInput = ref('')
const members = ref<OrgDetail['members']>([])
const invites = ref<InviteRow[]>([])
const tab = ref<'members' | 'invites'>('members')
const renameInput = ref('')
const createPolicy = ref<'everyone' | 'admins'>('everyone')
const devices = ref<Array<{ id: string; name: string; platform: string; lastSeenAt: string; revoked: boolean }>>([])
const confirmLeave = ref(false)
const confirmDelete = ref(false)
const confirmPlain = ref(false)
const backupMode = ref<'export' | 'import' | ''>('')
const exporting = ref(false)
const pruning = ref(false)
const toast = ref('')

const accountLabel = computed(() => {
  const id = session.identity?.account_id ?? ''
  return id ? `${id.slice(0, 4)}…${id.slice(-4)}` : ''
})

const canManage = computed(() => {
  const role = session.currentOrg?.role ?? ''
  return role === 'owner' || role === 'admin'
})

const isOwner = computed(() => session.currentOrg?.role === 'owner')

const dirtyCount = computed(() => session.items.filter((item) => item.dirty).length)
const noteCount = computed(() => session.items.filter((item) => item.item_type === 'note').length)
const todoCount = computed(() => session.items.filter((item) => item.item_type === 'todo').length)
const orgOverdueTodoCount = computed(() => {
  const now = Date.now()
  return session.allTodos.filter(
    (todo) => todo.orgId === session.currentOrgId && todo.dueTs !== null && todo.dueTs <= now,
  ).length
})
const listScopeLabel = computed(() => {
  if (session.view === 'todos' && session.todoScope === 'all') return '全部组织'
  return session.currentOrg?.name ?? '未选择组织'
})
const emptyEditorHint = computed(() => {
  if (session.view === 'todos') {
    return session.todoScope === 'all' ? '从左侧勾选待办，或点击打开所在清单' : '从左侧选择一条待办'
  }
  if (session.view === 'reminders') return '提醒中心记录在左侧，点「打开」跳转到条目'
  return '从左侧选择一条笔记，或新建一条'
})

function flash(message: string) {
  toast.value = message
  window.setTimeout(() => {
    if (toast.value === message) toast.value = ''
  }, 2200)
}

async function copy(text: string, message = '已复制') {
  try {
    await navigator.clipboard.writeText(text)
    flash(message)
  } catch {
    flash('复制失败，请手动选择文本')
  }
}

function parsePayload(item: ItemRow): Record<string, unknown> {
  try {
    return JSON.parse(item.payload) as Record<string, unknown>
  } catch {
    return {}
  }
}

function titleOf(item: ItemRow): string {
  const title = parsePayload(item).title
  return typeof title === 'string' && title.trim() ? title : '未命名'
}

function tagsOf(item: ItemRow): string[] {
  const tags = parsePayload(item).tags
  return Array.isArray(tags) ? (tags as string[]) : []
}

function isPinned(item: ItemRow): boolean {
  return parsePayload(item).pinned === true
}

function isEditLocked(item: ItemRow): boolean {
  return parsePayload(item).editingLocked === true
}

function assigneeName(accountId?: string | null): string {
  if (!accountId) return ''
  if (accountId === session.identity?.account_id) return '我'
  return session.presenceNames[accountId] || `${accountId.slice(0, 6)}…`
}

function searchable(item: ItemRow): string {
  const parsed = parsePayload(item) as {
    title?: string
    body?: string
    items?: Array<{ text: string; assignee?: string | null }>
    attachments?: Array<{ name: string }>
  }
  return [
    parsed.title ?? '',
    parsed.body ?? '',
    ...(parsed.items ?? []).flatMap((i) => [i.text, assigneeName(i.assignee)]),
    ...(parsed.attachments ?? []).map((a) => a.name),
  ]
    .join(' ')
    .toLowerCase()
}

const viewKind = computed<'note' | 'todo'>(() => (session.view === 'todos' ? 'todo' : 'note'))
const kindItems = computed(() => session.sortedItems.filter((item) => item.item_type === viewKind.value))

const filteredItems = computed(() => {
  let items = kindItems.value
  if (session.view === 'notes' && session.activeTag) {
    items = items.filter((item) => tagsOf(item).includes(session.activeTag))
  }
  const q = query.value.trim().toLowerCase()
  if (q) items = items.filter((item) => searchable(item).includes(q))
  return items
})

function previewOf(item: ItemRow): string {
  const parsed = parsePayload(item) as {
    body?: string
    items?: Array<{ text: string; done: boolean; assignee?: string | null }>
  }
  if (item.item_type === 'todo') {
    const list = parsed.items ?? []
    const left = list.filter((i) => !i.done).length
    if (list.length === 0) return '空清单'
    const assignees = Array.from(new Set(list.map((i) => assigneeName(i.assignee)).filter(Boolean)))
    const suffix = assignees.length
      ? ` · 负责人 ${assignees.slice(0, 2).join('、')}${assignees.length > 2 ? '…' : ''}`
      : ''
    return `剩余 ${left} / 共 ${list.length}${suffix}`
  }
  const plain = (parsed.body ?? '')
    .replace(/<[^>]+>/g, ' ')
    .replace(/^#{1,6}\s+/gm, '')
    .replace(/[*_`>~]/g, '')
    .replace(/\[(.*?)\]\(.*?\)/g, '$1')
    .replace(/\s+/g, ' ')
    .trim()
  return plain.slice(0, 60) || '空白笔记'
}

function shortDate(iso: string): string {
  const date = new Date(iso)
  if (Number.isNaN(date.getTime())) return ''
  const now = new Date()
  return date.toDateString() === now.toDateString()
    ? date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
    : date.toLocaleDateString()
}

function dueLabel(todo: TodoView): string {
  if (todo.dueTs === null) return '无日期'
  const date = new Date(todo.dueTs)
  return `${date.toLocaleDateString()} ${date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}`
}

/** 列表超过 120 条才启用虚拟滚动，避免小列表出现空白。 */
const virtualize = computed(() => filteredItems.value.length > 120)

const onlyAssignedToMe = ref(false)
const assignedToMeCount = computed(
  () => session.allTodos.filter((t) => t.entry.assignee === session.identity?.account_id).length,
)
const visibleTodos = computed(() =>
  onlyAssignedToMe.value
    ? session.allTodos.filter((t) => t.entry.assignee === session.identity?.account_id)
    : session.allTodos,
)

const todoGroups = computed(() => {
  const now = Date.now()
  const start = new Date()
  start.setHours(0, 0, 0, 0)
  const startToday = start.getTime()
  const endToday = startToday + 24 * 3600 * 1000

  const groups: Array<{ key: string; label: string; rows: TodoView[] }> = [
    { key: 'overdue', label: '已逾期', rows: [] },
    { key: 'today', label: '今天', rows: [] },
    { key: 'later', label: '以后', rows: [] },
    { key: 'none', label: '无日期', rows: [] },
  ]

  for (const todo of visibleTodos.value) {
    if (todo.dueTs === null) groups[3].rows.push(todo)
    else if (todo.dueTs <= now) groups[0].rows.push(todo)
    else if (todo.dueTs < endToday) groups[1].rows.push(todo)
    else groups[2].rows.push(todo)
  }
  return groups.filter((group) => group.rows.length > 0)
})

async function createOrg() {
  if (!orgName.value.trim()) return
  busy.value = true
  modalError.value = ''
  try {
    await session.createOrg(orgName.value.trim())
    showCreateOrg.value = false
    orgName.value = ''
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

async function joinOrg() {
  if (!joinText.value.trim()) return
  busy.value = true
  modalError.value = ''
  try {
    await session.joinOrg(joinText.value)
    showJoin.value = false
    joinText.value = ''
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

async function createInvite() {
  busy.value = true
  modalError.value = ''
  try {
    inviteText.value = await session.createInvite(inviteUses.value, inviteHours.value)
    inviteQr.value = await QRCode.toDataURL(inviteText.value, {
      margin: 1,
      width: 220,
      color: { dark: '#211c16', light: '#fffdfa' },
    })
    if (showMembers.value) await loadInvites()
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

function closeInvite() {
  showInvite.value = false
  inviteText.value = ''
  inviteQr.value = ''
}

function applyListWidth() {
  document.documentElement.style.setProperty('--list-w', `${listWidth.value}px`)
}

function commitListWidth(width: number) {
  listWidth.value = Math.min(560, Math.max(280, Math.round(width)))
  applyListWidth()
  localStorage.setItem('yunji.listWidth', String(listWidth.value))
}

function startResize(event: PointerEvent) {
  event.preventDefault()
  resizing.value = true
  const startX = event.clientX
  const startWidth = listWidth.value

  const onMove = (moveEvent: PointerEvent) => {
    listWidth.value = Math.min(560, Math.max(280, startWidth + moveEvent.clientX - startX))
    applyListWidth()
  }
  const onUp = () => {
    window.removeEventListener('pointermove', onMove)
    window.removeEventListener('pointerup', onUp)
    resizing.value = false
    document.body.style.cursor = ''
    document.body.style.userSelect = ''

    // 吸附到最近的常用宽度
    const nearest = SNAP_POINTS.reduce((best, point) =>
      Math.abs(point - listWidth.value) < Math.abs(best - listWidth.value) ? point : best,
    )
    commitListWidth(Math.abs(nearest - listWidth.value) <= 32 ? nearest : listWidth.value)
  }

  document.body.style.cursor = 'col-resize'
  document.body.style.userSelect = 'none'
  window.addEventListener('pointermove', onMove)
  window.addEventListener('pointerup', onUp)
}

function onResizerKey(event: KeyboardEvent) {
  if (event.key === 'ArrowLeft') {
    event.preventDefault()
    commitListWidth(listWidth.value - 16)
  } else if (event.key === 'ArrowRight') {
    event.preventDefault()
    commitListWidth(listWidth.value + 16)
  } else if (event.key === 'Home') {
    event.preventDefault()
    commitListWidth(DEFAULT_LIST_WIDTH)
  }
}

function resetListWidth() {
  commitListWidth(DEFAULT_LIST_WIDTH)
}

async function downloadQr() {
  if (!inviteQr.value) return
  const target = await save({
    title: '保存邀请二维码',
    defaultPath: `yunji-${session.currentOrg?.name ?? 'invite'}.png`,
    filters: [{ name: 'PNG', extensions: ['png'] }],
  })
  if (!target) return
  const base64 = inviteQr.value.split(',')[1] ?? ''
  await invoke('save_file', { path: target, data: base64 })
  flash('二维码已保存')
}

function printInvite() {
  try {
    window.print()
  } catch {
    flash('当前平台不支持打印，请先下载二维码')
  }
}

const allSelected = computed(
  () => filteredItems.value.length > 0 && filteredItems.value.every((item) => selectedIds.value.includes(item.item_id)),
)

function isSelected(itemId: string): boolean {
  return selectedIds.value.includes(itemId)
}

function onItemClick(item: ItemRow) {
  if (selectMode.value) {
    toggleSelect(item.item_id)
    return
  }
  session.selectedItemId = item.item_id
}

function toggleSelect(itemId: string) {
  selectedIds.value = isSelected(itemId)
    ? selectedIds.value.filter((id) => id !== itemId)
    : [...selectedIds.value, itemId]
}

function toggleSelectAll() {
  selectedIds.value = allSelected.value ? [] : filteredItems.value.map((item) => item.item_id)
}

function exitSelect() {
  selectMode.value = false
  selectedIds.value = []
  confirmBatchDelete.value = false
}

async function batchPin(pinned: boolean) {
  if (!selectedIds.value.length) return
  await session.batchPin([...selectedIds.value], pinned)
  flash(pinned ? '已置顶所选条目' : '已取消置顶')
}

async function batchLock(locked: boolean) {
  if (!selectedIds.value.length) return
  await session.batchLock([...selectedIds.value], locked)
  flash(locked ? '已锁定所选条目' : '已解锁所选条目')
}

async function batchDelete() {
  if (!selectedIds.value.length) return
  if (!confirmBatchDelete.value) {
    confirmBatchDelete.value = true
    window.setTimeout(() => (confirmBatchDelete.value = false), 3000)
    return
  }
  await session.batchDelete([...selectedIds.value])
  exitSelect()
  flash('已移入回收站')
}

watch(
  () => [session.currentOrgId, session.view, session.todoScope] as const,
  () => exitSelect(),
)

watch(
  () => session.view,
  () => {
    query.value = ''
  },
)

function newNote() {
  if (!session.currentOrgId) return
  void session.newItem('note')
}

function newTodo() {
  if (!session.currentOrgId) return
  void session.newItem('todo')
}

function focusSearch() {
  if (session.view === 'reminders') session.setView('notes')
  else if (session.view === 'todos' && session.todoScope === 'all') session.setTodoScope('org')
  void nextTick(() => searchInput.value?.focus())
}

function closeAllModals() {
  showCreateOrg.value = false
  showJoin.value = false
  showInvite.value = false
  showMembers.value = false
  showOrgSettings.value = false
  showSettings.value = false
  showTrash.value = false
  showShortcuts.value = false
  showOnboarding.value = false
  showIdentityQr.value = false
  showServerSwitch.value = false
}

function onGlobalKey(event: KeyboardEvent) {
  const target = event.target as HTMLElement | null
  const typing =
    !!target &&
    (['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName) || target.isContentEditable)

  if (event.key === 'Escape') {
    closeAllModals()
    return
  }
  if (typing) return

  if (event.key === '?') {
    showShortcuts.value = true
    return
  }

  const mod = event.metaKey || event.ctrlKey
  if (!mod) return

  switch (event.key.toLowerCase()) {
    case 'k':
      event.preventDefault()
      focusSearch()
      break
    case 'n':
      event.preventDefault()
      if (event.shiftKey) newTodo()
      else newNote()
      break
    case '1':
      event.preventDefault()
      session.setView('notes')
      break
    case '2':
      event.preventDefault()
      session.setView('todos')
      break
    case '3':
      event.preventDefault()
      session.setView('reminders')
      break
  }
}

async function loadMembers() {
  modalError.value = ''
  try {
    const res = await api.orgDetail(session.currentOrgId)
    members.value = sortMembers(res.data.members)
  } catch (error) {
    modalError.value = errorMessage(error)
  }
}

async function loadInvites() {
  try {
    const res = await api.listInvites(session.currentOrgId)
    invites.value = res.data
  } catch (error) {
    modalError.value = errorMessage(error)
  }
}

async function openMembers() {
  showMembers.value = true
  tab.value = 'members'
  members.value = []
  invites.value = []
  await Promise.all([loadMembers(), loadInvites()])
}

async function exportPlain() {
  const org = session.currentOrg
  if (!org) return
  if (!confirmPlain.value) {
    confirmPlain.value = true
    window.setTimeout(() => (confirmPlain.value = false), 6000)
    return
  }
  confirmPlain.value = false
  exporting.value = true
  modalError.value = ''
  try {
    const result = await exportPlaintext(org)
    if (result) flash(`已导出 ${result.files} 个文件到 ${result.target}`)
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    exporting.value = false
  }
}

/** 管理员清理超过 7 天且未被任何可读条目引用的孤儿附件。 */
async function pruneOrphanBlobs() {
  const org = session.currentOrg
  if (!org) return
  if (!confirm(`清理你在组织「${org.name}」中上传、超过 7 天且未被引用的孤儿附件？\n请确保当前设备已完成同步；最近 7 天上传的附件和仍被引用的附件不会被删除。`)) return
  pruning.value = true
  modalError.value = ''
  try {
    await session.sync()
    const active = await invoke<ItemRow[]>('item_list', { orgId: org.org_id })
    if (active.some((item) => item.locked && !item.payload)) {
      throw new Error('组织内存在未解锁的密码条目，无法确认附件引用，已取消清理')
    }
    const keep = new Set<string>()
    const collect = (item: ItemRow) => {
      if (!item.payload) throw new Error('存在本机无法解密的条目，已取消清理')
      const parsed = JSON.parse(item.payload) as { attachments?: Array<{ id?: string }> }
      for (const attachment of parsed.attachments ?? []) {
        if (attachment?.id) keep.add(attachment.id)
      }
      for (const match of item.payload.matchAll(/yunji:\/\/file\/([0-9a-fA-F-]{36})/g)) keep.add(match[1])
    }
    for (const item of active) collect(item)
    for (const item of session.deletedItems) {
      try { collect(item) } catch { /* 回收站条目无法解析时忽略 */ }
    }
    const res = await api.pruneBlobs(org.org_id, Array.from(keep), 7)
    flash(`已清理 ${res.data.deleted} 个孤儿附件，释放 ${humanSize(res.data.freedBytes)}`)
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    pruning.value = false
  }
}

async function exportEncrypted() {
  const org = session.currentOrg
  if (!org) return
  exporting.value = true
  modalError.value = ''
  try {
    const result = await exportArchive(org)
    if (result) flash(`归档已保存：${result.target}`)
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    exporting.value = false
  }
}

async function importArchive() {
  exporting.value = true
  modalError.value = ''
  try {
    const orgId = await session.importArchive()
    if (!orgId) return
    showOrgSettings.value = false
    flash('导入完成，正在同步…')
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    exporting.value = false
  }
}

async function transferOwner() {
  if (!transferTarget.value) return
  modalError.value = ''
  busy.value = true
  try {
    await session.transferOwner(transferTarget.value.accountId)
    transferTarget.value = null
    await loadMembers()
    flash('已转让组织所有权，你现在是管理员')
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

async function changeRole(accountId: string, role: string) {
  modalError.value = ''
  try {
    await session.setMemberRole(accountId, role)
    await loadMembers()
    flash('角色已更新')
  } catch (error) {
    modalError.value = errorMessage(error)
  }
}

async function openTrash() {
  await session.loadDeleted()
  showTrash.value = true
}

async function openOrgSettings() {
  showOrgSettings.value = true
  renameInput.value = session.currentOrg?.name ?? ''
  createPolicy.value = 'everyone'
  confirmLeave.value = false
  confirmDelete.value = false
  modalError.value = ''
  try {
    const detail = await api.orgDetail(session.currentOrgId)
    createPolicy.value = detail.data.createPolicy ?? 'everyone'
  } catch {
    // 离线时保留默认值
  }
}

async function saveCreatePolicy() {
  busy.value = true
  modalError.value = ''
  try {
    await api.updateOrg(session.currentOrgId, { createPolicy: createPolicy.value })
    flash('新建策略已更新')
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

async function saveRename() {
  const name = renameInput.value.trim()
  if (!name) return
  busy.value = true
  modalError.value = ''
  try {
    await session.renameOrg(name)
    flash('组织名称已更新')
    showOrgSettings.value = false
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

const confirmRotate = ref(false)
const transferTarget = ref<OrgDetail['members'][number] | null>(null)

async function removeMember(accountId: string) {
  modalError.value = ''
  try {
    await session.removeMember(accountId)
    await loadMembers()
    flash(session.keyRotationHint ? '已移除成员，建议随即轮换组织密钥' : '已移除成员')
  } catch (error) {
    modalError.value = errorMessage(error)
  }
}

async function loadProfiles() {
  try {
    const res = await invoke<{
      active: string
      profiles: Array<{ account_id: string; server: string; active: boolean }>
    }>('identity_profiles')
    profiles.value = res.profiles
    activeAccount.value = res.active
  } catch {
    profiles.value = []
  }
}

async function switchAccount(accountId: string) {
  if (accountId === activeAccount.value) return
  busy.value = true
  try {
    // 先停掉当前账号的实时连接与轮询，避免切换数据库瞬间写错库
    await session.stopRealtime()
    const res = await invoke<{ server: string }>('account_activate', { accountId })
    if (res.server) setServerUrl(res.server)
    window.location.reload()
  } catch (error) {
    modalError.value = errorMessage(error)
    busy.value = false
  }
}

async function forgetAccount(accountId: string) {
  if (forgetTarget.value !== accountId) {
    forgetTarget.value = accountId
    return
  }
  modalError.value = ''
  try {
    await invoke('account_forget', { accountId })
    forgetTarget.value = ''
    await loadProfiles()
    flash('已从本机移除该账号（本地缓存已删除，可用身份串重新登录）')
  } catch (error) {
    modalError.value = errorMessage(error)
  }
}

async function addNewAccount() {
  busy.value = true
  modalError.value = ''
  try {
    await session.stopRealtime()
    const info = await invoke<{ identity: string }>('identity_generate')
    await invoke('identity_import', { identity: info.identity })
    window.location.reload()
  } catch (error) {
    modalError.value = errorMessage(error)
    busy.value = false
  }
}

async function importAccount() {
  const text = addIdentityInput.value.trim()
  if (!text) return
  busy.value = true
  modalError.value = ''
  try {
    await session.stopRealtime()
    await invoke('identity_import', { identity: text })
    window.location.reload()
  } catch (error) {
    modalError.value = errorMessage(error)
    busy.value = false
  }
}

async function deleteAccount() {
  if (deleteConfirm.value !== '注销') {
    modalError.value = '请输入「注销」以确认'
    return
  }
  busy.value = true
  modalError.value = ''
  try {
    await api.deleteAccount()
    await invoke('local_wipe')
    window.location.reload()
  } catch (error) {
    modalError.value = errorMessage(error)
    busy.value = false
  }
}

async function rotateIdentity() {
  if (!confirmRotateIdentity.value) {
    confirmRotateIdentity.value = true
    return
  }
  busy.value = true
  modalError.value = ''
  try {
    newIdentityText.value = await session.rotateIdentity()
    confirmRotateIdentity.value = false
    showSettings.value = false
    showNewIdentity.value = true
    try {
      const res = await api.me()
      devices.value = res.data.devices as typeof devices.value
    } catch {
      // 新会话刚建立，设备列表下次打开设置时再刷新
    }
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

async function rotateKey() {
  if (!confirmRotate.value) {
    confirmRotate.value = true
    return
  }
  modalError.value = ''
  try {
    await session.rotateOrgKey()
    confirmRotate.value = false
    flash(session.status || '组织密钥已轮换')
    await loadMembers()
  } catch (error) {
    modalError.value = errorMessage(error)
  }
}

async function revokeInvite(inviteId: string) {
  modalError.value = ''
  try {
    await session.revokeInvite(inviteId)
    await loadInvites()
    flash('邀请已撤销')
  } catch (error) {
    modalError.value = errorMessage(error)
  }
}

async function leaveOrg() {
  if (!confirmLeave.value) {
    confirmLeave.value = true
    return
  }
  busy.value = true
  try {
    await session.leaveOrg()
    showOrgSettings.value = false
    flash('已退出组织')
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

async function deleteOrg() {
  if (!confirmDelete.value) {
    confirmDelete.value = true
    return
  }
  busy.value = true
  try {
    await session.deleteOrg()
    showOrgSettings.value = false
    flash('组织已删除')
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

async function openSettings() {
  showSettings.value = true
  modalError.value = ''
  devices.value = []
  await loadProfiles()
  nicknameInput.value = session.displayName
  try {
    const res = await api.me()
    devices.value = res.data.devices as typeof devices.value
  } catch (error) {
    modalError.value = errorMessage(error)
  }
}

async function revokeDevice(deviceId: string) {
  modalError.value = ''
  try {
    await api.revokeDevice(deviceId)
    devices.value = devices.value.map((d) => (d.id === deviceId ? { ...d, revoked: true } : d))
    flash('设备已撤销')
  } catch (error) {
    modalError.value = errorMessage(error)
  }
}

async function saveNickname() {
  busy.value = true
  modalError.value = ''
  try {
    await session.setDisplayName(nicknameInput.value)
    flash('昵称已更新')
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

async function toggleCloseToTray() {
  const next = !closeToTray.value
  try {
    await invoke('set_close_to_tray', { enabled: next })
    closeToTray.value = next
    flash(next ? '关闭窗口后将留在托盘，提醒继续生效' : '关闭窗口将直接退出')
  } catch (error) {
    modalError.value = errorMessage(error)
  }
}

const orgSheetActions = computed(() => {
  const actions = [] as Array<{ key: string; label: string; disabled?: boolean }>
  if (
    kindItems.value.length &&
    (session.view === 'notes' || (session.view === 'todos' && session.todoScope === 'org'))
  ) {
    actions.push({ key: 'select', label: selectMode.value ? '退出批量选择' : '批量选择' })
  }
  actions.push(
    { key: 'invite', label: '邀请成员', disabled: !canManage.value },
    { key: 'members', label: '成员与邀请' },
    { key: 'trash', label: '回收站' },
    { key: 'settings', label: '组织设置' },
  )
  return actions
})

function onOrgSheetAction(key: string) {
  showOrgSheet.value = false
  switch (key) {
    case 'select':
      selectMode.value ? exitSelect() : (selectMode.value = true)
      break
    case 'invite':
      showInvite.value = true
      break
    case 'members':
      openMembers()
      break
    case 'trash':
      openTrash()
      break
    case 'settings':
      openOrgSettings()
      break
  }
}

const activityNotifyKey = () => `yunji.activity-notified:${session.server}`

/** 对新的 @我 / 指派给我的动态发本地通知；首次使用只建立基线不补发历史。 */
async function notifyActivity(entries: DecryptedActivity[]) {
  const me = session.identity?.account_id
  if (!me) return
  const key = activityNotifyKey()
  const raw = localStorage.getItem(key)
  const seen = new Set<string>(raw ? (JSON.parse(raw) as string[]) : [])
  const firstRun = raw === null
  for (const entry of entries) {
    const id = `${entry.kind}:${entry.id}`
    if (seen.has(id)) continue
    seen.add(id)
    if (firstRun || (!entry.mentionsMe && !entry.assignmentsToMe)) continue
    if (entry.mentionsMe) {
      await notifyLocal(`${entry.actorName} 在评论中提到了你`, `${entry.orgName} · ${entry.summary}`)
    }
    if (entry.assignmentsToMe) {
      await notifyLocal(`${entry.actorName} 把待办指派给你`, `${entry.orgName} · ${entry.summary}`)
    }
  }
  localStorage.setItem(key, JSON.stringify([...seen].slice(-300)))
}

async function refreshFeedBadge() {
  if (!session.currentOrgId && session.orgs.length === 0) {
    feedUnread.value = 0
    return
  }
  if (!session.identity || session.orgs.length === 0) return
  try {
    const entries = await loadActivity(session.orgs, session.displayName, 30, session.identity.account_id)
    const seen = Number(localStorage.getItem(`yunji-feed-last-seen:${session.server}`) || 0)
    feedUnread.value = entries.filter((entry) => entry.createdAtMs > seen).length
    await notifyActivity(entries)
  } catch {
    // 离线或未登录时保留上次角标
  }
}

async function openFeedItem(orgId: string, itemId: string) {
  await session.openItem(orgId, itemId)
}

async function applyServer() {
  const next = serverInput.value.trim().replace(/\/+$/, '')
  if (!next) {
    modalError.value = '请输入服务端地址'
    return
  }

  if (next === session.server) {
    busy.value = true
    modalError.value = ''
    try {
      await session.enter()
      flash('已重新连接')
    } catch (error) {
      modalError.value = errorMessage(error)
    } finally {
      busy.value = false
    }
    return
  }

  pendingServer.value = next
  modalError.value = ''
  showServerSwitch.value = true
}

async function confirmServerSwitch() {
  busy.value = true
  modalError.value = ''
  try {
    await session.switchServer(pendingServer.value)
    if (session.error) {
      modalError.value = session.error
      return
    }
    showServerSwitch.value = false
    showSettings.value = false
    flash('已切换服务器，正在使用新服务器上的内容')
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

async function logout() {
  await session.logout()
  showSettings.value = false
}
</script>

<template>
  <div v-if="!session.ready" class="boot">正在启动…</div>

  <SetupView v-else-if="!session.identity" />

  <div
    v-else
    class="shell"
    :class="{
      'mobile-editor': !!session.selectedItemId,
      'has-bottom-nav': isMobile && !session.selectedItemId,
      resizing,
    }"
  >
    <aside class="sidebar">
      <div class="brand">
        <span class="mark">云</span>
        <div class="brand-text">
          <span class="brand-name">云记</span>
        </div>
        <span class="brand-version" title="云记版本">v{{ appVersion }}</span>
      </div>

      <nav class="primary-nav">
        <button
          class="nav-item"
          :class="{ active: session.view === 'notes' }"
          @click="session.setView('notes')"
        >
          <FileText :size="16" />
          <span class="nav-label">记事</span>
          <span v-if="noteCount" class="nav-count">{{ noteCount }}</span>
        </button>
        <button
          class="nav-item"
          :class="{ active: session.view === 'todos' }"
          @click="session.setView('todos')"
        >
          <ListTodo :size="16" />
          <span class="nav-label">待办</span>
          <span v-if="todoCount" class="nav-count" :class="{ hot: orgOverdueTodoCount > 0 }">
            {{ todoCount }}
          </span>
        </button>
        <button
          class="nav-item"
          :class="{ active: session.view === 'reminders' }"
          @click="session.setView('reminders')"
        >
          <Bell :size="16" />
          <span class="nav-label">提醒中心</span>
          <span v-if="session.reminderLog.length" class="nav-count">{{ session.reminderLog.length }}</span>
        </button>
        <button class="nav-item" @click="showFeed = true">
          <ActivityIcon :size="16" />
          <span class="nav-label">动态</span>
          <span v-if="feedUnread" class="nav-count hot">{{ feedUnread > 99 ? '99+' : feedUnread }}</span>
        </button>
      </nav>

      <div class="section-label">组织</div>
      <nav class="orgs">
        <button
          v-for="org in session.orgs"
          :key="org.org_id"
          class="org"
          :class="{
            active:
              (session.view === 'notes' || session.view === 'todos') && org.org_id === session.currentOrgId,
          }"
          @click="session.selectOrg(org.org_id)"
        >
          <span class="org-avatar">{{ org.name.slice(0, 1).toUpperCase() }}</span>
          <span class="org-name">{{ org.name }}</span>
          <span v-if="org.role !== 'member'" class="org-role">
            {{ org.role === 'owner' ? '创建者' : '管理员' }}
          </span>
        </button>
        <p v-if="session.orgs.length === 0" class="empty-hint">还没有组织</p>
      </nav>

      <div class="org-actions">
        <button @click="showCreateOrg = true"><Plus :size="15" /> 新建组织</button>
        <button @click="showJoin = true"><LogIn :size="15" /> 加入组织</button>
      </div>
      <button class="org-add" title="新建或加入组织" @click="showOrgAdd = true">
        <Plus :size="17" />
      </button>

      <div class="spacer" />

      <button class="account" @click="openSettings">
        <span class="avatar">{{ (session.displayName || accountLabel).slice(0, 1).toUpperCase() }}</span>
        <span class="account-text">
          <span class="account-name">{{ session.displayName || '我的身份' }}</span>
          <span class="mono">{{ accountLabel }}</span>
        </span>
        <Settings :size="15" class="account-cog" />
      </button>
    </aside>

    <!-- 我的待办（跨组织聚合） -->
    <section v-if="session.view === 'todos' && session.todoScope === 'all'" class="list">
      <header>
        <div class="head-title">
          <h2>待办</h2>
          <span class="head-count">全部组织</span>
        </div>
        <span class="head-count">{{ session.openTodoCount }} 项</span>
      </header>

      <div class="scope-row">
        <div class="scope-tabs" role="tablist">
          <button
            role="tab"
            :aria-selected="false"
            @click="session.setTodoScope('org')"
          >
            当前组织
            <span class="scope-count">{{ todoCount }}</span>
          </button>
          <button
            role="tab"
            :aria-selected="true"
            class="active"
            @click="session.setTodoScope('all')"
          >
            我的待办
            <span class="scope-count" :class="{ hot: session.overdueCount > 0 }">
              {{ session.openTodoCount }}
            </span>
          </button>
        </div>
        <button
          class="assignee-filter"
          :class="{ active: onlyAssignedToMe }"
          :title="onlyAssignedToMe ? '显示全部待办' : '只看指派给我的待办'"
          @click="onlyAssignedToMe = !onlyAssignedToMe"
        >
          <UserCheck :size="13" />
          我负责的
          <span class="scope-count">{{ assignedToMeCount }}</span>
        </button>
      </div>

      <div class="todos-view">
        <div v-for="group in todoGroups" :key="group.key" class="todo-group">
          <div class="group-label" :class="{ hot: group.key === 'overdue' }">
            <span>{{ group.label }}</span>
            <span class="group-count">{{ group.rows.length }}</span>
          </div>
          <button
            v-for="todo in group.rows"
            :key="`${todo.itemId}:${todo.entry.id}`"
            class="todo-row"
            @click="session.openTodo(todo.orgId, todo.itemId)"
          >
            <input
              type="checkbox"
              :checked="todo.entry.done"
              @click.stop="session.toggleTodoEntry(todo)"
            />
            <span class="todo-main">
              <span class="todo-text" :class="{ overdue: group.key === 'overdue' }">
                {{ todo.entry.text || '（未命名待办）' }}
              </span>
              <span class="todo-meta">{{ todo.orgName }} · {{ todo.itemTitle || '待办清单' }}</span>
            </span>
            <span
              v-if="todo.entry.assignee"
              class="todo-assignee"
              :class="{ me: todo.entry.assignee === session.identity?.account_id }"
            >
              {{ todo.entry.assignee === session.identity?.account_id ? '我负责' : '已指派' }}
            </span>
            <span class="todo-due" :class="{ overdue: group.key === 'overdue' }">{{ dueLabel(todo) }}</span>
          </button>
        </div>
        <EmptyState
          v-if="visibleTodos.length === 0"
          variant="todos"
          :title="onlyAssignedToMe ? '没有指派给我的待办' : '没有未完成的待办'"
          :hint="onlyAssignedToMe ? '在待办里把负责人设为自己，或关闭「我负责的」筛选' : '在笔记里添加待办，或新建一个待办清单'"
        />
      </div>

      <footer>
        <button class="sync" :disabled="session.syncing || !session.currentOrg" @click="session.sync()">
          {{ session.syncing ? '同步中…' : '同步' }}
        </button>
        <span class="status">{{ session.error || session.status }}</span>
      </footer>
    </section>

    <!-- 提醒中心 -->
    <section v-else-if="session.view === 'reminders'" class="list">
      <header>
        <h2>提醒中心</h2>
        <button v-if="session.reminderLog.length" class="ghost" @click="session.clearReminderHistory()">清除记录</button>
      </header>
      <div class="todos-view">
        <div v-for="log in session.reminderLog" :key="log.id" class="reminder-row">
          <span class="reminder-icon"><Bell :size="15" /></span>
          <div class="reminder-main">
            <span class="reminder-text">{{ log.text || '待办到期' }}</span>
            <span class="todo-meta">
              {{ log.orgName }} · {{ log.itemTitle || '待办清单' }} · 到期 {{ log.due.replace('T', ' ') }}
            </span>
          </div>
          <div class="reminder-actions">
            <button class="mini" @click="session.openReminder(log)">打开</button>
            <button class="mini" @click="session.snooze(log, 10)">+10 分</button>
            <button class="mini" @click="session.snooze(log, 60)">+1 时</button>
          </div>
        </div>
        <EmptyState
          v-if="session.reminderLog.length === 0"
          variant="reminders"
          title="还没有提醒记录"
          hint="待办到期后会出现在这里，可稍后再提醒"
        />
      </div>
    </section>

    <!-- 记事 / 待办（当前组织） -->
    <section v-else class="list">
      <header>
        <div class="head-title">
          <h2>{{ session.view === 'notes' ? '记事' : '待办' }}</h2>
          <span class="head-count org-pill" :title="listScopeLabel">{{ listScopeLabel }}</span>
        </div>
        <span v-if="presenceLabel" class="presence-pill">● {{ presenceLabel }}</span>
        <div class="list-actions">
          <div class="desktop-actions">
            <button
              v-if="kindItems.length"
              class="icon-btn"
              :class="{ on: selectMode }"
              title="批量选择"
              @click="selectMode ? exitSelect() : (selectMode = true)"
            >
              <ListChecks :size="16" />
            </button>
            <button class="icon-btn" title="邀请成员" :disabled="!canManage" @click="showInvite = true">
              <UserPlus :size="16" />
            </button>
            <button class="icon-btn" title="成员" @click="openMembers"><Users :size="16" /></button>
            <button class="icon-btn" title="回收站" @click="openTrash"><Trash2 :size="16" /></button>
            <button class="icon-btn" title="组织设置" @click="openOrgSettings"><Settings2 :size="16" /></button>
          </div>
          <button class="icon-btn mobile-more" title="更多操作" @click="showOrgSheet = true">
            <MoreHorizontal :size="17" />
          </button>
        </div>
      </header>

      <div v-if="session.view === 'todos'" class="scope-row">
        <div class="scope-tabs" role="tablist">
          <button
            role="tab"
            :aria-selected="true"
            class="active"
            @click="session.setTodoScope('org')"
          >
            当前组织
            <span class="scope-count">{{ todoCount }}</span>
          </button>
          <button
            role="tab"
            :aria-selected="false"
            @click="session.setTodoScope('all')"
          >
            我的待办
            <span class="scope-count" :class="{ hot: session.overdueCount > 0 }">
              {{ session.openTodoCount }}
            </span>
          </button>
        </div>
      </div>

      <div class="new-row">
        <button v-if="session.view === 'notes'" class="new-btn main" @click="session.newItem('note')">
          <FilePlus2 :size="15" /> 新建笔记
        </button>
        <button v-else class="new-btn main" @click="session.newItem('todo')">
          <ListPlus :size="15" /> 新建待办
        </button>
      </div>

      <div v-if="session.view === 'notes' && session.tagStats.length" class="tag-row">
        <button
          v-for="t in session.tagStats"
          :key="t.tag"
          class="tag-chip"
          :class="{ active: session.activeTag === t.tag }"
          @click="session.setTag(t.tag)"
        >
          #{{ t.tag }}<span class="tag-count">{{ t.count }}</span>
        </button>
      </div>

      <div class="search-row">
        <div class="search-box">
          <Search :size="14" class="search-icon" />
          <input
            ref="searchInput"
            v-model="query"
            class="search"
            :placeholder="session.view === 'notes' ? '搜索标题、正文…' : '搜索标题、待办项…'"
          />
        </div>
        <span v-if="query" class="search-count">{{ filteredItems.length }}/{{ kindItems.length }}</span>
      </div>

      <div v-if="kindItems.length === 0" class="items">
        <EmptyState
          v-if="session.view === 'notes'"
          variant="inbox"
          title="还没有笔记"
          hint="点击上方「新建笔记」开始记录"
        />
        <EmptyState v-else variant="inbox" title="还没有待办" hint="点击上方「新建待办」创建待办清单" />
      </div>
      <div v-else-if="filteredItems.length === 0" class="items">
        <EmptyState variant="search" :title="`没有匹配「${query}」的内容`" hint="换个关键词，或清除标签筛选" />
      </div>
      <VirtualList v-else-if="virtualize" :count="filteredItems.length" :item-height="76" class="items">
        <template #default="{ start, end }">
          <button
            v-for="item in filteredItems.slice(start, end)"
            :key="item.item_id"
            class="item tall"
            :class="{
              active: item.item_id === session.selectedItemId,
              selected: selectMode && isSelected(item.item_id),
            }"
            @click="onItemClick(item)"
          >
            <span v-if="selectMode" class="select-box" :class="{ on: isSelected(item.item_id) }">
              <Check v-if="isSelected(item.item_id)" :size="11" />
            </span>
            <span class="item-icon">
              <CheckSquare v-if="item.item_type === 'todo'" :size="16" />
              <FileText v-else :size="16" />
            </span>
            <span class="item-main">
              <span class="item-title">
                <span v-if="isPinned(item)" class="pin" title="置顶"><Pin :size="11" /></span>
                <span v-if="item.scope === 'private'" class="pin" title="仅自己可见"><EyeOff :size="11" /></span>
                <span v-if="item.locked" class="pin" title="密码保护"><KeyRound :size="11" /></span>
                <span v-if="isEditLocked(item)" class="pin" title="已锁定编辑"><Lock :size="11" /></span>{{
                  item.locked && !item.payload ? '已锁定条目' : titleOf(item)
                }}
              </span>
              <span class="item-preview">{{ previewOf(item) }}</span>
              <span v-if="tagsOf(item).length" class="item-tags">
                <span v-for="tag in tagsOf(item).slice(0, 3)" :key="tag" class="item-tag">#{{ tag }}</span>
              </span>
            </span>
            <span class="item-meta">
              {{ shortDate(item.updated_at) }}
              <span v-if="item.dirty" class="dot" title="待同步" />
            </span>
          </button>
        </template>
      </VirtualList>
      <div v-else class="items">
        <button
          v-for="item in filteredItems"
          :key="item.item_id"
          class="item"
          :class="{
            active: item.item_id === session.selectedItemId,
            selected: selectMode && isSelected(item.item_id),
          }"
          @click="onItemClick(item)"
        >
          <span v-if="selectMode" class="select-box" :class="{ on: isSelected(item.item_id) }">
            <Check v-if="isSelected(item.item_id)" :size="11" />
          </span>
          <span class="item-icon">
            <CheckSquare v-if="item.item_type === 'todo'" :size="16" />
            <FileText v-else :size="16" />
          </span>
          <span class="item-main">
            <span class="item-title">
              <span v-if="isPinned(item)" class="pin">📌</span>
              <span v-if="item.scope === 'private'" class="pin" title="仅自己可见">🔒</span>{{ titleOf(item) }}
            </span>
            <span class="item-preview">{{
              item.locked && !item.payload ? '输入密码后查看内容' : previewOf(item)
            }}</span>
            <span v-if="!item.locked && tagsOf(item).length" class="item-tags">
              <span v-for="tag in tagsOf(item).slice(0, 3)" :key="tag" class="item-tag">#{{ tag }}</span>
            </span>
          </span>
          <span class="item-meta">
            {{ shortDate(item.updated_at) }}
            <span v-if="item.dirty" class="dot" title="待同步" />
          </span>
        </button>
      </div>

      <div v-if="selectMode" class="batch-bar">
        <span class="batch-count">已选 {{ selectedIds.length }}</span>
        <button @click="toggleSelectAll">{{ allSelected ? '清除' : '全选' }}</button>
        <button :disabled="!selectedIds.length" @click="batchPin(true)">置顶</button>
        <button :disabled="!selectedIds.length" @click="batchPin(false)">取消置顶</button>
        <button :disabled="!selectedIds.length" @click="batchLock(true)">锁定</button>
        <button :disabled="!selectedIds.length" @click="batchLock(false)">解锁</button>
        <button class="danger" :disabled="!selectedIds.length" @click="batchDelete">
          {{ confirmBatchDelete ? '确认删除' : '删除' }}
        </button>
        <button @click="exitSelect">完成</button>
      </div>

      <footer>
        <button class="sync" :disabled="session.syncing || !session.currentOrg" @click="session.sync()">
          {{ session.syncing ? '同步中…' : '同步' }}
        </button>
        <span class="status">{{ session.error || session.status }}</span>
      </footer>
    </section>

    <div
      class="resizer"
      role="separator"
      tabindex="0"
      aria-orientation="vertical"
      aria-label="调整列表宽度"
      aria-valuemin="280"
      aria-valuemax="560"
      :aria-valuenow="Math.round(listWidth)"
      title="拖拽调整宽度，双击恢复默认"
      @pointerdown="startResize"
      @dblclick="resetListWidth"
      @keydown="onResizerKey"
    />

    <main class="editor">
      <button class="back" @click="session.selectedItemId = ''">‹ 列表</button>
      <UnlockPanel
        v-if="session.selectedItem && session.selectedItem.locked && !session.selectedItem.payload"
        :key="session.selectedItemId + ':' + session.unlockNonce"
        :item="session.selectedItem"
      />
      <NoteEditor
        v-else-if="session.selectedItem && session.selectedItem.item_type === 'note'"
        :key="session.selectedItemId + ':' + session.unlockNonce"
        :item="session.selectedItem"
      />
      <TodoEditor
        v-else-if="session.selectedItem && session.selectedItem.item_type === 'todo'"
        :key="session.selectedItemId + ':' + session.unlockNonce"
        :item="session.selectedItem"
      />
      <div v-else class="empty-editor">
        <p>{{ emptyEditorHint }}</p>
      </div>
    </main>

    <nav v-if="isMobile" class="bottom-nav">
      <button
        class="bnav-item"
        :class="{ active: session.view === 'notes' }"
        @click="session.setView('notes')"
      >
        <FileText :size="19" />
        <span class="bnav-label">记事</span>
      </button>
      <button
        class="bnav-item"
        :class="{ active: session.view === 'todos' }"
        @click="session.setView('todos')"
      >
        <ListTodo :size="19" />
        <span class="bnav-label">待办</span>
        <span v-if="todoCount" class="bnav-badge">{{ todoCount }}</span>
      </button>
      <button
        class="bnav-item"
        :class="{ active: session.view === 'reminders' }"
        @click="session.setView('reminders')"
      >
        <Bell :size="19" />
        <span class="bnav-label">提醒</span>
        <span v-if="session.reminderLog.length" class="bnav-badge">{{ session.reminderLog.length }}</span>
      </button>
      <button class="bnav-item" @click="showFeed = true">
        <ActivityIcon :size="19" />
        <span class="bnav-label">动态</span>
        <span v-if="feedUnread" class="bnav-badge">{{ feedUnread > 99 ? '99+' : feedUnread }}</span>
      </button>
      <button class="bnav-item" @click="openSettings">
        <Settings :size="19" />
        <span class="bnav-label">我的</span>
      </button>
    </nav>
  </div>

  <Modal v-if="showCreateOrg" title="新建组织" @close="showCreateOrg = false">
    <label class="field-label">组织名称</label>
    <input v-model="orgName" class="field" placeholder="例如：家庭 / 工作室" @keyup.enter="createOrg" />
    <p class="tip">组织密钥只存在于你的设备，服务端无法解密任何内容。</p>
    <p v-if="modalError" class="error">{{ modalError }}</p>
    <button class="submit" :disabled="busy" @click="createOrg">{{ busy ? '创建中…' : '创建' }}</button>
  </Modal>

  <Modal v-if="showJoin" title="用邀请串加入" @close="showJoin = false">
    <label class="field-label">邀请串</label>
    <textarea v-model="joinText" class="field textarea" rows="5" placeholder="yji1...." spellcheck="false" />
    <p class="tip">邀请串包含组织密钥，请通过可信渠道传输。</p>
    <p v-if="modalError" class="error">{{ modalError }}</p>
    <button class="submit" :disabled="busy" @click="joinOrg">{{ busy ? '加入中…' : '加入' }}</button>
  </Modal>

  <Modal v-if="showInvite" title="邀请成员" @close="closeInvite">
    <div class="row-2">
      <div>
        <label class="field-label">有效小时</label>
        <input v-model.number="inviteHours" type="number" min="1" max="2160" class="field" />
      </div>
      <div>
        <label class="field-label">可用次数</label>
        <input v-model.number="inviteUses" type="number" min="1" max="1000" class="field" />
      </div>
    </div>

    <button class="submit" :disabled="busy" @click="createInvite">
      {{ busy ? '生成中…' : inviteText ? '重新生成' : '生成邀请串' }}
    </button>

    <template v-if="inviteText">
      <div class="invite-card">
        <img v-if="inviteQr" :src="inviteQr" class="invite-qr" alt="邀请二维码" />
        <textarea class="field textarea invite" rows="4" readonly :value="inviteText" />
      </div>
      <div class="row-2">
        <button class="submit secondary" @click="copy(inviteText, '邀请串已复制')">复制邀请串</button>
        <button
          class="submit secondary"
          @click="copy(`我在云记建了「${session.currentOrg?.name ?? '组织'}」，用这条邀请串加入：\n${inviteText}`, '邀请文案已复制')"
        >
          复制分享文案
        </button>
        <button class="submit secondary" :disabled="!inviteQr" @click="downloadQr">下载二维码</button>
        <button class="submit secondary" :disabled="!inviteQr" @click="printInvite">打印邀请卡</button>
      </div>
      <p class="tip">对方打开云记 → 加入组织 → 粘贴邀请串或扫码。持有此串等于拥有该组织的读取权限。</p>
    </template>

    <p v-if="modalError" class="error">{{ modalError }}</p>
  </Modal>

  <Modal v-if="showMembers" title="成员与邀请" @close="showMembers = false">
    <div class="tabs">
      <button :class="{ active: tab === 'members' }" @click="tab = 'members'">成员 {{ members.length }}</button>
      <button :class="{ active: tab === 'invites' }" @click="tab = 'invites'">邀请 {{ invites.length }}</button>
    </div>

    <ul v-if="tab === 'members'" class="members">
      <li v-for="m in members" :key="m.accountId">
        <span class="avatar small">{{ (m.displayName || m.accountId).slice(0, 1).toUpperCase() }}</span>
        <span class="member-main">
          <span>
            {{ m.displayName || '匿名成员' }}
            <span v-if="m.accountId === session.identity?.account_id" class="self-tag">（我）</span>
          </span>
          <span class="mono">{{ m.accountId.slice(0, 6) }}…{{ m.accountId.slice(-4) }}</span>
        </span>
        <select
          v-if="isOwner && m.role !== 'owner'"
          class="role-select"
          :value="m.role"
          @change="changeRole(m.accountId, ($event.target as HTMLSelectElement).value)"
        >
          <option value="member">成员</option>
          <option value="admin">管理员</option>
        </select>
        <span v-else class="role-pill">{{ m.role === 'owner' ? '创建者' : m.role === 'admin' ? '管理员' : '成员' }}</span>
        <button
          v-if="isOwner && m.role !== 'owner' && m.accountId !== session.identity?.account_id"
          class="mini"
          title="把组织所有权转让给该成员"
          @click="transferTarget = m"
        >
          转让
        </button>
        <button
          v-if="canManage && m.role !== 'owner' && m.accountId !== session.identity?.account_id"
          class="mini danger"
          @click="removeMember(m.accountId)"
        >
          移除
        </button>
      </li>
    </ul>

    <ul v-else class="members">
      <li v-for="invite in invites" :key="invite.inviteId">
        <span class="member-main">
          <span>{{ invite.label || '邀请串' }}</span>
          <span class="mono">
            {{ invite.uses }}/{{ invite.maxUses }} 次 · {{ new Date(invite.expiresAt).toLocaleDateString() }}
            <template v-if="invite.revoked"> · 已撤销</template>
          </span>
        </span>
        <button v-if="!invite.revoked" class="mini danger" @click="revokeInvite(invite.inviteId)">撤销</button>
      </li>
      <p v-if="invites.length === 0" class="empty-hint">还没有邀请记录</p>
    </ul>

    <div v-if="transferTarget" class="transfer-confirm">
      <p>
        把「{{ session.currentOrg?.name }}」转让给
        <b>{{ transferTarget.displayName || transferTarget.accountId.slice(0, 8) }}</b>？
        转让后你会变为管理员，只有对方能删除组织或轮换关键设置。
      </p>
      <div class="rotate-actions">
        <button class="submit secondary" :disabled="busy" @click="transferOwner">确认转让</button>
        <button class="ghost" @click="transferTarget = null">取消</button>
      </div>
    </div>

    <div v-if="isOwner && tab === 'members'" class="rotate-block">
      <div class="rotate-head">
        <span class="rotate-title"><ShieldAlert :size="14" /> 组织密钥轮换</span>
        <span v-if="session.keyRotationHint" class="rotate-badge">建议执行</span>
      </div>
      <p class="rotate-tip">
        移除成员后轮换一次：全部内容与附件会用新密钥重新加密，被移除的成员将无法读取此后写入的内容。
        轮换期间其他成员暂停保存，通常几秒到几分钟。
      </p>
      <p v-if="session.rotating" class="rotate-stage">{{ session.rotationStage || '轮换中…' }}</p>
      <div v-else class="rotate-actions">
        <button class="submit secondary" @click="rotateKey">
          {{ confirmRotate ? '确认轮换（不可中断）' : '轮换组织密钥' }}
        </button>
        <button v-if="confirmRotate" class="ghost" @click="confirmRotate = false">取消</button>
      </div>
      <p class="rotate-tip">如果上一次轮换中断，再次点击会接着完成。</p>
    </div>

    <p v-if="modalError" class="error">{{ modalError }}</p>
  </Modal>

  <Modal v-if="showTrash" title="回收站" @close="showTrash = false">
    <ul class="members">
      <li v-for="item in session.deletedItems" :key="item.item_id">
        <span class="member-main">
          <span>{{ titleOf(item) }}</span>
          <span class="mono">{{ item.item_type === 'todo' ? '待办' : '笔记' }} · {{ shortDate(item.updated_at) }}</span>
        </span>
        <button class="mini" @click="session.restoreItem(item.item_id)">恢复</button>
        <button class="mini danger" @click="session.purgeItem(item.item_id)">彻底删除</button>
      </li>
      <p v-if="session.deletedItems.length === 0" class="empty-hint">回收站是空的</p>
    </ul>
    <button
      v-if="session.deletedItems.length"
      class="submit danger-ghost"
      @click="session.emptyTrash()"
    >
      清空回收站
    </button>
    <p class="tip">删除的记录会先进入回收站；服务端墓碑 30 天后自动清理。</p>
  </Modal>

  <Modal v-if="showOrgSettings" title="组织设置" @close="showOrgSettings = false">
    <label class="field-label">组织名称</label>
    <input v-model="renameInput" class="field" :disabled="!canManage" />
    <button class="submit" :disabled="busy || !canManage" @click="saveRename">保存名称</button>

    <div class="divider" />

    <label class="field-label">谁可以新建内容</label>
    <select v-model="createPolicy" class="field" :disabled="!isOwner">
      <option value="everyone">所有成员</option>
      <option value="admins">仅创建者与管理员</option>
    </select>
    <button class="submit secondary" :disabled="busy || !isOwner" @click="saveCreatePolicy">
      保存新建策略
    </button>
    <p class="tip">只影响新条目；已有条目按各自的「权限」面板设置。</p>

    <div class="divider" />

    <label class="field-label">导出与备份</label>
    <button class="submit secondary" :disabled="exporting" @click="backupMode = 'export'">
      备份整个组织（可跨账号恢复）…
    </button>
    <button class="submit secondary" :disabled="exporting" @click="backupMode = 'import'">
      从组织备份恢复…
    </button>
    <button class="submit secondary" :disabled="exporting" @click="exportPlain">
      {{ confirmPlain ? '再次点击：导出明文（有泄露风险）' : '导出明文 Markdown…' }}
    </button>
    <button class="submit secondary" :disabled="exporting" @click="exportEncrypted">
      导出加密归档 .yunjibak
    </button>
    <button class="submit secondary" :disabled="exporting" @click="importArchive">
      从归档导入为新组织
    </button>
    <button v-if="canManage" class="submit secondary" :disabled="pruning" @click="pruneOrphanBlobs">
      {{ pruning ? '正在清理…' : '清理我上传的孤儿附件' }}
    </button>
    <p class="tip">
      明文导出会解密后写入你选择的目录；加密归档只有持有同一身份串的设备能打开。
    </p>

    <div class="divider" />

    <button v-if="!isOwner" class="submit secondary" :disabled="busy" @click="leaveOrg">
      {{ confirmLeave ? '再次点击确认退出' : '退出组织' }}
    </button>
    <button v-else class="submit danger-ghost" :disabled="busy" @click="deleteOrg">
      {{ confirmDelete ? '再次点击确认删除' : '删除组织' }}
    </button>
    <p class="tip">
      {{ isOwner ? '删除后本机数据会被清除，其他成员需要重新建立组织。' : '退出后本机将删除该组织的密钥与缓存。' }}
    </p>

    <p v-if="modalError" class="error">{{ modalError }}</p>
  </Modal>

  <Modal v-if="showSettings" title="设置" size="lg" @close="showSettings = false">
    <div class="settings-section">
      <div class="section-head">
        <span class="section-title">个人资料</span>
        <span class="section-note">组织成员可见</span>
      </div>
      <div class="nickname-row">
        <input v-model="nicknameInput" class="field" maxlength="32" placeholder="例如：狸猫" />
        <button class="submit secondary nickname-save" :disabled="busy" @click="saveNickname">保存</button>
      </div>
    </div>

    <div class="settings-section">
      <div class="section-head">
        <span class="section-title">外观</span>
        <span class="section-note">立即生效</span>
      </div>
      <div class="appearance-row">
        <span class="appearance-label">强调色</span>
        <div class="swatches">
          <button
            v-for="item in ACCENTS"
            :key="item.value"
            class="swatch"
            :class="{ active: prefs.accent === item.value }"
            :style="{ background: item.color }"
            :title="item.label"
            @click="setAccent(item.value)"
          />
        </div>
      </div>
      <div class="appearance-row">
        <span class="appearance-label">信息密度</span>
        <div class="seg">
          <button :class="{ active: prefs.density === 'comfortable' }" @click="setDensity('comfortable')">
            舒适
          </button>
          <button :class="{ active: prefs.density === 'compact' }" @click="setDensity('compact')">
            紧凑
          </button>
        </div>
      </div>
    </div>

    <div class="settings-section">
      <div class="section-head">
        <span class="section-title">连接</span>
      </div>
      <label class="field-label">服务端地址</label>
      <input v-model="serverInput" class="field mono" />
      <p class="tip server-current">当前：{{ session.server }}</p>
      <button class="submit secondary" :disabled="busy" @click="applyServer">
        {{ serverInput.trim().replace(/\/+$/, '') === session.server ? '重新连接' : '切换服务器…' }}
      </button>
    </div>

    <div class="settings-section">
      <div class="section-head">
        <span class="section-title">账号</span>
        <span class="section-note">本机可保存多个身份</span>
      </div>
      <ul class="members account-list">
        <li v-for="profile in profiles" :key="profile.account_id">
          <span class="avatar small">{{ profile.account_id.slice(0, 1).toUpperCase() }}</span>
          <span class="member-main">
            <span>
              {{ profile.account_id.slice(0, 8) }}…{{ profile.account_id.slice(-4) }}
              <span v-if="profile.active" class="self-tag">（当前）</span>
            </span>
            <span v-if="profile.server" class="mono">{{ profile.server }}</span>
          </span>
          <template v-if="!profile.active">
            <button class="mini" :disabled="busy" @click="switchAccount(profile.account_id)">切换</button>
            <button class="mini danger" @click="forgetAccount(profile.account_id)">
              {{ forgetTarget === profile.account_id ? '确认移除' : '移除' }}
            </button>
          </template>
        </li>
      </ul>
      <button class="submit secondary" @click="showAddAccount = true">添加账号</button>
    </div>

    <div class="settings-section">
      <div class="section-head">
        <span class="section-title">身份与备份</span>
        <span class="section-note">唯一凭据，请离线保存</span>
      </div>
      <textarea class="field textarea mono" rows="3" readonly :value="session.identity?.identity ?? ''" />
      <div class="row-2">
        <button class="submit secondary" @click="copy(session.identity?.identity ?? '', '身份串已复制')">
          复制身份串
        </button>
        <button class="submit secondary" @click="showIdentityQr = true">生成登录二维码</button>
        <button class="submit secondary" @click="copy(session.identity?.account_id ?? '', '账号 ID 已复制')">
          复制账号 ID
        </button>
      </div>

      <div class="rotate-identity">
        <p class="tip">
          身份串泄露时用「轮换身份」：生成新身份并把组织成员关系、所有权与权限迁移过去，旧身份立即停用；
          随后各组织密钥也会重新分发。完成后必须保存新的身份串。
        </p>
        <p v-if="session.rotating" class="rotate-stage">{{ session.rotationStage || '轮换中…' }}</p>
        <div v-else class="rotate-actions">
          <button class="submit secondary" :disabled="busy" @click="rotateIdentity">
            {{ confirmRotateIdentity ? '确认轮换身份（不可撤销）' : '轮换身份…' }}
          </button>
          <button v-if="confirmRotateIdentity" class="ghost" @click="confirmRotateIdentity = false">取消</button>
        </div>
      </div>
    </div>

    <div class="settings-section">
      <div class="section-head">
        <span class="section-title">已登录设备</span>
      </div>
      <ul class="members">
        <li v-for="device in devices" :key="device.id">
          <span class="member-main">
            <span>{{ device.name }}</span>
            <span class="mono">{{ device.platform }} · {{ new Date(device.lastSeenAt).toLocaleString() }}</span>
          </span>
          <button v-if="!device.revoked" class="mini danger" @click="revokeDevice(device.id)">撤销</button>
          <span v-else class="role-pill">已撤销</span>
        </li>
      </ul>
    </div>

    <div v-if="isDesktop" class="settings-section">
      <div class="section-head">
        <span class="section-title">后台运行</span>
        <span class="section-note">关闭窗口后继续提醒</span>
      </div>
      <label class="toggle-row">
        <input type="checkbox" :checked="closeToTray" @change="toggleCloseToTray" />
        <span>关闭窗口时隐藏到托盘（系统托盘可重新打开或退出）</span>
      </label>
      <p class="tip tray-tip">
        窗口关闭后应用仍在后台运行：待办到期会通过系统通知提醒，并保持同步。要彻底退出请用托盘菜单的「退出」。
      </p>
    </div>

    <div class="settings-section">
      <div class="section-head">
        <span class="section-title">快捷键</span>
        <span class="section-note">提升操作效率</span>
      </div>
      <button class="submit secondary" @click="showShortcuts = true">查看快捷键</button>
    </div>

    <div class="settings-section danger-zone">
      <div class="section-head">
        <span class="section-title">危险操作</span>
      </div>
      <p class="tip">退出只删除本机身份文件，笔记仍加密保存在本地数据库。</p>
      <button class="submit danger-ghost" @click="logout">退出并清除本机身份</button>
      <button class="submit danger-ghost" @click="showDeleteAccount = true">注销账号并删除数据…</button>
    </div>

    <p v-if="modalError" class="error">{{ modalError }}</p>
  </Modal>

  <div v-if="session.undoTarget" class="undo-bar">
    <span>已移入回收站</span>
    <button @click="session.undoDelete()">撤销</button>
  </div>

  <Onboarding
    v-if="showOnboarding"
    :has-org="session.orgs.length > 0"
    @close="showOnboarding = false"
    @create-org="showCreateOrg = true"
    @invite="showInvite = true"
    @new-note="newNote"
  />

  <ShortcutsDialog v-if="showShortcuts" :mac="isMac" @close="showShortcuts = false" />

  <IdentityQrDialog
    v-if="showIdentityQr && session.identity"
    :identity="session.identity.identity"
    :account-id="session.identity.account_id"
    @close="showIdentityQr = false"
  />

  <Modal v-if="showAddAccount" title="添加账号" size="sm" @close="showAddAccount = false">
    <p class="tip">新建一个身份，或粘贴已有身份串。账号之间数据完全隔离，可随时切换。</p>
    <button class="submit secondary" :disabled="busy" @click="addNewAccount">新建身份并添加</button>
    <label class="field-label">或粘贴身份串</label>
    <textarea v-model="addIdentityInput" class="field textarea mono" rows="3" spellcheck="false" placeholder="yunji1…" />
    <button class="submit" :disabled="busy || !addIdentityInput.trim()" @click="importAccount">添加并切换</button>
    <p v-if="modalError" class="error">{{ modalError }}</p>
  </Modal>

  <Modal v-if="showDeleteAccount" title="注销账号" size="sm" @close="showDeleteAccount = false">
    <p class="tip">
      这会永久删除你创建且只有你一个成员的组织、全部条目、附件、评论与审计记录，并退出其他组织。
      如果你仍是多人组织的创建者，需要先转让所有权。此操作不可撤销。
    </p>
    <label class="field-label">输入「注销」确认</label>
    <input v-model="deleteConfirm" class="field" placeholder="注销" />
    <div class="row-2">
      <button class="submit secondary" @click="showDeleteAccount = false">取消</button>
      <button class="submit danger-ghost" :disabled="busy || deleteConfirm !== '注销'" @click="deleteAccount">
        {{ busy ? '注销中…' : '确认注销' }}
      </button>
    </div>
    <p v-if="modalError" class="error">{{ modalError }}</p>
  </Modal>

  <ActionSheet
    v-if="showOrgAdd"
    title="组织"
    :actions="[
      { key: 'create', label: '新建组织' },
      { key: 'join', label: '加入组织' },
    ]"
    @close="showOrgAdd = false"
    @select="(key: string) => { showOrgAdd = false; key === 'create' ? (showCreateOrg = true) : (showJoin = true) }"
  />

  <ActionSheet
    v-if="showOrgSheet"
    title="组织操作"
    :actions="orgSheetActions"
    @close="showOrgSheet = false"
    @select="onOrgSheetAction"
  />

  <ActivityFeed
    v-if="showFeed"
    @close="showFeed = false; refreshFeedBadge()"
    @open-item="openFeedItem"
  />

  <Modal v-if="showNewIdentity" title="请保存新的身份串" @close="showNewIdentity = false">
    <p class="tip">
      旧身份已被停用，下面这串是唯一可用凭据。请离线保存（密码管理器或纸质备份），丢失后无法恢复。
    </p>
    <textarea class="field textarea mono" rows="3" readonly :value="newIdentityText" />
    <div class="row-2">
      <button class="submit secondary" @click="copy(newIdentityText, '新身份串已复制')">复制新身份串</button>
      <button class="submit" @click="showNewIdentity = false">我已保存</button>
    </div>
  </Modal>

  <Modal v-if="showServerSwitch" title="切换服务器" size="sm" @close="showServerSwitch = false">
    <p class="tip">
      将从 <b>{{ session.server }}</b> 切换到 <b>{{ pendingServer }}</b>。
    </p>
    <ul class="switch-points">
      <li>需要在新服务器上重新验证身份（自动完成）</li>
      <li>界面只显示新服务器上的组织与笔记；如果那边没有，就是空的</li>
      <li>旧服务器的数据仍保留在本机，切回后可见</li>
      <li>当前未同步的修改不会上传到新服务器</li>
    </ul>
    <p v-if="dirtyCount" class="switch-warn">
      当前有 {{ dirtyCount }} 条未同步的修改，建议先取消并同步。
    </p>
    <div class="row-2">
      <button class="submit secondary" @click="showServerSwitch = false">取消</button>
      <button class="submit" :disabled="busy" @click="confirmServerSwitch">
        {{ busy ? '切换中…' : '切换并重新登录' }}
      </button>
    </div>
    <p v-if="modalError" class="error">{{ modalError }}</p>
  </Modal>

  <BackupDialog
    v-if="backupMode"
    :mode="backupMode"
    @close="backupMode = ''"
    @done="(message) => flash(message)"
  />

  <div v-if="inviteText" class="print-sheet">
    <h1>{{ session.currentOrg?.name }}</h1>
    <p>扫描二维码，或在云记中选择「加入组织」输入邀请串</p>
    <img v-if="inviteQr" :src="inviteQr" alt="邀请二维码" />
    <code>{{ inviteText }}</code>
  </div>

  <div v-if="toast" class="toast">{{ toast }}</div>
</template>

<style scoped>
.shell {
  display: grid;
  grid-template-columns: 224px 312px minmax(0, 1fr);
  height: 100%;
}

.boot {
  height: 100%;
  display: grid;
  place-items: center;
  color: var(--text-soft);
}

.sidebar {
  display: flex;
  flex-direction: column;
  gap: 12px;
  padding: 16px 12px;
  background: var(--bg-soft);
  border-right: 1px solid var(--border);
}

.brand {
  display: flex;
  align-items: center;
  gap: 8px;
  font-weight: 700;
  padding: 2px 6px 2px;
}

.mark {
  width: 26px;
  height: 26px;
  border-radius: 8px;
  background: var(--accent);
  color: #fff;
  display: grid;
  place-items: center;
  font-size: 13px;
}

.nav-todos {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 8px 10px;
  border-radius: 8px;
  font-size: 13px;
  color: var(--text-soft);
}

.nav-todos:hover {
  background: var(--bg-hover);
  color: var(--text);
}

.nav-todos.active {
  background: var(--bg-panel);
  color: var(--text);
  box-shadow: var(--shadow);
}

.nav-count {
  font-size: 11px;
  background: var(--bg-hover);
  color: var(--text-soft);
  border-radius: 999px;
  padding: 1px 7px;
}

.nav-count.hot {
  background: #fee2e2;
  color: #b91c1c;
}



.section-label {
  font-size: 11px;
  letter-spacing: 1px;
  color: var(--text-faint);
  padding: 0 8px;
}

.orgs {
  display: flex;
  flex-direction: column;
  gap: 2px;
  overflow: auto;
}

.org {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 8px 10px;
  border-radius: 8px;
  text-align: left;
}

.org:hover {
  background: var(--bg-hover);
}

.org.active {
  background: var(--bg-panel);
  box-shadow: var(--shadow);
}

.org-name {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.org-role {
  font-size: 10px;
  color: var(--text-faint);
  flex-shrink: 0;
}

.org-actions {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.org-actions button {
  text-align: left;
  padding: 7px 10px;
  border-radius: 8px;
  color: var(--text-soft);
  font-size: 13px;
}

.org-actions button:hover {
  background: var(--bg-hover);
  color: var(--text);
}

.spacer {
  flex: 1;
}

.account {
  display: flex;
  align-items: center;
  gap: 9px;
  padding: 8px;
  border-radius: 10px;
  text-align: left;
}

.account:hover {
  background: var(--bg-hover);
}

.avatar {
  width: 30px;
  height: 30px;
  border-radius: 50%;
  background: var(--accent-soft);
  color: var(--accent);
  display: grid;
  place-items: center;
  font-weight: 700;
  font-size: 12px;
}

.avatar.small {
  width: 24px;
  height: 24px;
  font-size: 11px;
}

.account-text {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.account-name {
  font-size: 12px;
}

.list {
  display: flex;
  flex-direction: column;
  background: var(--bg-panel);
  border-right: 1px solid var(--border);
  min-width: 0;
}

.list header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 16px 14px 8px;
}

h2 {
  margin: 0;
  font-size: 16px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.head-count {
  font-size: 12px;
  color: var(--text-faint);
}

.list-actions {
  display: flex;
  gap: 2px;
}

.ghost {
  font-size: 12px;
  color: var(--text-soft);
  padding: 4px 7px;
  border-radius: 6px;
}

.ghost:hover:not(:disabled) {
  background: var(--bg-hover);
  color: var(--text);
}

.ghost:disabled {
  opacity: 0.4;
  cursor: default;
}

.new-row {
  display: flex;
  gap: 6px;
  padding: 0 14px 10px;
}

.primary-soft {
  flex: 1;
  padding: 7px;
  border-radius: 8px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 13px;
}

.tag-row {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
  padding: 0 14px 8px;
}

.tag-chip {
  font-size: 11px;
  color: var(--text-soft);
  background: var(--bg-soft);
  border-radius: 999px;
  padding: 2px 8px;
}

.tag-chip.active {
  background: var(--accent-soft);
  color: var(--accent);
}

.tag-count {
  margin-left: 4px;
  color: var(--text-faint);
  font-size: 10px;
}

.item-tags {
  display: flex;
  gap: 4px;
  margin-top: 3px;
  flex-wrap: wrap;
}

.item-tag {
  font-size: 10px;
  color: var(--text-faint);
}

.reminder-row {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  padding: 9px 8px;
  border-radius: 8px;
}

.reminder-row:hover {
  background: var(--bg-soft);
}

.reminder-main {
  flex: 1;
  min-width: 0;
}

.reminder-text {
  display: block;
  font-size: 13px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.reminder-actions {
  display: flex;
  gap: 2px;
  flex-shrink: 0;
}

.undo-bar {
  position: fixed;
  bottom: 24px;
  left: 50%;
  transform: translateX(-50%);
  display: flex;
  align-items: center;
  gap: 12px;
  background: var(--text);
  color: var(--bg);
  padding: 9px 14px;
  border-radius: 999px;
  font-size: 12.5px;
  box-shadow: var(--shadow);
  z-index: 100;
}

.undo-bar button {
  color: var(--accent);
  font-weight: 600;
}



.search-row {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 0 14px 10px;
}

.search {
  flex: 1;
  border: 1px solid var(--border);
  background: var(--bg);
  border-radius: 8px;
  padding: 6px 10px;
  font-size: 12.5px;
  outline: none;
}

.search:focus {
  border-color: var(--accent);
}

.search-count {
  font-size: 11px;
  color: var(--text-faint);
}

.items {
  flex: 1;
  overflow: auto;
  padding: 0 8px 8px;
}

.item {
  width: 100%;
  display: flex;
  gap: 9px;
  align-items: flex-start;
  padding: 9px 10px;
  border-radius: 9px;
  text-align: left;
}

.item:hover {
  background: var(--bg-soft);
}

.item.active {
  background: var(--accent-soft);
}

.item.tall {
  height: 76px;
  box-sizing: border-box;
  overflow: hidden;
}

.item-icon {
  color: var(--text-faint);
  font-size: 12px;
  padding-top: 2px;
}

.item-main {
  flex: 1;
  min-width: 0;
}

.item-title {
  display: block;
  font-size: 13.5px;
  font-weight: 550;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.pin {
  font-size: 10px;
  margin-right: 4px;
}

.item-preview {
  display: block;
  font-size: 12px;
  color: var(--text-faint);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  margin-top: 2px;
}

.item-meta {
  font-size: 11px;
  color: var(--text-faint);
  display: flex;
  align-items: center;
  gap: 5px;
  flex-shrink: 0;
}

.dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: var(--accent);
  display: inline-block;
}

.todos-view {
  flex: 1;
  overflow: auto;
  padding: 4px 10px 16px;
}

.todo-group {
  margin-bottom: 12px;
}

.group-label {
  font-size: 11px;
  letter-spacing: 0.5px;
  color: var(--text-faint);
  padding: 6px 6px 4px;
}

.group-label.hot {
  color: #dc2626;
}

.todo-row {
  width: 100%;
  display: flex;
  align-items: flex-start;
  gap: 9px;
  padding: 8px 8px;
  border-radius: 8px;
  text-align: left;
}

.todo-row:hover {
  background: var(--bg-soft);
}

.todo-row input[type='checkbox'] {
  margin-top: 3px;
  width: 15px;
  height: 15px;
  accent-color: var(--accent);
}

.todo-main {
  flex: 1;
  min-width: 0;
}

.todo-text {
  display: block;
  font-size: 13px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.todo-text.overdue {
  color: #dc2626;
}

.todo-meta {
  display: block;
  font-size: 11px;
  color: var(--text-faint);
  margin-top: 2px;
}

.todo-due {
  font-size: 11px;
  color: var(--text-faint);
  flex-shrink: 0;
}

.todo-due.overdue {
  color: #dc2626;
}

.list footer {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 8px 12px;
  border-top: 1px solid var(--border);
}

.sync {
  font-size: 12px;
  padding: 5px 10px;
  border-radius: 7px;
  background: var(--bg-soft);
  color: var(--text-soft);
}

.sync:hover:not(:disabled) {
  background: var(--bg-hover);
  color: var(--text);
}

.sync:disabled {
  opacity: 0.5;
}

.status {
  font-size: 11px;
  color: var(--text-faint);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.editor {
  min-width: 0;
  min-height: 0;
  overflow: hidden;
  background: var(--bg-panel);
}

.empty-editor {
  height: 100%;
  display: grid;
  place-items: center;
  color: var(--text-faint);
}

.empty-hint {
  color: var(--text-faint);
  font-size: 12px;
  padding: 8px;
  margin: 0;
}

.back {
  display: none;
}

.field-label {
  display: block;
  font-size: 12px;
  color: var(--text-soft);
  margin: 12px 0 6px;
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

.textarea {
  resize: vertical;
  line-height: 1.6;
}

.invite {
  margin-top: 12px;
  font-size: 11px;
  word-break: break-all;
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

.submit.secondary {
  background: var(--bg-soft);
  color: var(--text);
}

.submit.danger-ghost {
  background: transparent;
  color: var(--danger);
  border: 1px solid var(--border);
}

.tip {
  font-size: 12px;
  color: var(--text-faint);
  line-height: 1.6;
  margin: 10px 0 0;
}

.error {
  color: var(--danger);
  font-size: 12.5px;
  margin: 10px 0 0;
}

.nickname-row {
  display: flex;
  gap: 8px;
}

.nickname-row .field {
  flex: 1;
}

.nickname-save {
  width: auto;
  margin-top: 0;
  padding: 9px 16px;
  flex-shrink: 0;
}

.row-2 {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 10px;
}

.divider {
  height: 1px;
  background: var(--border);
  margin: 18px 0 4px;
}

.tabs {
  display: flex;
  gap: 4px;
  background: var(--bg-soft);
  border-radius: 9px;
  padding: 3px;
  margin-bottom: 10px;
}

.tabs button {
  flex: 1;
  padding: 7px;
  border-radius: 7px;
  font-size: 12.5px;
  color: var(--text-soft);
}

.tabs button.active {
  background: var(--bg-panel);
  color: var(--text);
  box-shadow: var(--shadow);
}

.members {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.members li {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 8px;
  border-radius: 8px;
}

.members li:hover {
  background: var(--bg-soft);
}

.member-main {
  display: flex;
  flex-direction: column;
  gap: 2px;
  flex: 1;
  min-width: 0;
}

.self-tag {
  font-size: 11px;
  color: var(--text-faint);
}

.role-select {
  font-size: 11.5px;
  color: var(--text-soft);
  background: var(--bg-soft);
  border: 1px solid var(--border);
  border-radius: 6px;
  padding: 3px 6px;
}

.role-pill {
  font-size: 11px;
  color: var(--text-faint);
  background: var(--bg-soft);
  padding: 2px 8px;
  border-radius: 999px;
  flex-shrink: 0;
}

.mini {
  font-size: 11px;
  padding: 3px 8px;
  border-radius: 6px;
  color: var(--text-soft);
  flex-shrink: 0;
}

.mini:hover {
  background: var(--bg-hover);
}

.mini.danger {
  color: var(--danger);
}

.toast {
  position: fixed;
  bottom: 24px;
  left: 50%;
  transform: translateX(-50%);
  background: var(--text);
  color: var(--bg);
  padding: 8px 16px;
  border-radius: 999px;
  font-size: 12.5px;
  box-shadow: var(--shadow);
  z-index: 100;
}


/* ---------- 视觉精修 ---------- */
@property --list-w {
  syntax: '<length>';
  inherits: true;
  initial-value: 336px;
}

.shell {
  grid-template-columns: var(--sidebar-w) var(--list-w) 6px minmax(0, 1fr);
  transition: grid-template-columns 0.18s ease;
}

.shell.resizing {
  transition: none;
}

.resizer {
  position: relative;
  cursor: col-resize;
  background: transparent;
}

.resizer::after {
  content: '';
  position: absolute;
  top: 0;
  bottom: 0;
  left: 2px;
  width: 2px;
  background: transparent;
  transition: background 0.15s ease;
}

.resizer:hover::after,
.resizer:focus-visible::after {
  background: var(--accent-soft);
}

.resizer:focus-visible {
  outline: none;
}

.print-sheet {
  display: none;
}

.invite-card {
  display: flex;
  gap: 14px;
  align-items: center;
  margin-top: 12px;
  padding: 12px;
  border: 1px solid var(--border);
  border-radius: 12px;
  background: var(--bg-inset);
}

.invite-qr {
  width: 108px;
  height: 108px;
  border-radius: 10px;
  background: #fff;
  flex-shrink: 0;
}

.invite-card .invite {
  margin-top: 0;
  background: transparent;
  border: none;
  padding: 0;
}

.sidebar {
  padding: 18px 14px 14px;
  gap: 10px;
  background: linear-gradient(180deg, #f9f5ef 0%, #f3ede3 100%);
  border-right: 1px solid var(--border);
}

.brand {
  gap: 10px;
  padding: 2px 6px 12px;
}

.mark {
  width: 34px;
  height: 34px;
  border-radius: 11px;
  background: linear-gradient(145deg, #f08344, #d94f0c);
  box-shadow: 0 6px 16px rgba(217, 79, 12, 0.28);
  font-size: 14px;
}

.brand-text {
  display: flex;
  flex-direction: column;
  line-height: 1.2;
}

.brand-name {
  font-size: 15px;
  font-weight: 700;
  letter-spacing: 0.2px;
}

.brand-version {
  margin-left: -4px;
  padding: 1px 6px;
  border-radius: 999px;
  background: rgba(33, 28, 22, 0.06);
  color: var(--text-faint);
  font-size: 10.5px;
  font-weight: 600;
  line-height: 1.5;
  letter-spacing: 0.2px;
  white-space: nowrap;
}


.primary-nav {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.nav-item {
  display: flex;
  align-items: center;
  gap: 9px;
  padding: 9px 10px;
  border-radius: 10px;
  color: var(--text-soft);
  font-size: 13px;
}

.nav-item:hover {
  background: var(--bg-hover);
  color: var(--text);
}

.nav-item.active {
  background: var(--bg-panel);
  color: var(--text);
  box-shadow: var(--shadow-sm);
}

.nav-item.active svg {
  color: var(--accent);
}

.nav-label {
  flex: 1;
  text-align: left;
}

.nav-count {
  min-width: 20px;
  text-align: center;
  font-size: 10.5px;
  background: var(--bg-hover);
  color: var(--text-soft);
  border-radius: 999px;
  padding: 1px 6px;
}

.nav-count.hot {
  background: var(--danger-soft);
  color: var(--danger);
}

.section-label {
  margin-top: 6px;
  padding: 6px 10px 2px;
  font-size: 10.5px;
  letter-spacing: 1.4px;
  text-transform: uppercase;
  color: var(--text-faint);
}

.orgs {
  gap: 2px;
}

.org {
  gap: 9px;
  padding: 7px 9px;
  border-radius: 10px;
}

.org-avatar {
  width: 24px;
  height: 24px;
  border-radius: 7px;
  display: grid;
  place-items: center;
  background: var(--bg-panel);
  border: 1px solid var(--border);
  font-size: 11px;
  font-weight: 650;
  color: var(--text-soft);
  flex-shrink: 0;
}

.org.active {
  background: var(--bg-panel);
  box-shadow: var(--shadow-sm);
}

.org.active .org-avatar {
  background: var(--accent-soft);
  border-color: transparent;
  color: var(--accent-strong);
}

.org-name {
  flex: 1;
  font-size: 13px;
}

.org-role {
  font-size: 10px;
  color: var(--text-faint);
  background: var(--bg-soft);
  border-radius: 999px;
  padding: 1px 7px;
}

.org-actions button {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 7px 10px;
  border-radius: 9px;
  font-size: 12.5px;
}

.account {
  padding: 9px;
  border-radius: 12px;
  background: var(--bg-panel);
  border: 1px solid var(--border);
  box-shadow: var(--shadow-sm);
}

.account-cog {
  margin-left: auto;
  color: var(--text-faint);
}

.avatar {
  background: linear-gradient(145deg, #ffe3cd, #ffd3b0);
  color: var(--accent-strong);
}

.list {
  background: var(--bg-panel);
}

.list header {
  padding: 18px 16px 10px;
  align-items: flex-start;
}

.list header h2 {
  font-size: 17px;
  font-weight: 650;
  letter-spacing: -0.2px;
}

.head-count {
  font-size: 11.5px;
  color: var(--text-faint);
  background: var(--bg-soft);
  border-radius: 999px;
  padding: 2px 8px;
  margin-top: 3px;
}

.list-actions {
  gap: 2px;
}

.new-row {
  gap: 8px;
  padding: 0 16px 12px;
}

.new-btn {
  flex: 1;
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  padding: 8px;
  border-radius: 10px;
  border: 1px solid transparent;
  background: var(--bg-soft);
  color: var(--text-soft);
  font-size: 12.5px;
}

.new-btn:hover {
  background: var(--bg-hover);
  color: var(--text);
}

.new-btn.main {
  background: var(--accent-soft);
  color: var(--accent-strong);
}

.new-btn.main:hover {
  background: #fbe0cd;
}

.head-title {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  min-width: 0;
}

.org-pill {
  max-width: 160px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.scope-row {
  padding: 0 16px 10px;
  display: flex;
  flex-direction: column;
  gap: 7px;
}

.assignee-filter {
  align-self: flex-start;
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 4px 9px;
  border-radius: 999px;
  border: 1px solid var(--border);
  color: var(--text-soft);
  font-size: 11.5px;
  background: transparent;
}

.assignee-filter:hover {
  background: var(--bg-hover);
  color: var(--text);
}

.assignee-filter.active {
  background: var(--accent-soft);
  border-color: transparent;
  color: var(--accent);
  font-weight: 600;
}

.todo-assignee {
  flex-shrink: 0;
  font-size: 10.5px;
  padding: 1px 7px;
  border-radius: 999px;
  background: var(--bg-soft);
  color: var(--text-faint);
  border: 1px solid var(--border);
}

.todo-assignee.me {
  background: var(--accent-soft);
  border-color: transparent;
  color: var(--accent);
}

.scope-tabs {
  display: flex;
  gap: 3px;
  padding: 3px;
  border-radius: 10px;
  background: var(--bg-soft);
}

.scope-tabs button {
  flex: 1;
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  padding: 6px 8px;
  border-radius: 8px;
  color: var(--text-soft);
  font-size: 12px;
}

.scope-tabs button:hover {
  color: var(--text);
}

.scope-tabs button.active {
  background: var(--bg-panel);
  color: var(--text);
  box-shadow: var(--shadow-sm);
  font-weight: 600;
}

.scope-count {
  font-size: 10.5px;
  line-height: 16px;
  padding: 0 6px;
  border-radius: 999px;
  background: var(--bg-hover);
  color: var(--text-faint);
}

.scope-count.hot {
  background: var(--danger-soft);
  color: var(--danger);
}

.tag-row {
  padding: 0 16px 10px;
  gap: 5px;
}

.tag-chip {
  font-size: 11px;
  color: var(--text-soft);
  background: var(--bg-soft);
  border: 1px solid transparent;
  border-radius: 999px;
  padding: 2px 9px;
}

.tag-chip:hover {
  border-color: var(--border-strong);
}

.tag-chip.active {
  background: var(--accent-soft);
  color: var(--accent-strong);
  border-color: transparent;
}

.search-row {
  padding: 0 16px 12px;
  gap: 8px;
}

.search-box {
  position: relative;
  flex: 1;
  display: flex;
  align-items: center;
}

.search-icon {
  position: absolute;
  left: 10px;
  color: var(--text-faint);
  pointer-events: none;
}

.search {
  width: 100%;
  padding: 8px 10px 8px 30px;
  border-radius: 10px;
  border: 1px solid var(--border);
  background: var(--bg-inset);
  font-size: 12.5px;
}

.search:focus {
  border-color: var(--accent);
  background: var(--bg-panel);
  box-shadow: 0 0 0 3px var(--accent-ring);
  outline: none;
}

.items {
  padding: 2px 10px 10px;
}

.item {
  gap: 10px;
  padding: 9px 10px;
  border-radius: 12px;
  border: 1px solid transparent;
  margin-bottom: 2px;
}

.item:hover {
  background: var(--bg-inset);
  border-color: var(--border);
}

.item.active {
  background: var(--accent-soft);
  border-color: #f2d3ba;
}

.item-icon {
  width: 30px;
  height: 30px;
  border-radius: 9px;
  display: grid;
  place-items: center;
  background: var(--bg-soft);
  color: var(--text-soft);
  flex-shrink: 0;
  margin-top: 1px;
}

.item.active .item-icon {
  background: #fffaf5;
  color: var(--accent-strong);
}

.item-title {
  font-size: 13.5px;
  font-weight: 600;
}

.item-preview {
  font-size: 12px;
  color: var(--text-faint);
  margin-top: 3px;
}

.item-meta {
  font-size: 10.5px;
}

.pin {
  display: inline-flex;
  vertical-align: -2px;
  color: var(--text-faint);
  margin-right: 3px;
}

.item.active .pin {
  color: var(--accent-strong);
}

.empty-state {
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 6px;
  text-align: center;
  color: var(--text-faint);
  padding: 48px 24px;
}

.empty-state p {
  margin: 0;
  font-size: 13px;
  color: var(--text-soft);
}

.empty-state span {
  font-size: 11.5px;
}

.list footer {
  padding: 10px 14px;
  background: var(--bg-panel);
}

.sync {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  padding: 6px 12px;
  border-radius: 999px;
  background: var(--bg-soft);
  color: var(--text-soft);
  font-size: 12px;
}

.sync:hover:not(:disabled) {
  background: var(--bg-hover);
  color: var(--text);
}

.status {
  font-size: 11px;
}

.todo-group {
  margin-bottom: 14px;
}

.group-label {
  padding: 8px 8px 5px;
  font-size: 10.5px;
  letter-spacing: 1.2px;
  text-transform: uppercase;
}

.todo-row {
  border-radius: 10px;
  padding: 8px;
}

.todo-row:hover {
  background: var(--bg-inset);
}

.todo-text {
  font-size: 13px;
}

.reminder-row {
  border: 1px solid transparent;
  border-radius: 10px;
  padding: 10px;
}

.reminder-row:hover {
  background: var(--bg-inset);
  border-color: var(--border);
}


/* ---------- 空状态 / 动效 / 移动端 ---------- */
.group-label {
  display: flex;
  align-items: center;
  justify-content: space-between;
  position: sticky;
  top: 0;
  z-index: 1;
  background: var(--bg-panel);
  backdrop-filter: blur(6px);
}

.group-count {
  font-size: 10px;
  color: var(--text-faint);
  background: var(--bg-soft);
  border-radius: 999px;
  padding: 0 6px;
  letter-spacing: 0;
}

.reminder-icon {
  width: 28px;
  height: 28px;
  border-radius: 8px;
  display: grid;
  place-items: center;
  background: var(--accent-soft);
  color: var(--accent-strong);
  flex-shrink: 0;
  margin-top: 1px;
}

.reminder-actions .mini {
  border-radius: 999px;
  padding: 3px 9px;
  background: var(--bg-soft);
  color: var(--text-soft);
  font-size: 11px;
}

.reminder-actions .mini:hover {
  background: var(--bg-hover);
  color: var(--text);
}

.item {
  transition:
    background-color 0.15s ease,
    border-color 0.15s ease,
    transform 0.15s ease;
}

.item:hover {
  transform: translateY(-1px);
}

.item {
  position: relative;
}

.item.active::before {
  content: '';
  position: absolute;
  left: 0;
  top: 12px;
  bottom: 12px;
  width: 3px;
  border-radius: 3px;
  background: var(--accent);
}

.new-btn:active,
.sync:active,
.icon-btn:active {
  transform: translateY(1px);
}

.list,
.editor {
  animation: view-in 0.2s ease-out;
}

@keyframes view-in {
  from {
    opacity: 0;
    transform: translateY(3px);
  }
}

.undo-bar {
  animation: toast-in 0.22s cubic-bezier(0.16, 1, 0.3, 1);
}

.toast {
  animation: toast-in 0.22s cubic-bezier(0.16, 1, 0.3, 1);
}

@keyframes toast-in {
  from {
    opacity: 0;
    transform: translate(-50%, 10px);
  }
}

@media print {
  body * {
    visibility: hidden;
  }

  .print-sheet,
  .print-sheet * {
    visibility: visible;
  }

  .print-sheet {
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 14px;
    position: fixed;
    inset: 0;
    padding: 48px;
    text-align: center;
    font-family: var(--font-sans);
  }

  .print-sheet h1 {
    font-size: 22px;
    margin: 0;
  }

  .print-sheet p {
    color: #555;
    font-size: 13px;
    margin: 0;
  }

  .print-sheet img {
    width: 220px;
    height: 220px;
  }

  .print-sheet code {
    font-family: var(--font-mono);
    font-size: 11px;
    max-width: 560px;
    word-break: break-all;
    background: #f5f5f5;
    padding: 10px;
    border-radius: 8px;
  }
}

@media (max-width: 900px) {
  .resizer {
    display: none;
  }

  .brand-text,
  .org-role,
  .account-text,
  .account-cog,
  .section-label {
    display: none;
  }

  .sidebar {
    padding: max(12px, env(safe-area-inset-top)) max(10px, env(safe-area-inset-right)) 10px
      max(10px, env(safe-area-inset-left));
    gap: 6px;
  }

  .is-android .sidebar {
    padding-top: 34px;
  }

  .primary-nav {
    flex-direction: row;
  }

  .nav-item {
    padding: 8px 10px;
  }

  .nav-label {
    display: none;
  }

  .org-avatar {
    display: none;
  }

  .org {
    padding: 8px 10px;
  }

  .org-actions button {
    padding: 8px;
    font-size: 0;
  }

  .org-actions button svg {
    width: 16px;
    height: 16px;
  }

  .account {
    padding: 6px;
    border: none;
    background: transparent;
    box-shadow: none;
  }

  .list header {
    padding-top: max(14px, env(safe-area-inset-top));
  }

  .item:hover {
    transform: none;
  }
}

/* ---------- 设置弹窗 ---------- */
.server-current {
  margin: 6px 0 8px;
  font-size: 11.5px;
  color: var(--text-faint);
  word-break: break-all;
}

.switch-points {
  margin: 10px 0 0;
  padding-left: 18px;
  color: var(--text-soft);
  font-size: 12.5px;
  line-height: 1.9;
}

.switch-warn {
  margin: 12px 0 0;
  padding: 8px 10px;
  border-radius: 9px;
  background: #fff4e5;
  border: 1px solid #f3d6b4;
  color: #8a4b17;
  font-size: 12px;
}

.account-list {
  margin-bottom: 8px;
}

.account-list li {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 7px 0;
  border-bottom: 1px solid var(--border);
}

.account-list li:last-child {
  border-bottom: none;
}

.presence-pill {
  font-size: 10.5px;
  color: var(--ok);
  background: rgba(46, 160, 67, 0.1);
  border-radius: 999px;
  padding: 1px 8px;
  margin-left: -4px;
  white-space: nowrap;
  max-width: 220px;
  overflow: hidden;
  text-overflow: ellipsis;
}

.desktop-actions {
  display: flex;
  gap: 2px;
}

.org-add {
  display: none;
}

.bottom-nav {
  display: none;
}

.mobile-more {
  display: none;
}

@media (max-width: 900px) {
  .desktop-actions {
    display: none;
  }

  .mobile-more {
    display: inline-flex;
  }

  .primary-nav,
  .account,
  .org-actions {
    display: none;
  }

  .org-add {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 40px;
    height: 40px;
    border-radius: 10px;
    color: var(--text-soft);
    flex-shrink: 0;
  }

  .org-add:hover {
    background: var(--bg-soft);
    color: var(--text);
  }

  .bottom-nav {
    display: flex;
    align-items: stretch;
    border-top: 1px solid var(--border);
    background: var(--bg-panel);
    padding-bottom: calc(env(safe-area-inset-bottom, 0px) + 22px);
    z-index: 40;
  }

  .bnav-item {
    position: relative;
    flex: 1;
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
    gap: 2px;
    padding: 7px 2px 2px;
    color: var(--text-faint);
    font-size: 10.5px;
  }

  .bnav-item.active {
    color: var(--accent);
  }

  .bnav-item:active {
    background: var(--bg-soft);
  }

  .bnav-label {
    line-height: 1.1;
  }

  .bnav-badge {
    position: absolute;
    top: 3px;
    left: 55%;
    min-width: 15px;
    height: 15px;
    padding: 0 4px;
    border-radius: 999px;
    background: var(--accent);
    color: #fff;
    font-size: 9.5px;
    line-height: 15px;
    text-align: center;
  }

  .shell.has-bottom-nav {
    grid-template-rows: auto 1fr auto;
  }

  .shell.mobile-editor .bottom-nav {
    display: none;
  }

  /* 搜索计数放到输入框内部，避免在窄屏上被挤到外面 */
  .search-row {
    position: relative;
  }

  .search {
    padding-right: 52px;
  }

  .search-count {
    position: absolute;
    right: 24px;
    top: 50%;
    transform: translateY(-50%);
    pointer-events: none;
  }
}

.toggle-row {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  font-size: 12.5px;
  color: var(--text-soft);
  line-height: 1.6;
  cursor: pointer;
}

.toggle-row input {
  margin-top: 2px;
}

.tray-tip {
  margin-top: 8px;
}

.transfer-confirm {
  margin-top: 12px;
  padding: 11px;
  border: 1px solid #f3d6b4;
  border-radius: 10px;
  background: #fff8ef;
  font-size: 12.5px;
  line-height: 1.7;
  color: #7a4a1c;
}

.transfer-confirm p {
  margin: 0;
}

.rotate-identity {
  margin-top: 12px;
  padding: 11px;
  border: 1px solid var(--border);
  border-radius: 10px;
  background: var(--bg-inset);
}

.rotate-identity .tip {
  margin: 0;
  font-size: 11.5px;
  line-height: 1.7;
}

.rotate-block {
  margin-top: 14px;
  padding: 12px;
  border: 1px solid var(--border);
  border-radius: 11px;
  background: var(--bg-inset);
}

.rotate-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}

.rotate-title {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: 12.5px;
  font-weight: 600;
}

.rotate-badge {
  font-size: 10.5px;
  color: #8a4b17;
  background: #fff4e5;
  border: 1px solid #f3d6b4;
  border-radius: 999px;
  padding: 0 7px;
}

.rotate-tip {
  margin: 7px 0 0;
  font-size: 11.5px;
  line-height: 1.7;
  color: var(--text-faint);
}

.rotate-stage {
  margin: 8px 0 0;
  font-size: 12px;
  color: var(--accent);
}

.rotate-actions {
  display: flex;
  gap: 8px;
  margin-top: 9px;
}

.rotate-actions .ghost {
  font-size: 12px;
  color: var(--text-soft);
  white-space: nowrap;
  padding: 0 10px;
}

.settings-section {
  padding: 14px 0;
  border-top: 1px solid var(--border);
}

.settings-section:first-child {
  padding-top: 2px;
  border-top: none;
}

.section-head {
  display: flex;
  align-items: baseline;
  justify-content: space-between;
  gap: 10px;
  margin-bottom: 10px;
}

.section-title {
  font-size: 13px;
  font-weight: 650;
}

.section-note {
  font-size: 11px;
  color: var(--text-faint);
}

.appearance-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 6px 0;
}

.appearance-label {
  font-size: 12.5px;
  color: var(--text-soft);
}

.swatches {
  display: flex;
  gap: 8px;
}

.swatch {
  width: 22px;
  height: 22px;
  min-height: 0;
  padding: 0;
  flex-shrink: 0;
  border-radius: 50%;
  border: 2px solid transparent;
  box-shadow: inset 0 0 0 1px rgba(255, 255, 255, 0.35);
}

.swatch.active {
  border-color: var(--text);
  transform: scale(1.08);
}

.seg {
  display: flex;
  gap: 2px;
  background: var(--bg-soft);
  border-radius: 9px;
  padding: 3px;
}

.seg button {
  padding: 5px 12px;
  border-radius: 7px;
  font-size: 12px;
  color: var(--text-soft);
}

.seg button.active {
  background: var(--bg-panel);
  color: var(--text);
  box-shadow: var(--shadow-sm);
}

.danger-zone {
  margin-top: 6px;
  padding: 14px;
  border: 1px solid #f1d6d2;
  border-radius: 12px;
  background: #fffafa;
}

.danger-zone .tip {
  margin-top: 0;
}

.nickname-save {
  min-width: 72px;
}

/* ---------- 批量选择 ---------- */
.select-box {
  width: 18px;
  height: 18px;
  border-radius: 6px;
  border: 1.5px solid var(--border-strong);
  display: grid;
  place-items: center;
  flex-shrink: 0;
  margin-top: 4px;
  color: #fff;
  background: var(--bg-panel);
}

.select-box.on {
  background: var(--accent);
  border-color: var(--accent);
}

.item.selected {
  background: var(--accent-soft);
  border-color: #f2d3ba;
}

.batch-bar {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 8px 12px;
  border-top: 1px solid var(--border);
  background: var(--bg-inset);
  overflow-x: auto;
}

.batch-bar button {
  font-size: 11.5px;
  padding: 4px 10px;
  border-radius: 999px;
  background: var(--bg-panel);
  border: 1px solid var(--border);
  color: var(--text-soft);
  white-space: nowrap;
}

.batch-bar button:hover:not(:disabled) {
  background: var(--bg-soft);
  color: var(--text);
}

.batch-bar button:disabled {
  opacity: 0.45;
}

.batch-bar button.danger {
  color: var(--danger);
}

.batch-count {
  font-size: 11.5px;
  color: var(--text-faint);
  margin-right: 2px;
  white-space: nowrap;
}
@media (max-width: 900px) {
  .shell {
    grid-template-columns: 1fr;
    grid-template-rows: auto 1fr;
    height: 100dvh;
  }

  .sidebar {
    padding-left: max(10px, env(safe-area-inset-left));
    padding-right: max(10px, env(safe-area-inset-right));
  }

  .list header {
    padding-top: max(12px, env(safe-area-inset-top));
  }

  .list footer {
    padding-bottom: max(8px, env(safe-area-inset-bottom));
  }

  .sidebar {
    flex-direction: row;
    align-items: center;
    gap: 8px;
    padding: 8px 10px;
    overflow-x: auto;
    border-right: none;
    border-bottom: 1px solid var(--border);
  }

  .section-label,
  .spacer,
  .account-text,
  .org-role {
    display: none;
  }

  .orgs {
    flex-direction: row;
  }

  .org {
    white-space: nowrap;
  }

  .nav-todos,
  .org-actions {
    flex-direction: row;
    white-space: nowrap;
  }

  .nav-todos {
    padding: 7px 10px;
  }

  .list {
    border-right: none;
  }

  .editor {
    display: none;
  }

  .shell.mobile-editor .list {
    display: none;
  }

  .shell.mobile-editor .editor {
    display: block;
    min-height: 0;
    overflow: hidden;
  }

  /* 进入编辑器后隐藏全局导航，把高度让给内容；返回列表用「‹ 列表」 */
  .shell.mobile-editor .sidebar {
    display: none;
  }

  .shell.mobile-editor {
    grid-template-rows: 1fr;
  }

  .back {
    display: block;
    padding: max(12px, env(safe-area-inset-top)) 16px 0;
    color: var(--accent);
    font-size: 13px;
  }
}
</style>
