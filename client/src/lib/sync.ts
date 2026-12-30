import { invoke } from '@tauri-apps/api/core'
import { ApiError, api, deviceId } from './api'
import { recordAudit } from './audit'
import { threeWayMerge } from './merge'
import { omkChain } from './orgkeys'
import type { AclInfo, ItemRow, OrgDetail, OrgRow, RemoteItem } from './types'

export interface SyncResult {
  pushed: number
  pulled: number
  conflicts: number
  /** 409 后通过三方合并自动解决并重新推送成功的条数 */
  merged: number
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
  // 受限读取条目：使用按成员 X25519 公钥封装的条目密钥
  try {
    const payload = await invoke<string>('open_item_envelopes', {
      itemId: remote.itemId,
      itemType: remote.type,
      wrappedKey: remote.wrappedKey,
      nonce: remote.nonce,
      ciphertext: remote.ciphertext,
    })
    return { payload, scope: 'org' }
  } catch {
    // 不是封装格式或当前账号无权读取
  }
  return null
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

/** 把本地版本另存为新的冲突副本（新 UUID、dirty），等待下次推送。 */
async function createConflictCopy(org: OrgRow, local: ItemRow): Promise<void> {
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

/** 用远端版本覆盖本地原条目并记为干净基线。 */
async function saveRemoteClean(
  org: OrgRow,
  remote: RemoteItem,
  opened: Opened,
): Promise<void> {
  await invoke('item_save', {
    item: {
      item_id: remote.itemId,
      org_id: org.org_id,
      item_type: remote.type,
      payload: opened.payload,
      scope: opened.scope,
      base_payload: opened.payload,
      locked: false,
      rev: remote.rev,
      dirty: false,
      deleted: false,
      updated_at: remote.updatedAt,
    },
  })
}

async function markRemoteDeleted(local: ItemRow, remote: RemoteItem): Promise<void> {
  await invoke('item_save', {
    item: {
      ...local,
      rev: remote.rev,
      dirty: false,
      deleted: true,
      updated_at: remote.updatedAt,
    },
  })
}

/**
 * 同一原条目在本地与远端都发生了改动：用 base/local/remote 做三方合并。
 * - 自动合并成功：保留本地条目并推进到远端 rev，标记 dirty 等待重新推送；
 * - 真冲突：原条目采用远端版本，本地版本另存为冲突副本，交给 ConflictDialog。
 */
async function mergeOrConflict(
  org: OrgRow,
  local: ItemRow,
  remote: RemoteItem,
  opened: Opened,
): Promise<'merged' | 'conflict'> {
  if (local.base_payload) {
    const merged = threeWayMerge(local.item_type, local.base_payload, local.payload, opened.payload)
    if (merged.conflicts.length === 0) {
      await invoke('item_save', {
        item: {
          ...local,
          payload: merged.payload,
          base_payload: opened.payload,
          rev: remote.rev,
          dirty: true,
          deleted: false,
          updated_at: now(),
        },
      })
      return 'merged'
    }
  }

  await saveRemoteClean(org, remote, opened)
  await createConflictCopy(org, local)
  return 'conflict'
}

interface ApplyOutcome {
  applied: boolean
  merged?: boolean
  conflict?: boolean
}

async function applyRemote(org: OrgRow, remote: RemoteItem): Promise<ApplyOutcome> {
  const local = await invoke<ItemRow | null>('item_get', { itemId: remote.itemId })

  // 本地已经推进到更新的 rev（例如刚推送成功，拉取分页里又出现更早的变更），不要回退
  if (local && remote.rev <= local.rev) return { applied: true }

  if (remote.deleted) {
    if (local) {
      // 本地还有未推送的修改/删除之外的编辑：先留一份冲突副本，不能静默丢掉
      if (local.dirty && !local.deleted) {
        await createConflictCopy(org, local)
        await markRemoteDeleted(local, remote)
        return { applied: true, conflict: true }
      }
      await markRemoteDeleted(local, remote)
    }
    return { applied: true }
  }

  // 自己设备的写回不需要覆盖本地（可能已有更新的编辑）
  if (remote.deviceId === deviceId() && local) return { applied: true }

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
      return { applied: true }
    }
    return { applied: false }
  }

  if (local?.dirty) {
    // 本地已经是基于这个远端 rev 的合并结果（或刚推送前暂存），不要把合并结果覆盖掉
    if (local.rev === remote.rev) return { applied: true }
    if (local.deleted) {
      await saveRemoteClean(org, remote, opened)
      return { applied: true, conflict: true }
    }
    const outcome = await mergeOrConflict(org, local, remote, opened)
    return outcome === 'merged'
      ? { applied: true, merged: true }
      : { applied: true, conflict: true }
  }

  await saveRemoteClean(org, remote, opened)
  return { applied: true }
}

type ConflictOutcome = 'merged' | 'conflict'

/** 推送遇到 409：拉取当前远端密文，尝试三方合并并重试；否则生成冲突副本。 */
async function resolveConflict(org: OrgRow, local: ItemRow): Promise<ConflictOutcome> {
  const res = await api.getItem(org.org_id, local.item_id)
  const remote = res.data

  if (remote.deleted) {
    // 远端删除了，本地还有修改：保留本地副本，原条目接受远端删除
    if (!local.deleted) await createConflictCopy(org, local)
    await markRemoteDeleted(local, remote)
    return 'conflict'
  }

  const opened = await openRemote(org, remote)
  if (opened === null) {
    // 无法解密远端内容（例如刚被别人设置密码）：至少保留本地版本，避免反复 409
    if (local.deleted) return 'conflict'
    await createConflictCopy(org, local)
    return 'conflict'
  }

  if (local.deleted) {
    // 本地删除 vs 远端修改：保留远端内容，取消本地删除
    await saveRemoteClean(org, remote, opened)
    return 'conflict'
  }

  return mergeOrConflict(org, local, remote, opened)
}

export async function syncOrg(org: OrgRow): Promise<SyncResult> {
  let pushed = 0
  let pulled = 0
  let conflicts = 0
  let merged = 0
  let denied = 0
  let undecrypted = 0

  let detailCache: OrgDetail | null = null
  async function envelopeRecipients(itemId: string) {
    let acl: AclInfo
    try {
      acl = (await api.getAcl(org.org_id, itemId)).data
    } catch {
      return null // 新条目尚未在服务端建立 ACL：沿用组织 OMK
    }
    if (!acl.rules.length) return null
    if (!detailCache) detailCache = (await api.orgDetail(org.org_id)).data
    const members = detailCache.members
    const everyone = acl.rules.find((r) => r.principalType === 'everyone')
    const canRead = (accountId: string): boolean => {
      const rule = acl.rules.find((r) => r.principalType === 'user' && r.principalId === accountId) ?? everyone
      return rule ? rule.canRead : true
    }
    const allowed = members.filter(
      (m) => m.role === 'owner' || m.role === 'admin' || m.accountId === acl.createdBy || canRead(m.accountId),
    )
    if (allowed.length === members.length) return null
    const recipients = allowed
      .filter((m) => Boolean(m.encPublicKey))
      .map((m) => ({ accountId: m.accountId, encPublicKey: m.encPublicKey as string }))
    if (recipients.length === 0) throw new Error('读取受限条目没有可用的成员加密公钥')
    return recipients
  }

  const dirty = await invoke<ItemRow[]>('item_list_dirty', { orgId: org.org_id })
  for (const queued of dirty) {
    // 密码锁定且本次会话未解锁：跳过，等用户解锁
    if (queued.locked && !queued.payload) continue
    let item = queued

    for (let attempt = 0; attempt < 5; attempt += 1) {
      try {
        if (item.deleted) {
          if (item.rev > 0) {
            const res = await api.deleteItem(org.org_id, item.item_id, item.rev)
            await invoke('item_mark_synced', { itemId: item.item_id, rev: res.data.rev, updatedAt: res.data.updatedAt })
          } else {
            await invoke('item_delete', { itemId: item.item_id })
          }
          pushed += 1
        } else {
          const recipients =
            !item.locked && (item.scope ?? 'org') === 'org'
              ? await envelopeRecipients(item.item_id)
              : null
          const sealed = recipients
            ? await invoke<Sealed>('seal_item_envelopes', {
                itemId: item.item_id,
                itemType: item.item_type,
                payload: item.payload,
                recipients,
              })
            : await invoke<Sealed>('seal_item_for_sync', {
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
        break
      } catch (error) {
        if (error instanceof ApiError && error.code === 'rotation_in_progress') {
          throw new Error('组织正在轮换密钥，请稍后重试')
        } else if (error instanceof ApiError && error.code === 'key_version_outdated') {
          throw new Error('组织密钥已更新，请重新同步')
        } else if (error instanceof ApiError && error.status === 409) {
          const outcome = await resolveConflict(org, item)
          if (outcome === 'merged') {
            merged += 1
            const refreshed = await invoke<ItemRow | null>('item_get', { itemId: item.item_id })
            if (!refreshed || refreshed.deleted) {
              if (refreshed?.deleted) conflicts += 1
              break
            }
            item = refreshed
            continue
          }
          conflicts += 1
          break
        } else if (error instanceof ApiError && error.status === 403) {
          // 没有编辑权限：保留本地副本，提示用户，不反复中断同步
          denied += 1
          break
        } else {
          throw error
        }
      }
    }
  }

  let cursor = org.cursor
  for (let page = 0; page < 100; page += 1) {
    const res = await api.changes(org.org_id, cursor)
    for (const remote of res.data.items) {
      const outcome = await applyRemote(org, remote)
      if (!outcome.applied) undecrypted += 1
      if (outcome.merged) merged += 1
      if (outcome.conflict) conflicts += 1
      pulled += 1
    }
    if (res.data.nextCursor > cursor) {
      cursor = res.data.nextCursor
      await invoke('cursor_set', { orgId: org.org_id, cursor })
    }
    if (!res.data.hasMore) break
  }

  return { pushed, pulled, conflicts, merged, denied, undecrypted }
}
