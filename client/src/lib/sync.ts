import { invoke } from '@tauri-apps/api/core'
import { ApiError, api, deviceId } from './api'
import type { ItemRow, OrgRow, RemoteItem } from './types'

export interface SyncResult {
  pushed: number
  pulled: number
  conflicts: number
}

interface Sealed {
  wrapped_key: string
  nonce: string
  ciphertext: string
}

function now(): string {
  return new Date().toISOString()
}

/** 解密远端条目；返回 null 表示当前密钥无法解开（例如密钥已轮换）。 */
async function openRemote(org: OrgRow, remote: RemoteItem): Promise<string | null> {
  try {
    return await invoke<string>('open_item', {
      omk: org.omk,
      itemId: remote.itemId,
      itemType: remote.type,
      wrappedKey: remote.wrappedKey,
      nonce: remote.nonce,
      ciphertext: remote.ciphertext,
    })
  } catch {
    return null
  }
}

async function applyRemote(org: OrgRow, remote: RemoteItem): Promise<void> {
  const local = await invoke<ItemRow | null>('item_get', { itemId: remote.itemId })

  if (remote.deleted) {
    if (local) {
      await invoke('item_save', {
        item: { ...local, rev: remote.rev, dirty: false, deleted: true, updated_at: remote.updatedAt },
      })
    }
    return
  }

  // 自己设备的写回不需要覆盖本地（可能已有更新的编辑）
  if (remote.deviceId === deviceId() && local) return

  const payload = await openRemote(org, remote)
  if (payload === null) return

  // 本地有未推送的修改时，先把本地版本存为冲突副本，避免丢数据
  if (local?.dirty && local.rev !== remote.rev) {
    await invoke('item_save', {
      item: {
        ...local,
        item_id: crypto.randomUUID(),
        payload: withConflictTitle(local.payload, '冲突副本'),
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
      payload,
      rev: remote.rev,
      dirty: false,
      deleted: false,
      updated_at: remote.updatedAt,
    },
  })
}

function withConflictTitle(payload: string, label: string): string {
  try {
    const parsed = JSON.parse(payload) as { title?: string }
    parsed.title = `${parsed.title || '未命名'}（${label}）`
    return JSON.stringify(parsed)
  } catch {
    return payload
  }
}

/** 409：保留远端版本，把本地内容另存为冲突副本，等待下次同步推送。 */
async function resolveConflict(org: OrgRow, local: ItemRow): Promise<void> {
  const remote = await api.getItem(org.org_id, local.item_id)
  const remotePayload = await openRemote(org, remote.data)

  if (remotePayload !== null) {
    await invoke('item_save', {
      item: {
        item_id: local.item_id,
        org_id: org.org_id,
        item_type: remote.data.type,
        payload: remotePayload,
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
    payload: withConflictTitle(local.payload, '冲突副本'),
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

  const dirty = await invoke<ItemRow[]>('item_list_dirty', { orgId: org.org_id })
  for (const item of dirty) {
    try {
      if (item.deleted) {
        if (item.rev > 0) {
          const res = await api.deleteItem(org.org_id, item.item_id, item.rev)
          await invoke('item_mark_synced', { itemId: item.item_id, rev: res.data.rev, updatedAt: res.data.updatedAt })
        } else {
          await invoke('item_delete', { itemId: item.item_id })
        }
      } else {
        const sealed = await invoke<Sealed>('seal_item', {
          omk: org.omk,
          itemId: item.item_id,
          itemType: item.item_type,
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
            wrappedKey: sealed.wrapped_key,
            nonce: sealed.nonce,
            ciphertext: sealed.ciphertext,
          },
          crypto.randomUUID(),
        )
        await invoke('item_mark_synced', { itemId: item.item_id, rev: res.data.rev, updatedAt: res.data.updatedAt })
        pushed += 1
      }
    } catch (error) {
      if (error instanceof ApiError && error.status === 409) {
        conflicts += 1
        await resolveConflict(org, item)
      } else {
        throw error
      }
    }
  }

  let cursor = org.cursor
  for (let page = 0; page < 100; page += 1) {
    const res = await api.changes(org.org_id, cursor)
    for (const remote of res.data.items) {
      await applyRemote(org, remote)
      pulled += 1
    }
    if (res.data.nextCursor > cursor) {
      cursor = res.data.nextCursor
      await invoke('cursor_set', { orgId: org.org_id, cursor })
    }
    if (!res.data.hasMore) break
  }

  return { pushed, pulled, conflicts }
}
