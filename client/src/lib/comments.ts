import { invoke } from '@tauri-apps/api/core'
import { api } from './api'
import { b64ToText, utf8ToB64 } from './files'
import { omkChain } from './orgkeys'
import type { CommentRow, ItemScope, OrgRow } from './types'

export interface CommentThreadItem {
  id: string
  authorId: string
  deviceId: string
  createdAt: string
  deleted: boolean
  body: string
}

async function decode(org: OrgRow, itemId: string, scope: ItemScope, ciphertext: string): Promise<string> {
  const candidates = scope === 'org' ? omkChain(org) : [org.omk]
  for (const candidate of [scope, scope === 'org' ? 'private' : 'org'] as const) {
    const keys = candidate === 'org' ? omkChain(org) : candidates
    for (const omk of keys) {
      try {
        const b64 = await invoke<string>('open_comment', {
          scope: candidate,
          omk,
          itemId,
          data: ciphertext,
        })
        return b64ToText(b64)
      } catch {
        // 换一种密钥
      }
    }
  }
  return ''
}

export async function loadComments(
  org: OrgRow,
  itemId: string,
  scope: ItemScope,
): Promise<CommentThreadItem[]> {
  const res = await api.listComments(org.org_id, itemId, 100)
  const out: CommentThreadItem[] = []
  for (const row of res.data as CommentRow[]) {
    const body =
      row.deleted || !row.ciphertext ? '' : await decode(org, itemId, scope, row.ciphertext)
    out.push({
      id: row.id,
      authorId: row.authorId,
      deviceId: row.deviceId,
      createdAt: row.createdAt,
      deleted: row.deleted,
      body,
    })
  }
  return out.reverse()
}

export async function postComment(
  org: OrgRow,
  itemId: string,
  scope: ItemScope,
  body: string,
): Promise<void> {
  const sealed = await invoke<string>('seal_comment', {
    scope,
    omk: org.omk,
    itemId,
    data: utf8ToB64(body),
  })
  await api.postComment(org.org_id, itemId, crypto.randomUUID(), sealed)
}
