import type { OrgRow } from './types'

/** 组织用过的 OMK 列表（旧→新）。历史记录用于解开旧版本密文与审计。 */
export function omkHistory(org: OrgRow): string[] {
  try {
    const parsed = JSON.parse(org.omk_history || '[]') as unknown
    if (Array.isArray(parsed)) return parsed.filter((v): v is string => typeof v === 'string' && v.length > 0)
  } catch {
    // 历史格式损坏时忽略
  }
  return []
}

/** 可尝试的组织密钥（新→旧）。 */
export function omkChain(org: OrgRow): string[] {
  const all = [...omkHistory(org), org.omk].filter(Boolean)
  return Array.from(new Set(all)).reverse()
}

/** 用新密钥轮换后应保存的历史（旧→新，不含当前）。 */
export function nextOmkHistory(org: OrgRow): string[] {
  return Array.from(new Set([...omkHistory(org), org.omk].filter(Boolean)))
}
