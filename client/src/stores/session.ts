import { defineStore } from 'pinia'
import { invoke } from '@tauri-apps/api/core'
import { listen, type UnlistenFn } from '@tauri-apps/api/event'
import { api, clearTokens, errorMessage, getAccessToken, login, platform, serverUrl } from '../lib/api'
import { syncOrg } from '../lib/sync'
import type { IdentityInfo, ItemRow, NotePayload, OrgRow, TodoPayload } from '../lib/types'

const DEVICE_NAME = `Knot · ${platform()}`

let unlistenChange: UnlistenFn | undefined
let unlistenError: UnlistenFn | undefined
let syncTimer: number | undefined
let pollTimer: number | undefined

function emptyNote(): NotePayload {
  return { title: '', body: '', tags: [] }
}

function emptyTodo(): TodoPayload {
  return { title: '', items: [] }
}

export const useSession = defineStore('session', {
  state: () => ({
    ready: false,
    identity: null as IdentityInfo | null,
    orgs: [] as OrgRow[],
    currentOrgId: '',
    items: [] as ItemRow[],
    selectedItemId: '',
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
  },

  actions: {
    async init() {
      try {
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

      this.orgs = await invoke<OrgRow[]>('org_list')
      await this.restoreRemoteOrgs()
      this.orgs = await invoke<OrgRow[]>('org_list')

      if (!this.currentOrgId && this.orgs.length > 0) await this.selectOrg(this.orgs[0].org_id)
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
      await this.stopRealtime()
      clearTokens()
      await invoke('identity_logout')
      this.$reset()
      this.ready = true
    },

    async pullRemoteOrgs() {
      await this.restoreRemoteOrgs()
    },

    async createOrg(name: string) {
      const omk = await invoke<string>('new_omk')
      const created = await api.createOrg(name)
      const row: OrgRow = {
        org_id: created.data.id,
        name: created.data.name,
        role: created.data.role,
        omk,
        key_version: created.data.keyVersion,
        cursor: 0,
        joined_at: new Date().toISOString(),
      }
      await invoke('org_save', { org: row })
      await this.backupOrgKey(row)
      this.orgs = await invoke<OrgRow[]>('org_list')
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
        name: joined.data.name,
        role: joined.data.role,
        omk: invite.omk,
        key_version: invite.key_version,
        cursor: 0,
        joined_at: new Date().toISOString(),
      }
      await invoke('org_save', { org: row })
      await this.backupOrgKey(row)
      this.orgs = await invoke<OrgRow[]>('org_list')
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

    async selectOrg(orgId: string) {
      this.currentOrgId = orgId
      this.selectedItemId = ''
      await this.reloadItems()
      await this.startRealtime()
      this.sync().catch(() => undefined)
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
        rev: 0,
        dirty: true,
        deleted: false,
        updated_at: new Date().toISOString(),
      }
      await invoke('item_save', { item })
      this.items = await invoke<ItemRow[]>('item_list', { orgId: this.currentOrgId })
      this.selectedItemId = item.item_id
    },

    async saveItem(item: ItemRow) {
      await invoke('item_save', { item })
      const index = this.items.findIndex((i) => i.item_id === item.item_id)
      if (index >= 0) this.items[index] = item
    },

    async deleteItem(itemId: string) {
      const item = this.items.find((i) => i.item_id === itemId)
      if (!item) return
      const tombstone: ItemRow = { ...item, deleted: true, dirty: true, updated_at: new Date().toISOString() }
      await invoke('item_save', { item: tombstone })
      this.items = this.items.filter((i) => i.item_id !== itemId)
      this.selectedItemId = this.items[0]?.item_id ?? ''
    },

    async sync() {
      const org = this.currentOrg
      if (!org || this.syncing) return
      this.syncing = true
      this.error = ''
      try {
        const result = await syncOrg(org)
        this.orgs = await invoke<OrgRow[]>('org_list')
        await this.reloadItems()
        this.lastSyncAt = new Date().toLocaleTimeString()
        this.status =
          result.pushed + result.pulled + result.conflicts === 0
            ? '已是最新'
            : `上行 ${result.pushed} · 下行 ${result.pulled}${result.conflicts ? ` · 冲突 ${result.conflicts}` : ''}`
      } catch (error) {
        this.status = ''
        this.error = errorMessage(error)
      } finally {
        this.syncing = false
      }
    },
  },
})
