import { invoke } from '@tauri-apps/api/core'
import { ApiError, api, deviceId } from './api'
import { recordAudit } from './audit'
import { omkChain } from './orgkeys'
import type { ItemRow, OrgRow, RemoteItem } from './types'

export interface SyncResult {
  pushed: number
  pulled: number
  conflicts: number
  denied: number
  /** 拉取到但无法解密的条目数（通常是密钥环/OMK 不匹配） */
  undecrypted: number
}

interface Sealed {
  wrapped_key: string
  nonce: string
  ciphertext: string
}

function isLockedWrap(wrappedKey: string): boolean {
  try {
    const raw = atob(wrappedKey)
    // v2：1 字节版本 + 16 盐 + 60 AEAD = 77 字节
    return raw.length === 77 && raw.charCodeAt(0) === 2
  } catch {
    return false
  }
}

function now(): string {
  return new Date().toISOString()
}

interface Opened {
  payload: string
  scope: 'org' | 'private'
}

/** 依次用组织密钥（含历史版本）、个人密钥尝试解密；都失败说明无权查看。 */
async function openRemote(org: OrgRow, remote: RemoteItem): Promise<Opened | null> {
  for (const scope of ['org', 'private'] as const) {
    const keys = scope === 'org' ? omkChain(org) : [org.omk]
    for (const omk of keys) {
      try {
        const payload = await invoke<string>('open_item', {
          scope,
          omk,
          itemId: remote.itemId,
          itemType: remote.type,
          wrappedKey: remote.wrappedKey,
          nonce: remote.nonce,
          ciphertext: remote.ciphertext,
        })
        return { payload, scope }
      } catch {
        // 换下一种密钥
      }
    }
  }
  return null
}

async function applyRemote(org: OrgRow, remote: RemoteItem): Promise<boolean> {
  const local = await invoke<ItemRow | null>('item_get', { itemId: remote.itemId })

  if (remote.deleted) {
    if (local) {
      await invoke('item_save', {
        item: { ...local, rev: remote.rev, dirty: false, deleted: true, updated_at: remote.updatedAt },
      })
    }
    return true
  }

  // 自己设备的写回不需要覆盖本地（可能已有更新的编辑）
  if (remote.deviceId === deviceId() && local) return true

  const opened = await openRemote(org, remote)
  if (opened === null) {
    // 密码锁定的条目：缓存密文，等用户输入密码
    if (isLockedWrap(remote.wrappedKey)) {
      await invoke('item_adopt_locked', {
        itemId: remote.itemId,
        orgId: org.org_id,
        itemType: remote.type,
        scope: 'org',
        wrappedKey: remote.wrappedKey,
        nonce: remote.nonce,
        ciphertext: remote.ciphertext,
        rev: remote.rev,
        updatedAt: remote.updatedAt,
      })
      return true
    }
    return false
  }

  // 本地有未推送的修改时，先把本地版本存为冲突副本，避免丢数据
  if (local?.dirty && local.rev !== remote.rev) {
    await invoke('item_save', {
      item: {
        ...local,
        item_id: crypto.randomUUID(),
        payload: withConflictTitle(local.payload, '冲突副本', local.item_id),
        rev: 0,
        dirty: true,
        updated_at: now(),
      },
    })
  }

  await invoke('item_save', {
    item: {
      item_id: remote.itemId,
      org_id: org.org_id,
      item_type: remote.type,
      payload: opened.payload,
      scope: opened.scope,
      base_payload: opened.payload,
      rev: remote.rev,
      dirty: false,
      deleted: false,
      updated_at: remote.updatedAt,
    },
  })
  return true
}

function withConflictTitle(payload: string, label: string, originalId?: string): string {
  try {
    const parsed = JSON.parse(payload) as {
      title?: string
      conflictOf?: string
      conflictAt?: string
    }
    parsed.title = `${parsed.title || '未命名'}（${label}）`
    if (originalId) {
      parsed.conflictOf = originalId
      parsed.conflictAt = new Date().toISOString()
    }
    return JSON.stringify(parsed)
  } catch {
    return payload
  }
}

/** 409：保留远端版本，把本地内容另存为冲突副本，等待下次同步推送。 */
async function resolveConflict(org: OrgRow, local: ItemRow): Promise<void> {
  const remote = await api.getItem(org.org_id, local.item_id)
  const opened = await openRemote(org, remote.data)

  if (opened !== null) {
    await invoke('item_save', {
      item: {
        item_id: local.item_id,
        org_id: org.org_id,
        item_type: remote.data.type,
        payload: opened.payload,
        scope: opened.scope,
        base_payload: opened.payload,
        rev: remote.data.rev,
        dirty: false,
        deleted: false,
        updated_at: remote.data.updatedAt,
      },
    })
  }

  if (local.deleted) return

  const copy: ItemRow = {
    item_id: crypto.randomUUID(),
    org_id: org.org_id,
    item_type: local.item_type,
    payload: withConflictTitle(local.payload, '冲突副本', local.item_id),
    scope: local.scope ?? 'org',
    base_payload: '',
    locked: false,
    rev: 0,
    dirty: true,
    deleted: false,
    updated_at: now(),
  }
  await invoke('item_save', { item: copy })
}

export async function syncOrg(org: OrgRow): Promise<SyncResult> {
  let pushed = 0
  let pulled = 0
  let conflicts = 0
  let denied = 0
  let undecrypted = 0

  const dirty = await invoke<ItemRow[]>('item_list_dirty', { orgId: org.org_id })
  for (const item of dirty) {
    // 密码锁定且本次会话未解锁：跳过，等用户解锁
    if (item.locked && !item.payload) continue
    try {
      if (item.deleted) {
        if (item.rev > 0) {
          const res = await api.deleteItem(org.org_id, item.item_id, item.rev)
          await invoke('item_mark_synced', { itemId: item.item_id, rev: res.data.rev, updatedAt: res.data.updatedAt })
        } else {
          await invoke('item_delete', { itemId: item.item_id })
        }
      } else {
        const sealed = await invoke<Sealed>('seal_item_for_sync', {
          itemId: item.item_id,
          itemType: item.item_type,
          scope: item.scope ?? 'org',
          omk: org.omk,
          payload: item.payload,
        })
        const res = await api.putItem(
          org.org_id,
          item.item_id,
          item.rev,
          {
            type: item.item_type,
            deleted: false,
            keyVersion: org.key_version,
            scope: item.scope ?? 'org',
            wrappedKey: sealed.wrapped_key,
            nonce: sealed.nonce,
            ciphertext: sealed.ciphertext,
          },
          crypto.randomUUID(),
        )
        await recordAudit(org, item)
        await invoke('item_mark_synced', { itemId: item.item_id, rev: res.data.rev, updatedAt: res.data.updatedAt })
        pushed += 1
      }
    } catch (error) {
      if (error instanceof ApiError && error.code === 'rotation_in_progress') {
        throw new Error('组织正在轮换密钥，请稍后重试')
      } else if (error instanceof ApiError && error.code === 'key_version_outdated') {
        throw new Error('组织密钥已更新，请重新同步')
      } else if (error instanceof ApiError && error.status === 409) {
        conflicts += 1
        await resolveConflict(org, item)
      } else if (error instanceof ApiError && error.status === 403) {
        // 没有编辑权限：保留本地副本，提示用户，不反复中断同步
        denied += 1
      } else {
        throw error
      }
    }
  }

  let cursor = org.cursor
  for (let page = 0; page < 100; page += 1) {
    const res = await api.changes(org.org_id, cursor)
    for (const remote of res.data.items) {
      const applied = await applyRemote(org, remote)
      if (!applied) undecrypted += 1
      pulled += 1
    }
    if (res.data.nextCursor > cursor) {
      cursor = res.data.nextCursor
      await invoke('cursor_set', { orgId: org.org_id, cursor })
    }
    if (!res.data.hasMore) break
  }

  return { pushed, pulled, conflicts, denied, undecrypted }
}
