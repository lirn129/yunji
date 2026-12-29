import { invoke } from '@tauri-apps/api/core'
import { api, serverUrl } from './api'
import { b64ToText } from './files'
import type { AuditChange, AuditRecord, ItemRow, OrgDetail, OrgRow } from './types'
import { omkChain } from './orgkeys'

export interface DecryptedActivity {
  id: string
  kind: 'audit' | 'comment'
  orgId: string
  orgName: string
  itemId: string
  actorId: string
  actorName: string
  createdAt: string
  createdAtMs: number
  /** 一句话摘要（解密后的字段差异或评论正文） */
  summary: string
  changes: AuditChange[]
  mentionsMe: boolean
  /** 动态中有把待办指派给我的变更 */
  assignmentsToMe: boolean
}

const lastSeenKey = () => `yunji-feed-last-seen:${serverUrl()}`

export function feedLastSeen(): number {
  const raw = localStorage.getItem(lastSeenKey())
  const value = Number(raw)
  return Number.isFinite(value) ? value : 0
}

export function markFeedSeen(at = Date.now()) {
  localStorage.setItem(lastSeenKey(), String(at))
}

function summarize(changes: AuditChange[], resolveName: (accountId: string) => string): string {
  if (changes.length === 0) return '更新了一条记录'
  return changes
    .slice(0, 2)
    .map((c) => {
      if (c.assigneeChanges?.length) {
        const text = c.assigneeChanges
          .slice(0, 2)
          .map((item) => {
            const before = item.before ? resolveName(item.before) : '未指派'
            const after = item.after ? resolveName(item.after) : '未指派'
            return `${item.item}（${before} → ${after}）`
          })
          .join('、')
        return `${c.field}：${text}`
      }
      if (c.added?.length) return `${c.field}：+${c.added.slice(0, 2).join('、')}`
      if (c.removed?.length) return `${c.field}：-${c.removed.slice(0, 2).join('、')}`
      return `${c.field}：${c.before || '（空）'} → ${c.after || '（空）'}`
    })
    .join('；')
}

/** 跨组织动态：拉取服务端聚合记录并在本地解密。 */
export async function loadActivity(
  orgs: OrgRow[],
  meName: string,
  take = 50,
  meId = '',
): Promise<DecryptedActivity[]> {
  const res = await api.activity(take)
  const rows = res.data
  if (rows.length === 0) return []

  const orgIds = Array.from(new Set(rows.map((r) => r.orgId)))
  const names = new Map<string, string>()
  const memberNames = new Map<string, string>()

  await Promise.all(
    orgIds.map(async (orgId) => {
      const org = orgs.find((o) => o.org_id === orgId)
      names.set(orgId, org?.name ?? '组织')
      try {
        const detail = await api.orgDetail(orgId)
        for (const member of detail.data.members as OrgDetail['members']) {
          memberNames.set(
            member.accountId,
            member.displayName || `${member.accountId.slice(0, 6)}…`,
          )
        }
      } catch {
        // 已退出组织：保留账号简称
      }
    }),
  )

  const out: DecryptedActivity[] = []
  for (const row of rows) {
    const org = orgs.find((o) => o.org_id === row.orgId)
    if (!org) continue

    let scope: 'org' | 'private' = 'org'
    try {
      const local = await invoke<ItemRow | null>('item_get', { itemId: row.itemId })
      if (local?.scope === 'private') scope = 'private'
    } catch {
      // 本地没有该条目时按组织范围尝试
    }

    let text: string | null = null
    for (const candidate of [scope, scope === 'org' ? 'private' : 'org'] as const) {
      const keys = candidate === 'org' ? omkChain(org) : [org.omk]
      for (const omk of keys) {
        try {
          const command = row.kind === 'comment' ? 'open_comment' : 'open_audit'
          const json = await invoke<string>(command, {
            scope: candidate,
            omk,
            itemId: row.itemId,
            data: row.ciphertext,
          })
          text = b64ToText(json)
          break
        } catch {
          // 换一种密钥
        }
      }
      if (text) break
    }

    let changes: AuditChange[] = []
    let summary = '更新了一条记录（本机无法解密）'
    if (text) {
      if (row.kind === 'comment') {
        summary = text.replace(/\s+/g, ' ').trim().slice(0, 80) || '评论'
        changes = []
      } else {
        try {
          const record = JSON.parse(text) as AuditRecord
          changes = record.changes ?? []
          summary = summarize(changes, (id) => memberNames.get(id) ?? `${id.slice(0, 6)}…`)
        } catch {
          summary = '更新了一条记录'
        }
      }
    }

    const actorName = memberNames.get(row.actorId) ?? `${row.actorId.slice(0, 6)}…`
    out.push({
      id: row.id,
      kind: row.kind,
      orgId: row.orgId,
      orgName: names.get(row.orgId) ?? '组织',
      itemId: row.itemId,
      actorId: row.actorId,
      actorName,
      createdAt: row.createdAt,
      createdAtMs: row.createdAtMs,
      summary,
      changes,
      mentionsMe: Boolean(meName && text?.includes(`@${meName}`)),
      assignmentsToMe: Boolean(
        meId && changes.some((c) => c.assigneeChanges?.some((item) => item.after === meId)),
      ),
    })
  }
  return out
}
