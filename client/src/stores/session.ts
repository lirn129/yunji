import { acceptHMRUpdate, defineStore } from 'pinia'
import { invoke } from '@tauri-apps/api/core'
import { listen, type UnlistenFn } from '@tauri-apps/api/event'
import {
  api,
  clearTokens,
  downloadBlob,
  errorMessage,
  login,
  platform,
  serverUrl,
  setReauthHandler,
  setServerUrl,
  uploadBlob,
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
import { openAttachment } from '../lib/blobCrypto'
import { clearAttachmentCache } from '../lib/mediaCache'
import { b64ToText, utf8ToB64 } from '../lib/files'
import { nextOmkHistory, omkChain } from '../lib/orgkeys'
import { nextOccurrence, normalizeRepeat, toLocalInput } from '../lib/repeat'
import { syncOrg } from '../lib/sync'
import type {
  IdentityInfo,
  ItemRow,
  NotePayload,
  OrgRow,
  Payload,
  RemoteItem,
  TodoPayload,
  TodoView,
} from '../lib/types'

const DEVICE_NAME = `云记 · ${platform()}`

let unlistenChange: UnlistenFn | undefined
let unlistenComment: UnlistenFn | undefined
let unlistenError: UnlistenFn | undefined
let syncTimer: number | undefined
let pollTimer: number | undefined
let presenceTimer: number | undefined
let reminderTimer: number | undefined
let undoTimer: number | undefined
let lastTodoRefresh = 0

/**
 * 解开密钥环信封。
 * - 新格式（轮换后）：明文是 OMK 历史数组的 JSON
 * - 旧格式（0.1.x）：明文是 32 字节 OMK，open_from_self 返回的 base64 就是 OMK 本身
 * 注意：不能对旧格式做 base64 解码，否则会得到乱码并导致条目静默解密失败。
 */
async function keyringChain(orgId: string, wrapped: string): Promise<string[]> {
  const opened = await invoke<string>('open_from_self', { blob: wrapped, aad: orgId })
  try {
    const text = b64ToText(opened)
    if (text.trimStart().startsWith('[')) {
      const parsed = JSON.parse(text) as unknown
      if (Array.isArray(parsed)) {
        return parsed.filter((v): v is string => typeof v === 'string' && v.length > 0)
      }
    }
  } catch {
    // 不是 JSON：按旧格式处理
  }
  return opened ? [opened] : []
}

/** OMK 必须是 32 字节的 base64（44 字符带填充）。 */
function isOmk(value: string): boolean {
  try {
    return atob(value).length === 32
  } catch {
    return false
  }
}

const rotationKeyStore = (orgId: string) => `yunji-rotation:${orgId}`

function isLockedWrap(wrappedKey: string): boolean {
  try {
    const raw = atob(wrappedKey)
    return raw.length === 77 && raw.charCodeAt(0) === 2
  } catch {
    return false
  }
}

/** 轮换时把笔记附件用新 OMK 重新封装，返回是否改动了附件。 */
async function resealAttachments(
  org: OrgRow,
  note: NotePayload,
  newOmk: string,
): Promise<number> {
  let count = 0
  for (const attachment of note.attachments ?? []) {
    const sealed = await downloadBlob(org.org_id, attachment.id)
    let plain: string
    try {
      // 组织范围内条目：兼容历史上误用 personal 密钥的附件
      plain = await openAttachment(org, 'org', attachment.id, sealed, attachment.format)
    } catch {
      throw new Error(`附件「${attachment.name}」无法解密`)
    }

    const newId = crypto.randomUUID()
    const resealed = await invoke<string>('seal_blob', { omk: newOmk, blobId: newId, data: plain })
    await uploadBlob(org.org_id, newId, resealed)
    attachment.id = newId
    delete attachment.format
    count += 1
  }
  return count
}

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
    rotating: false,
    rotationStage: '',
    presence: [] as Array<{ accountId: string; deviceId: string; itemId: string | null; updatedAt: string }>,
    presenceNames: {} as Record<string, string>,
    keyRotationHint: false,
    displayName: '',
    orgs: [] as OrgRow[],
    currentOrgId: '',
    items: [] as ItemRow[],
    selectedItemId: '',
    view: 'notes' as 'notes' | 'todos' | 'reminders',
    todoScope: 'org' as 'org' | 'all',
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
    /** 最近一条 SSE 评论事件（用于讨论面板即时刷新） */
    commentEvent: null as { orgId: string; itemId: string; at: number } | null,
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
              this.identity.enc_public_key,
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
      clearAttachmentCache()
      this.server = serverUrl()
      this.error = ''
      try {
        await login(
          this.identity.account_id,
          (challengeId, nonce) => invoke<string>('sign_auth', { challengeId, nonce }),
          this.identity.sign_public_key,
          DEVICE_NAME,
          this.identity.enc_public_key,
        )
        // 记住该账号使用的服务器，切换账号时恢复
        void invoke('account_set_server', { server: this.server }).catch(() => undefined)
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
      else if (this.currentOrgId) this.startPresence()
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

      // 服务端已不含的组织（被删除、或本身份本就不属于它）不再保留本地副本
      const remoteIds = new Set(remote.map((o) => o.id))
      const stale = this.orgs.filter((o) => o.server === this.server && !remoteIds.has(o.org_id))
      for (const org of stale) {
        await invoke('org_remove', { orgId: org.org_id })
        if (this.currentOrgId === org.org_id) {
          this.currentOrgId = ''
          this.items = []
          this.selectedItemId = ''
        }
      }
      if (stale.length > 0) {
        this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
      }

      for (const remoteOrg of remote) {
        const local = this.orgs.find((o) => o.org_id === remoteOrg.id && o.server === this.server)
        // 已是最新密钥版本且本机 OMK 有效：不用动
        if (local && local.key_version >= remoteOrg.keyVersion && isOmk(local.omk)) continue

        const entry = keyring.find((k) => k.orgId === remoteOrg.id)
        if (!entry) {
          this.status = local
            ? `组织「${remoteOrg.name}」的密钥已轮换，但本机没有新密钥，请让创建者重新分发`
            : `组织「${remoteOrg.name}」缺少密钥，请用邀请串重新加入`
          continue
        }

        try {
          const chain = await keyringChain(remoteOrg.id, entry.wrapped)
          if (chain.length === 0) throw new Error('empty keyring')
          const omk = chain[chain.length - 1]
          const history = chain.slice(0, -1)
          await invoke('org_save', {
            org: {
              org_id: remoteOrg.id,
              server: this.server,
              name: remoteOrg.name,
              role: remoteOrg.role,
              omk,
              omk_history: JSON.stringify(history),
              key_version: remoteOrg.keyVersion,
              cursor: local ? local.cursor : 0,
              joined_at: local?.joined_at ?? new Date().toISOString(),
            } satisfies OrgRow,
          })
          if (local) {
            // 新密钥下的内容全部重新拉取一次
            await invoke('cursor_reset', { orgId: remoteOrg.id })
            this.status = `已接收组织「${remoteOrg.name}」的新密钥`
          }
        } catch {
          this.status = `组织「${remoteOrg.name}」的密钥无法解开（密钥已轮换？）`
        }
      }
    },

    /** 轮换后由服务端版本号触发：取回本账号的新密钥并重同步。 */
    async refreshOrgKey(): Promise<boolean> {
      const org = this.currentOrg
      if (!org) return false
      const remote = await api.listOrgs()
      const meta = remote.data.find((o) => o.id === org.org_id)
      if (!meta || meta.keyVersion <= org.key_version) return false

      const ring = await api.keyring()
      const entry = ring.data.find((k) => k.orgId === org.org_id)
      if (!entry) throw new Error('组织密钥已轮换，但本机没有新密钥，请让创建者重新分发')

      const chain = await keyringChain(org.org_id, entry.wrapped)
      if (chain.length === 0) throw new Error('组织密钥已轮换，但信封为空')

      const omk = chain[chain.length - 1]
      await invoke('org_save', {
        org: {
          ...org,
          omk,
          omk_history: JSON.stringify(chain.slice(0, -1)),
          key_version: meta.keyVersion,
        } satisfies OrgRow,
      })
      await invoke('cursor_reset', { orgId: org.org_id })
      this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
      this.status = `已更新组织「${org.name}」的密钥`
      return true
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
      this.view = 'notes'
      this.todoScope = 'org'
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

    /**
     * 身份轮换（身份串泄露应急）：换一对新密钥，把成员关系、所有权与授权迁移到新账号，
     * 旧身份立即停用；随后对新身份重新轮换各组织密钥，让旧身份再也解不开以后的内容。
     * 返回新身份串，用户必须重新保存。
     */
    async rotateIdentity(): Promise<string> {
      if (!this.identity) throw new Error('还没有身份')
      const previous = this.identity

      const next = await invoke<IdentityInfo>('identity_generate')
      const message = `yunji-identity-v1\n${previous.account_id}\n${next.account_id}`
      const proof = await invoke<string>('sign_message', { identity: next.identity, message })
      await api.rotateIdentity({
        newAccountId: next.account_id,
        newSignPublicKey: next.sign_public_key,
        newEncPublicKey: next.enc_public_key,
        proof,
      })

      await this.stopRealtime()
      window.clearInterval(reminderTimer)
      reminderTimer = undefined
      clearTokens()

      this.identity = await invoke<IdentityInfo>('identity_import', { identity: next.identity })
      // 旧身份已停用，从本机账号列表中移除（本地库也一并删除）
      try {
        await invoke('account_forget', { accountId: previous.account_id })
      } catch {
        // 旧账号清理失败不影响新身份使用
      }
      await this.enter()

      const failures: string[] = []
      for (const org of [...this.orgs]) {
        if (org.role !== 'owner') continue
        try {
          this.currentOrgId = org.org_id
          await this.rotateOrgKey()
        } catch (error) {
          failures.push(`${org.name}：${errorMessage(error)}`)
        }
      }

      this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
      if (this.orgs.length > 0) await this.selectOrg(this.currentOrgId || this.orgs[0].org_id)
      this.status = failures.length
        ? `身份已轮换，但部分组织密钥未能更新：${failures.join('；')}`
        : '身份已轮换，旧身份已停用'
      return next.identity
    },

    async logout() {
      setReauthHandler(null)
      clearAttachmentCache()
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
        omk_history: '[]',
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
        omk_history: '[]',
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
      if (org.role === 'owner') this.keyRotationHint = true
    },

    /**
     * 轮换组织密钥：被移除的成员将无法解开之后写入的内容。
     * 流程：换新 OMK → 重封全部条目/附件 → 把新密钥分发给当前成员 → 提升版本号。
     * 中途失败可重试（新密钥暂存在本机，组织保持在轮换状态）。
     */
    async rotateOrgKey(): Promise<void> {
      const org = this.currentOrg
      if (!org) throw new Error('请先选择组织')
      if (org.role !== 'owner') throw new Error('只有创建者可以轮换组织密钥')
      if (this.rotating) return

      this.rotating = true
      this.rotationStage = ''
      this.error = ''
      let begun = false
      try {
        const detail = (await api.orgDetail(org.org_id)).data
        let target: number
        let newOmk: string

        if (detail.rotationInProgress) {
          const pending = localStorage.getItem(rotationKeyStore(org.org_id))
          if (!pending) throw new Error('上一次轮换尚未完成，但本机没有新密钥，请在发起轮换的设备上继续')
          newOmk = pending
          target = detail.keyVersion + 1
          begun = true
        } else {
          const started = (await api.rotationBegin(org.org_id, detail.keyVersion)).data
          target = started.keyVersion
          newOmk = await invoke<string>('new_omk')
          localStorage.setItem(rotationKeyStore(org.org_id), newOmk)
          begun = true
        }

        const oldChain = omkChain(org)

        this.rotationStage = '读取最新内容…'
        const items: RemoteItem[] = []
        let cursor = 0
        for (let page = 0; page < 500; page += 1) {
          const res = await api.changes(org.org_id, cursor)
          items.push(...res.data.items)
          if (!res.data.hasMore) break
          cursor = res.data.nextCursor
        }

        const work = items.filter(
          (i) => !i.deleted && i.scope === 'org' && i.keyVersion < target && !isLockedWrap(i.wrappedKey),
        )

        // 预检：全部能解开才动手，避免轮换中途留下不可读内容
        this.rotationStage = '校验旧内容…'
        const opened = new Map<string, string>()
        let unreadable = 0
        for (const item of work) {
          let text: string | null = null
          for (const omk of oldChain) {
            try {
              text = await invoke<string>('open_item', {
                scope: 'org',
                omk,
                itemId: item.itemId,
                itemType: item.type,
                wrappedKey: item.wrappedKey,
                nonce: item.nonce,
                ciphertext: item.ciphertext,
              })
              break
            } catch {
              // 换下一把旧密钥
            }
          }
          if (text === null) unreadable += 1
          else opened.set(item.itemId, text)
        }

        if (unreadable > 0) {
          await api.rotationCancel(org.org_id)
          localStorage.removeItem(rotationKeyStore(org.org_id))
          throw new Error(`有 ${unreadable} 条内容无法用现有密钥解开，已取消轮换（组织密钥未改变）`)
        }

        let resealedItems = 0
        let resealedFiles = 0
        for (const item of work) {
          this.rotationStage = `重新加密 ${resealedItems + 1}/${work.length}`
          const payload = JSON.parse(opened.get(item.itemId)!) as Payload
          if (item.type === 'note') {
            resealedFiles += await resealAttachments(org, payload as NotePayload, newOmk)
          }

          const sealed = await invoke<{ wrapped_key: string; nonce: string; ciphertext: string }>('seal_item', {
            scope: 'org',
            omk: newOmk,
            itemId: item.itemId,
            itemType: item.type,
            payload: JSON.stringify(payload),
          })

          try {
            await api.putItem(
              org.org_id,
              item.itemId,
              item.rev,
              {
                type: item.type,
                deleted: false,
                keyVersion: target,
                scope: 'org',
                wrappedKey: sealed.wrapped_key,
                nonce: sealed.nonce,
                ciphertext: sealed.ciphertext,
              },
              crypto.randomUUID(),
            )
          } catch {
            // 版本被别处更新：取最新的一次再写
            const fresh = await api.getItem(org.org_id, item.itemId)
            await api.putItem(
              org.org_id,
              item.itemId,
              fresh.data.rev,
              {
                type: item.type,
                deleted: false,
                keyVersion: target,
                scope: 'org',
                wrappedKey: sealed.wrapped_key,
                nonce: sealed.nonce,
                ciphertext: sealed.ciphertext,
              },
              crypto.randomUUID(),
            )
          }
          resealedItems += 1
        }

        this.rotationStage = '分发新密钥…'
        const history = nextOmkHistory(org)
        const envelope = utf8ToB64(JSON.stringify([...history, newOmk]))
        const entries: Array<{ accountId: string; wrapped: string }> = []
        for (const member of detail.members) {
          if (!member.encPublicKey) {
            throw new Error(
              `${member.displayName || member.accountId.slice(0, 8)} 尚未上传加密公钥，请让对方用最新客户端登录一次`,
            )
          }
          const wrapped = await invoke<string>('seal_to_public', {
            pk: member.encPublicKey,
            plaintext: envelope,
            aad: org.org_id,
          })
          entries.push({ accountId: member.accountId, wrapped })
        }
        await api.rotationKeyring(org.org_id, entries)

        this.rotationStage = '完成轮换…'
        const complete = (await api.rotationComplete(org.org_id)).data

        await invoke('org_save', {
          org: {
            ...org,
            omk: newOmk,
            omk_history: JSON.stringify(history),
            key_version: complete.keyVersion,
            cursor: 0,
          } satisfies OrgRow,
        })
        await invoke('cursor_reset', { orgId: org.org_id })
        localStorage.removeItem(rotationKeyStore(org.org_id))
        this.keyRotationHint = false
        this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
        await this.reloadItems()
        this.status = `已轮换到密钥 v${complete.keyVersion}：重封 ${resealedItems} 条内容${
          resealedFiles ? `、${resealedFiles} 个附件` : ''
        }`
        await this.sync()
      } catch (error) {
        if (begun && !localStorage.getItem(rotationKeyStore(org.org_id))) {
          // 已取消或已完成，保持原状
        } else if (begun) {
          this.error = `${errorMessage(error)}（可重新点击「轮换密钥」继续）`
        } else {
          this.error = errorMessage(error)
        }
        throw error
      } finally {
        this.rotating = false
        this.rotationStage = ''
      }
    },

    /** 把组织所有权转让给成员；自己降为管理员。 */
    async transferOwner(accountId: string) {
      const org = this.currentOrg
      if (!org) throw new Error('请先选择组织')
      const res = await api.transferOwner(org.org_id, accountId)
      await invoke('org_save', {
        org: { ...org, role: res.data.myRole } satisfies OrgRow,
      })
      this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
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

    /** 从 .yunjibak 导入为新组织（重新封装附件），返回新组织 ID。 */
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
      this.view = 'notes'
      this.todoScope = 'org'
      this.activeTag = ''
      await this.loadAllTodos()
      if (this.orgs.length > 0) await this.selectOrg(this.orgs[0].org_id)
    },

    async selectOrg(orgId: string) {
      this.currentOrgId = orgId
      this.selectedItemId = ''
      if (this.view === 'reminders') this.view = 'notes'
      this.todoScope = 'org'
      this.activeTag = ''
      await this.reloadItems()
      try {
        const detail = await api.orgDetail(orgId)
        this.presenceNames = Object.fromEntries(
          detail.data.members.map((m) => [m.accountId, m.displayName || `${m.accountId.slice(0, 6)}…`]),
        )
      } catch {
        this.presenceNames = {}
      }
      this.startPresence()
      await this.startRealtime()
      this.sync().catch(() => undefined)
      void this.loadAllTodos()
    },

    /** 上报在线/正在查看的条目，并拉取其他成员的状态（15 秒一次）。 */
    async syncPresence() {
      const org = this.currentOrg
      if (!org) {
        this.presence = []
        return
      }
      try {
        const res = await api.touchPresence(org.org_id, this.selectedItemId || null)
        this.presence = res.data.filter((p) => p.accountId !== this.identity?.account_id)
      } catch {
        // 离线时忽略
      }
    },

    startPresence() {
      window.clearInterval(presenceTimer)
      void this.syncPresence()
      presenceTimer = window.setInterval(() => void this.syncPresence(), 15_000)
    },

    stopPresence() {
      window.clearInterval(presenceTimer)
      presenceTimer = undefined
      this.presence = []
    },

    setView(view: 'notes' | 'todos' | 'reminders') {
      this.view = view
      const current = this.items.find((i) => i.item_id === this.selectedItemId)
      if (
        view === 'reminders' ||
        (view === 'notes' && current && current.item_type !== 'note') ||
        (view === 'todos' && current && current.item_type !== 'todo')
      ) {
        this.selectedItemId = ''
      }
      if (view === 'todos') void this.loadAllTodos()
      if (view === 'reminders') this.reminderLog = loadReminderLog()
    },

    setTodoScope(scope: 'org' | 'all') {
      this.todoScope = scope
      if (scope === 'all') void this.loadAllTodos()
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
      this.view = 'todos'
      this.todoScope = 'org'
      if (this.currentOrgId !== orgId) {
        this.currentOrgId = orgId
        await this.reloadItems()
        await this.startRealtime()
      }
      this.selectedItemId = itemId
    },

    openReminder(log: ReminderLogEntry) {
      void this.openTodo(log.orgId, log.itemId)
    },

    async openItem(orgId: string, itemId: string) {
      if (this.currentOrgId !== orgId) await this.selectOrg(orgId)
      const item = this.items.find((i) => i.item_id === itemId)
      if (item?.item_type === 'todo') {
        this.view = 'todos'
        this.todoScope = 'org'
      } else if (item?.item_type === 'note') {
        this.view = 'notes'
      }
      this.selectedItemId = itemId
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
          const fired = await fireDueReminders(this.allTodos, this.identity?.account_id ?? '')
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
      if (!org) return

      try {
        await invoke('start_events', {
          orgId: org.org_id,
          since: org.cursor,
          server: serverUrl(),
        })
        unlistenChange = await listen<string>('yunji-change', () => {
          window.clearTimeout(syncTimer)
          syncTimer = window.setTimeout(() => void this.sync(), 700)
        })
        unlistenComment = await listen<string>('yunji-comment', (event) => {
          try {
            const data = JSON.parse(event.payload) as { orgId?: string; itemId?: string }
            if (data.itemId) {
              this.commentEvent = {
                orgId: data.orgId ?? org.org_id,
                itemId: data.itemId,
                at: Date.now(),
              }
            }
          } catch {
            // 忽略格式异常的事件
          }
        })
        unlistenError = await listen<string>('yunji-events-error', (event) => {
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
      this.stopPresence()
      unlistenChange?.()
      unlistenComment?.()
      unlistenError?.()
      unlistenChange = undefined
      unlistenComment = undefined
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
      // 手机/窄屏不自动选中第一条，否则一打开应用就进入编辑器，看不到列表
      const compact = window.matchMedia('(max-width: 900px)').matches
      const selectable =
        this.view === 'todos' && this.todoScope === 'org'
          ? this.items.filter((i) => i.item_type === 'todo')
          : this.view === 'notes'
            ? this.items.filter((i) => i.item_type === 'note')
            : []
      const inView = selectable.some((i) => i.item_id === this.selectedItemId)
      if (!inView) {
        if (!compact && selectable.length > 0) this.selectedItemId = selectable[0].item_id
        else if (!this.items.some((i) => i.item_id === this.selectedItemId)) this.selectedItemId = ''
      }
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
      this.view = type === 'note' ? 'notes' : 'todos'
      this.todoScope = 'org'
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
      this.selectedItemId = this.items.find((i) => i.item_type === item.item_type)?.item_id ?? ''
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

    /** 把历史版本写回为最新版本（服务端会再生成一条新版本与审计）。 */
    async restoreVersion(itemId: string, versionId: string) {
      const org = this.currentOrg
      if (!org) throw new Error('请先选择组织')
      const item = this.items.find((i) => i.item_id === itemId)
      if (!item) throw new Error('条目不存在')

      const version = await api.getVersion(org.org_id, itemId, versionId)
      const v = version.data

      // 旧版本可能用轮换前的密钥加密：先解开，再用当前密钥重新封装
      let payloadText: string | null = null
      for (const omk of v.scope === 'org' ? omkChain(org) : [org.omk]) {
        try {
          payloadText = await invoke<string>('open_item', {
            scope: v.scope,
            omk,
            itemId,
            itemType: v.type,
            wrappedKey: v.wrappedKey,
            nonce: v.nonce,
            ciphertext: v.ciphertext,
          })
          break
        } catch {
          // 换下一把旧密钥
        }
      }
      if (payloadText === null) throw new Error('无法解密该历史版本（缺少当时的密钥）')

      const sealed = await invoke<{ wrapped_key: string; nonce: string; ciphertext: string }>('seal_item', {
        scope: v.scope,
        omk: org.omk,
        itemId,
        itemType: v.type,
        payload: payloadText,
      })

      await api.putItem(
        org.org_id,
        itemId,
        item.rev,
        {
          type: v.type,
          deleted: false,
          keyVersion: org.key_version,
          scope: v.scope,
          wrappedKey: sealed.wrapped_key,
          nonce: sealed.nonce,
          ciphertext: sealed.ciphertext,
        },
        crypto.randomUUID(),
      )

      await this.sync()
      await this.reloadItems()
      this.unlockNonce += 1
      this.status = `已恢复到 rev ${v.rev}`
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
        try {
          await this.refreshOrgKey()
        } catch (keyError) {
          this.error = errorMessage(keyError)
        }
        const active = this.currentOrg ?? org
        const result = await syncOrg(active)
        this.orgs = await invoke<OrgRow[]>('org_list', { server: this.server })
        await this.reloadItems()
        void this.loadAllTodos()
        this.error = ''
        this.lastSyncAt = new Date().toLocaleTimeString()
        const parts = [`上行 ${result.pushed}`, `下行 ${result.pulled}`]
        if (result.merged) parts.push(`自动合并 ${result.merged}`)
        if (result.conflicts) parts.push(`冲突 ${result.conflicts}`)
        if (result.denied) parts.push(`无权限 ${result.denied}`)
        if (result.undecrypted) parts.push(`无法解密 ${result.undecrypted}`)
        this.status =
          result.pushed + result.pulled + result.merged + result.conflicts + result.denied === 0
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
