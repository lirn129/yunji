import { api } from './api'
import type { OrgDetail } from './types'

interface OrgMembersCache {
  at: number
  members: OrgDetail['members']
}

const memberCache = new Map<string, OrgMembersCache>()
const META_TTL = 60_000

export async function loadOrgMembers(orgId: string): Promise<OrgDetail['members']> {
  const cached = memberCache.get(orgId)
  if (cached && Date.now() - cached.at < META_TTL) return cached.members
  const detail = await api.orgDetail(orgId)
  memberCache.set(orgId, { at: Date.now(), members: detail.data.members })
  return detail.data.members
}

export interface ItemMeta {
  updatedAt: string
  author: string
}

/** 读取条目的最后修改人与时间（服务端元数据，失败时回退到本地时间）。 */
export async function loadItemMeta(orgId: string, itemId: string, fallbackAt: string): Promise<ItemMeta> {
  try {
    const [item, members] = await Promise.all([api.getItem(orgId, itemId), loadOrgMembers(orgId)])
    const accountId = item.data.updatedBy ?? ''
    const member = members.find((m) => m.accountId === accountId)
    return {
      updatedAt: item.data.updatedAt ?? fallbackAt,
      author: member?.displayName || (accountId ? `${accountId.slice(0, 6)}…` : ''),
    }
  } catch {
    return { updatedAt: fallbackAt, author: '' }
  }
}

export function formatMetaTime(iso: string): string {
  const date = new Date(iso)
  if (Number.isNaN(date.getTime())) return ''
  const now = new Date()
  const sameDay = date.toDateString() === now.toDateString()
  return sameDay
    ? `今天 ${date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}`
    : `${date.toLocaleDateString()} ${date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}`
}
