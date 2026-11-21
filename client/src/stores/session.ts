import { acceptHMRUpdate, defineStore } from 'pinia'
import { invoke } from '@tauri-apps/api/core'
import { listen, type UnlistenFn } from '@tauri-apps/api/event'
import {
  api,
  clearTokens,
  errorMessage,
  getAccessToken,
  login,
  platform,
  serverUrl,
  setReauthHandler,
  setServerUrl,
} from '../lib/api'
import {
  clearReminderLog,
  fireDueReminders,
  forgetNotified,
  loadReminderLog,
  saveReminderLog,
  type ReminderLogEntry,
} from '../lib/reminders'
import {
  decryptPortableBackup,
  exportPortableBackup,
  readArchiveFile,
  restoreArchive,
} from '../lib/export'
import { nextOccurrence, normalizeRepeat, toLocalInput } from '../lib/repeat'
import { syncOrg } from '../lib/sync'
import type { IdentityInfo, ItemRow, NotePayload, OrgRow, TodoPayload, TodoView } from '../lib/types'

const DEVICE_NAME = `Knot · ${platform()}`

let unlistenChange: UnlistenFn | undefined
let unlistenError: UnlistenFn | undefined
let syncTimer: number | undefined
let pollTimer: number | undefined
let reminderTimer: number | undefined
let undoTimer: number | undefined
let lastTodoRefresh = 0

function emptyNote(): NotePayload {
  return { title: '', body: '', tags: [], attachments: [], pinned: false }
}

function emptyTodo(): TodoPayload {
  return { title: '', items: [], pinned: false }
}

/** 支持 "YYYY-MM-DD"（当天 09:00）与 "YYYY-MM-DDTHH:mm"（本地时间）。 */
export function parseDue(due?: string | null): number | null {
  if (!due) return null
  if (/^\d{4}-\d{2}-\d{2}$/.test(due)) {
    const [year, month, day] = due.split('-').map(Number)
    return new Date(year, month - 1, day, 9, 0, 0).getTime()
  }
  const ts = new Date(due).getTime()
  return Number.isNaN(ts) ? null : ts
}

export const useSession = defineStore('session', {
  state: () => ({
    ready: false,
    identity: null as IdentityInfo | null,
    server: serverUrl(),
    displayName: '',
    orgs: [] as OrgRow[],
    currentOrgId: '',
    items: [] as ItemRow[],
    selectedItemId: '',
    view: 'org' as 'org' | 'todos' | 'reminders',
    allTodos: [] as TodoView[],
    activeTag: '',
    deletedItems: [] as ItemRow[],
    reminderLog: [] as ReminderLogEntry[],
    undoTarget: null as ItemRow | null,
    unlockNonce: 0,
    syncing: false,
    status: '',
    error: '',
    lastSyncAt: '',
  }),

  getters: {
    currentOrg(state): OrgRow | undefined {
      return state.orgs.find((o) => o.org_id === state.currentOrgId)
    },
    selectedItem(state): ItemRow | undefined {
      return state.items.find((i) => i.item_id === state.selectedItemId)
    },
    /** 置顶优先，其次按更新时间倒序。 */
    sortedItems(state): ItemRow[] {
      return [...state.items].sort((a, b) => {
        const pa = a.payload.includes('"pinned":true') ? 1 : 0
        const pb = b.payload.includes('"pinned":true') ? 1 : 0
        if (pa !== pb) return pb - pa
        return b.updated_at.localeCompare(a.updated_at)
      })
    },
    overdueCount(state): number {
      const now = Date.now()
      return state.allTodos.filter((t) => t.dueTs !== null && t.dueTs <= now).length
    },
    openTodoCount(state): number {
      return state.allTodos.length
    },
    tagStats(state): Array<{ tag: string; count: number }> {
      const counts = new Map<string, number>()
      for (const item of state.items) {
        try {
          const payload = JSON.parse(item.payload) as { tags?: string[] }
          for (const tag of payload.tags ?? []) {
            const key = tag.trim()
            if (!key) continue
            counts.set(key, (counts.get(key) ?? 0) + 1)
          }
        } catch {
          // 忽略损坏条目
        }
      }
      return Array.from(counts.entries())
        .map(([tag, count]) => ({ tag, count }))
        .sort((a, b) => b.count - a.count || a.tag.localeCompare(b.tag))
        .slice(0, 16)
    },
  },

  actions: {
    async init() {
      try {
        setReauthHandler(async () => {
          if (!this.identity) return false
          try {
            await login(
              this.identity.account_id,
              (challengeId, nonce) => invoke<string>('sign_auth', { challengeId, nonce }),
              this.identity.sign_public_key,
              DEVICE_NAME,
            )
            return true
          } catch {
            return false
          }
        })
        this.identity = await invoke<IdentityInfo | null>('identity_current')
        if (this.identity) await this.enter()
      } catch (error) {
        this.error = errorMessage(error)
      } finally {
        this.ready = true
      }
    },

    /** 建立会话并载入本地组织。签名由 Rust 完成。 */
    async enter() {
      if (!this.identity) return
      this.server = serverUrl()
      this.error = ''
      try {
        await login(
          this.identity.account_id,
          (challengeId, nonce) => invoke<string>('sign_auth', { challengeId, nonce }),
          this.identity.sign_public_key,
          DEVICE_NAME,
        )
      } catch (error) {
        // 服务端不可达时保持离线可用
        this.error = `离线模式：${errorMessage(error)}`
      }

      try {
        const me = await api.me()
        this.displayName = me.data.displayName ?? ''
      } catch {
        // 离线时保留本机已知昵称
      }

      await invoke('org_bind_legacy', { server: this.server })
      this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
      await this.restoreRemoteOrgs()
      this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })

      if (!this.currentOrgId && this.orgs.length > 0) await this.selectOrg(this.orgs[0].org_id)
      await this.loadAllTodos()
      this.reminderLog = loadReminderLog()
      this.startReminderTimer()
    },

    /** 换设备场景：从服务端取回自封装的 OMK，恢复本账号已有组织。 */
    async restoreRemoteOrgs() {
      let remote: Array<{ id: string; name: string; role: string; keyVersion: number }> = []
      let keyring: Array<{ orgId: string; wrapped: string }> = []
      try {
        const [orgRes, keyRes] = await Promise.all([api.listOrgs(), api.keyring()])
        remote = orgRes.data
        keyring = keyRes.data
      } catch {
        return
      }

      const localIds = new Set(this.orgs.map((o) => o.org_id))
      for (const org of remote) {
        if (localIds.has(org.id)) continue
        const entry = keyring.find((k) => k.orgId === org.id)
        if (!entry) {
          this.status = `组织「${org.name}」缺少密钥，请用邀请串重新加入`
          continue
        }
        try {
          const omk = await invoke<string>('open_from_self', { blob: entry.wrapped, aad: org.id })
          await invoke('org_save', {
            org: {
              org_id: org.id,
              server: this.server,
              name: org.name,
              role: org.role,
              omk,
              key_version: org.keyVersion,
              cursor: 0,
              joined_at: new Date().toISOString(),
            } satisfies OrgRow,
          })
        } catch {
          this.status = `组织「${org.name}」的密钥无法解开（密钥已轮换？）`
        }
      }
    },

    /** 把 OMK 用自己身份公钥封装后托管到服务端，供新设备恢复。 */
    /** 切换服务器：清空当前会话与界面数据，重新登录，只显示新服务器上的组织。 */
    async switchServer(url: string) {
      await this.stopRealtime()
      window.clearInterval(reminderTimer)
      reminderTimer = undefined

      setServerUrl(url)
      clearTokens()
      this.server = serverUrl()

      this.orgs = []
      this.currentOrgId = ''
      this.items = []
      this.selectedItemId = ''
      this.view = 'org'
      this.allTodos = []
      this.deletedItems = []
      this.reminderLog = []
      this.undoTarget = null
      this.activeTag = ''
      this.error = ''
      this.status = ''

      await this.enter()
    },

    async backupOrgKey(org: OrgRow) {
      try {
        const wrapped = await invoke<string>('seal_to_self', { plaintext: org.omk, aad: org.org_id })
        await api.putKeyring(org.org_id, wrapped)
      } catch {
        // 备份失败不阻塞主流程，下次同步时可重试
      }
    },

    async createIdentity() {
      this.identity = await invoke<IdentityInfo>('identity_create')
      await this.enter()
    },

    async importIdentity(text: string) {
      this.identity = await invoke<IdentityInfo>('identity_import', { identity: text })
      await this.enter()
    },

    async logout() {
      setReauthHandler(null)
      await this.stopRealtime()
      window.clearInterval(reminderTimer)
      reminderTimer = undefined
      clearTokens()
      await invoke('identity_logout')
      this.$reset()
      this.ready = true
    },

    async createOrg(name: string) {
      const omk = await invoke<string>('new_omk')
      const created = await api.createOrg(name)
      const row: OrgRow = {
        org_id: created.data.id,
        server: this.server,
        name: created.data.name,
        role: created.data.role,
        omk,
        key_version: created.data.keyVersion,
        cursor: 0,
        joined_at: new Date().toISOString(),
      }
      await invoke('org_save', { org: row })
      await this.backupOrgKey(row)
      this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
      await this.selectOrg(row.org_id)
    },

    async joinOrg(inviteText: string) {
      const invite = await invoke<{
        invite_string: string
        org_id: string
        secret: string
        omk: string
        key_version: number
        expires_at: number
        invite_id: string
        secret_hash: string
      }>('invite_parse', { invite: inviteText.trim() })

      const joined = await api.join(invite.org_id, invite.secret)
      const row: OrgRow = {
        org_id: joined.data.orgId,
        server: this.server,
        name: joined.data.name,
        role: joined.data.role,
        omk: invite.omk,
        key_version: invite.key_version,
        cursor: 0,
        joined_at: new Date().toISOString(),
      }
      await invoke('org_save', { org: row })
      await this.backupOrgKey(row)
      this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
      await this.selectOrg(row.org_id)
    },

    async createInvite(maxUses = 1, expiresInHours = 72): Promise<string> {
      const org = this.currentOrg
      if (!org) throw new Error('请先选择组织')
      const inviteId = crypto.randomUUID()
      const expiresAt = Math.floor(Date.now() / 1000) + expiresInHours * 3600

      const created = await invoke<{
        invite_string: string
        org_id: string
        secret: string
        omk: string
        key_version: number
        expires_at: number
        invite_id: string
        secret_hash: string
      }>('invite_create', {
        orgId: org.org_id,
        omk: org.omk,
        inviteId,
        keyVersion: org.key_version,
        expiresAt,
      })

      await api.createInvite(org.org_id, {
        inviteId: created.invite_id,
        secretHash: created.secret_hash,
        expiresInHours,
        maxUses,
        label: DEVICE_NAME,
      })
      return created.invite_string
    },

    /** 修改本账号昵称（服务端同步，组织成员可见）。 */
    async setDisplayName(name: string) {
      const trimmed = name.trim()
      if (!trimmed) throw new Error('昵称不能为空')
      if (trimmed.length > 32) throw new Error('昵称最多 32 个字符')
      const res = await api.rename(trimmed)
      this.displayName = res.data.displayName ?? trimmed
    },

    async renameOrg(name: string) {
      const org = this.currentOrg
      if (!org) return
      await api.renameOrg(org.org_id, name)
      await invoke('org_save', { org: { ...org, name } })
      this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
    },

    async removeMember(accountId: string) {
      const org = this.currentOrg
      if (!org) return
      await api.removeMember(org.org_id, accountId)
    },

    async setMemberRole(accountId: string, role: string) {
      const org = this.currentOrg
      if (!org) return
      await api.setMemberRole(org.org_id, accountId, role)
    },

    /** 可移植备份：密码加密，任何账号都能恢复。 */
    async exportPortable(
      password: string,
    ): Promise<{ target: string; items: number; skipped: number; locked: number } | null> {
      const org = this.currentOrg
      if (!org) throw new Error('请先选择组织')
      return exportPortableBackup(org, password)
    },

    async importPortable(encrypted: string, password: string): Promise<string | null> {
      const archive = await decryptPortableBackup(encrypted, password)
      const orgId = await restoreArchive(archive)
      this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
      const org = this.orgs.find((o) => o.org_id === orgId)
      if (org) await this.backupOrgKey(org)
      await this.selectOrg(orgId)
      this.status = `已恢复 ${archive.items.length} 条记录`
      return orgId
    },

    /** 从 .knotbak 导入为新组织（重新封装附件），返回新组织 ID。 */
    async importArchive(): Promise<string | null> {
      const picked = await readArchiveFile()
      if (!picked) return null
      const orgId = await restoreArchive(picked.archive)
      this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
      const org = this.orgs.find((o) => o.org_id === orgId)
      if (org) await this.backupOrgKey(org)
      await this.selectOrg(orgId)
      this.status = `已导入 ${picked.archive.items.length} 条记录`
      return orgId
    },

    async revokeInvite(inviteId: string) {
      const org = this.currentOrg
      if (!org) return
      await api.revokeInvite(org.org_id, inviteId)
    },

    async leaveOrg() {
      const org = this.currentOrg
      if (!org) return
      await api.leaveOrg(org.org_id)
      await this.forgetOrg(org.org_id)
    },

    async deleteOrg() {
      const org = this.currentOrg
      if (!org) return
      await api.deleteOrg(org.org_id)
      await this.forgetOrg(org.org_id)
    },

    async forgetOrg(orgId: string) {
      await this.stopRealtime()
      await invoke('org_remove', { orgId })
      this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
      this.currentOrgId = ''
      this.items = []
      this.selectedItemId = ''
      this.view = 'org'
      this.activeTag = ''
      await this.loadAllTodos()
      if (this.orgs.length > 0) await this.selectOrg(this.orgs[0].org_id)
    },

    async selectOrg(orgId: string) {
      this.currentOrgId = orgId
      this.selectedItemId = ''
      this.view = 'org'
      this.activeTag = ''
      await this.reloadItems()
      await this.startRealtime()
      this.sync().catch(() => undefined)
      void this.loadAllTodos()
    },

    setView(view: 'org' | 'todos' | 'reminders') {
      this.view = view
      if (view === 'todos') void this.loadAllTodos()
      if (view === 'reminders') this.reminderLog = loadReminderLog()
    },

    /** 聚合所有组织的未完成待办，按到期时间排序。 */
    async loadAllTodos() {
      const todos: TodoView[] = []
      for (const org of this.orgs) {
        let items: ItemRow[] = []
        try {
          items = await invoke<ItemRow[]>('item_list', { orgId: org.org_id })
        } catch {
          continue
        }
        for (const item of items) {
          if (item.item_type !== 'todo') continue
          let payload: TodoPayload
          try {
            payload = JSON.parse(item.payload) as TodoPayload
          } catch {
            continue
          }
          for (const entry of payload.items ?? []) {
            if (entry.done) continue
            const dueTs = parseDue(entry.due)
            todos.push({
              orgId: org.org_id,
              orgName: org.name,
              itemId: item.item_id,
              itemTitle: payload.title ?? '',
              entry,
              dueTs,
              overdue: dueTs !== null && dueTs <= Date.now(),
            })
          }
        }
      }

      todos.sort((a, b) => (a.dueTs ?? Number.MAX_SAFE_INTEGER) - (b.dueTs ?? Number.MAX_SAFE_INTEGER))
      this.allTodos = todos
      lastTodoRefresh = Date.now()
    },

    /** 在聚合视图里勾选完成，写回对应组织的条目。 */
    async toggleTodoEntry(todo: TodoView) {
      const items = todo.orgId === this.currentOrgId
        ? this.items
        : await invoke<ItemRow[]>('item_list', { orgId: todo.orgId })
      const item = items.find((i) => i.item_id === todo.itemId)
      if (!item) return

      let payload: TodoPayload
      try {
        payload = JSON.parse(item.payload) as TodoPayload
      } catch {
        return
      }
      const entry = payload.items?.find((e) => e.id === todo.entry.id)
      if (!entry) return

      const repeat = normalizeRepeat(entry.repeat)
      if (!entry.done && repeat !== 'none') {
        // 重复待办：顺延到下一次，而不是标记完成
        const previousDue = entry.due ?? ''
        entry.due = nextOccurrence(entry.due, repeat)
        entry.done = false
        forgetNotified(item.item_id, entry.id, previousDue)
        this.status = `已顺延到 ${entry.due.replace('T', ' ')}`
      } else {
        entry.done = !entry.done
      }
      await invoke('item_save', {
        item: {
          ...item,
          payload: JSON.stringify(payload),
          dirty: true,
          updated_at: new Date().toISOString(),
        },
      })
      this.reindexItem({ ...item, payload: JSON.stringify(payload) })
      if (todo.orgId === this.currentOrgId) await this.reloadItems()
    },

    async openTodo(orgId: string, itemId: string) {
      this.view = 'org'
      if (this.currentOrgId !== orgId) {
        this.currentOrgId = orgId
        await this.reloadItems()
        await this.startRealtime()
      }
      this.selectedItemId = itemId
    },

    openReminder(log: ReminderLogEntry) {
      void this.openTodo(log.orgId, log.itemId)
      this.view = 'org'
    },

    /** 稍后提醒：把待办到期时间推后 N 分钟，并允许再次提醒。 */
    async snooze(log: ReminderLogEntry, minutes: number) {
      const items = log.orgId === this.currentOrgId
        ? this.items
        : await invoke<ItemRow[]>('item_list', { orgId: log.orgId })
      const item = items.find((i) => i.item_id === log.itemId)
      if (!item) return

      let payload: TodoPayload
      try {
        payload = JSON.parse(item.payload) as TodoPayload
      } catch {
        return
      }
      const entry = payload.items?.find((e) => e.id === log.entryId)
      if (!entry) return

      const previousDue = entry.due ?? ''
      entry.due = toLocalInput(new Date(Date.now() + minutes * 60_000))
      entry.done = false

      await invoke('item_save', {
        item: { ...item, payload: JSON.stringify(payload), dirty: true, updated_at: new Date().toISOString() },
      })
      forgetNotified(item.item_id, entry.id, previousDue)

      this.reminderLog = this.reminderLog.filter((e) => e.id !== log.id)
      saveReminderLog(this.reminderLog)
      this.status = `已推迟 ${minutes} 分钟`

      if (log.orgId === this.currentOrgId) await this.reloadItems()
      await this.loadAllTodos()
    },

    clearReminderHistory() {
      clearReminderLog()
      this.reminderLog = []
    },

    /** 每分钟检查到期提醒；系统通知 + 站内提示。 */
    startReminderTimer() {
      window.clearInterval(reminderTimer)
      const tick = async () => {
        // 全量重建每 5 分钟一次，其余分钟直接复用内存索引
        if (Date.now() - lastTodoRefresh > 5 * 60_000) await this.loadAllTodos()
        try {
          const fired = await fireDueReminders(this.allTodos)
          if (fired.length > 0) {
            this.reminderLog = [...fired, ...this.reminderLog].slice(0, 200)
            this.status = `已提醒 ${fired.length} 条到期待办`
          }
        } catch {
          // 通知失败不影响主流程
        }
      }
      void tick()
      reminderTimer = window.setInterval(() => void tick(), 60_000)
    },

    /** SSE 订阅 + 60 秒兜底轮询；事件到达后 700ms 合并触发一次同步。 */
    async startRealtime() {
      await this.stopRealtime()
      const org = this.currentOrg
      const token = getAccessToken()
      if (!org || !token) return

      try {
        await invoke('start_events', {
          orgId: org.org_id,
          since: org.cursor,
          server: serverUrl(),
          token,
        })
        unlistenChange = await listen<string>('knot-change', () => {
          window.clearTimeout(syncTimer)
          syncTimer = window.setTimeout(() => void this.sync(), 700)
        })
        unlistenError = await listen<string>('knot-events-error', (event) => {
          this.status = `实时连接中断：${event.payload}（自动重连中）`
        })
      } catch (error) {
        this.status = `实时同步不可用：${errorMessage(error)}`
      }

      pollTimer = window.setInterval(() => void this.sync(), 60_000)
    },

    async stopRealtime() {
      window.clearTimeout(syncTimer)
      window.clearInterval(pollTimer)
      pollTimer = undefined
      unlistenChange?.()
      unlistenError?.()
      unlistenChange = undefined
      unlistenError = undefined
      try {
        await invoke('stop_events')
      } catch {
        // 忽略：可能尚未启动
      }
    },

    async reloadItems() {
      if (!this.currentOrgId) {
        this.items = []
        return
      }
      this.items = await invoke<ItemRow[]>('item_list', { orgId: this.currentOrgId })
      if (this.items.length > 0 && !this.items.some((i) => i.item_id === this.selectedItemId)) {
        this.selectedItemId = this.items[0].item_id
      }
      if (this.items.length === 0) this.selectedItemId = ''
    },

    async newItem(type: 'note' | 'todo') {
      if (!this.currentOrgId) throw new Error('请先创建或加入组织')
      const payload = type === 'note' ? JSON.stringify(emptyNote()) : JSON.stringify(emptyTodo())
      const item: ItemRow = {
        item_id: crypto.randomUUID(),
        org_id: this.currentOrgId,
        item_type: type,
        payload,
        scope: 'org',
        base_payload: '',
        locked: false,
        rev: 0,
        dirty: true,
        deleted: false,
        updated_at: new Date().toISOString(),
      }
      await invoke('item_save', { item })
      this.items = await invoke<ItemRow[]>('item_list', { orgId: this.currentOrgId })
      this.selectedItemId = item.item_id
      this.view = 'org'
    },

    /** 增量维护待办索引：只重算发生变化的这一条，不扫全库。 */
    reindexItem(item: ItemRow) {
      const org = this.orgs.find((o) => o.org_id === item.org_id)
      this.allTodos = this.allTodos.filter((t) => !(t.orgId === item.org_id && t.itemId === item.item_id))
      if (item.deleted || item.item_type !== 'todo' || !org) return

      try {
        const payload = JSON.parse(item.payload) as TodoPayload
        for (const entry of payload.items ?? []) {
          if (entry.done) continue
          const dueTs = parseDue(entry.due)
          this.allTodos.push({
            orgId: item.org_id,
            orgName: org.name,
            itemId: item.item_id,
            itemTitle: payload.title ?? '',
            entry,
            dueTs,
            overdue: dueTs !== null && dueTs <= Date.now(),
          })
        }
        this.allTodos.sort(
          (a, b) => (a.dueTs ?? Number.MAX_SAFE_INTEGER) - (b.dueTs ?? Number.MAX_SAFE_INTEGER),
        )
        lastTodoRefresh = Date.now()
      } catch {
        // 损坏的 payload 不进索引
      }
    },

    async saveItem(item: ItemRow) {
      await invoke('item_save', { item })
      const index = this.items.findIndex((i) => i.item_id === item.item_id)
      if (index >= 0) this.items[index] = item
      this.reindexItem(item)
    },

    async deleteItem(itemId: string) {
      const item = this.items.find((i) => i.item_id === itemId)
      if (!item) return
      const tombstone: ItemRow = { ...item, deleted: true, dirty: true, updated_at: new Date().toISOString() }
      await invoke('item_save', { item: tombstone })
      this.items = this.items.filter((i) => i.item_id !== itemId)
      this.selectedItemId = this.items[0]?.item_id ?? ''
      this.reindexItem(tombstone)

      this.undoTarget = tombstone
      window.clearTimeout(undoTimer)
      undoTimer = window.setTimeout(() => {
        this.undoTarget = null
      }, 8000)
    },

    async undoDelete() {
      const target = this.undoTarget
      if (!target) return
      window.clearTimeout(undoTimer)
      this.undoTarget = null
      await this.restoreRow({ ...target, deleted: false, dirty: true, updated_at: new Date().toISOString() })
    },

    async restoreRow(row: ItemRow) {
      await invoke('item_save', { item: row })
      await this.reloadItems()
      await this.loadDeleted()
      this.reindexItem(row)
    },

    async unlockItem(itemId: string, password: string) {
      await invoke('item_unlock', { itemId, password })
      await this.reloadItems()
      this.unlockNonce += 1
    },

    async lockItem(itemId: string, password: string) {
      await invoke('item_lock', { itemId, password })
      await this.reloadItems()
      this.unlockNonce += 1
    },

    async changeItemPassword(itemId: string, oldPassword: string, newPassword: string) {
      await invoke('item_change_password', { itemId, oldPassword, newPassword })
      await this.reloadItems()
    },

    async removeItemPassword(itemId: string, password: string) {
      await invoke('item_remove_password', { itemId, password })
      await this.reloadItems()
      this.unlockNonce += 1
    },

    /** 批量修改 payload 字段（置顶 / 锁定等）。 */
    async patchItems(ids: string[], patch: (payload: Record<string, unknown>) => void) {
      const now = new Date().toISOString()
      for (const id of ids) {
        const item = this.items.find((i) => i.item_id === id)
        if (!item) continue
        let payload: Record<string, unknown>
        try {
          payload = JSON.parse(item.payload) as Record<string, unknown>
        } catch {
          continue
        }
        patch(payload)
        await invoke('item_save', {
          item: { ...item, payload: JSON.stringify(payload), dirty: true, updated_at: now },
        })
      }
      await this.reloadItems()
      await this.loadAllTodos()
      this.unlockNonce += 1
    },

    async batchPin(ids: string[], pinned: boolean) {
      await this.patchItems(ids, (payload) => {
        payload.pinned = pinned
      })
    },

    async batchLock(ids: string[], locked: boolean) {
      await this.patchItems(ids, (payload) => {
        payload.editingLocked = locked
      })
    },

    async batchDelete(ids: string[]) {
      const now = new Date().toISOString()
      for (const id of ids) {
        const item = this.items.find((i) => i.item_id === id)
        if (!item) continue
        await invoke('item_save', {
          item: { ...item, deleted: true, dirty: true, updated_at: now },
        })
      }
      this.selectedItemId = ''
      await this.reloadItems()
      await this.loadAllTodos()
      this.unlockNonce += 1
    },

    async loadDeleted() {
      if (!this.currentOrgId) {
        this.deletedItems = []
        return
      }
      this.deletedItems = await invoke<ItemRow[]>('item_list_deleted', { orgId: this.currentOrgId })
    },

    async restoreItem(itemId: string) {
      const row = this.deletedItems.find((i) => i.item_id === itemId)
      if (!row) return
      await this.restoreRow({ ...row, deleted: false, dirty: true, updated_at: new Date().toISOString() })
    },

    async purgeItem(itemId: string) {
      const row = this.deletedItems.find((i) => i.item_id === itemId)
      // 先确保墓碑已上传，否则其他设备仍会看到该条
      if (row?.dirty) await this.sync()
      await invoke('item_purge', { itemId })
      this.deletedItems = this.deletedItems.filter((i) => i.item_id !== itemId)
    },

    async emptyTrash() {
      if (!this.currentOrgId) return
      if (this.deletedItems.some((i) => i.dirty)) await this.sync()
      await invoke('trash_empty', { orgId: this.currentOrgId })
      this.deletedItems = []
    },

    setTag(tag: string) {
      this.activeTag = this.activeTag === tag ? '' : tag
    },

    async sync() {
      const org = this.currentOrg
      if (!org || this.syncing) return
      this.syncing = true
      this.error = ''
      try {
        const result = await syncOrg(org)
        this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
        await this.reloadItems()
        void this.loadAllTodos()
        this.lastSyncAt = new Date().toLocaleTimeString()
        const parts = [`上行 ${result.pushed}`, `下行 ${result.pulled}`]
        if (result.conflicts) parts.push(`冲突 ${result.conflicts}`)
        if (result.denied) parts.push(`无权限 ${result.denied}`)
        this.status =
          result.pushed + result.pulled + result.conflicts + result.denied === 0
            ? '已是最新'
            : parts.join(' · ')
      } catch (error) {
        this.status = ''
        this.error = errorMessage(error)
      } finally {
        this.syncing = false
      }
    },
  },
})

// 开发模式下让 Vite HMR 正确替换 store（否则页面更新了、旧 store 仍缺新 action）
if (import.meta.hot) {
  import.meta.hot.accept(acceptHMRUpdate(useSession, import.meta.hot))
}
