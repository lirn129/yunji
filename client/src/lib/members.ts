export interface MemberLike {
  accountId: string
  displayName?: string | null
  role: string
}

const collator = (() => {
  try {
    // ICU 的 zh 排序即拼音顺序；附带 en 兜底英文昵称
    return new Intl.Collator(['zh-Hans-CN', 'zh', 'en'], { sensitivity: 'base', numeric: true })
  } catch {
    return null
  }
})()

export function roleRank(role: string): number {
  if (role === 'owner') return 0
  if (role === 'admin') return 1
  return 2
}

/** 有昵称的按拼音排序，无昵称的排在同角色末尾，再按账号 ID 稳定排序。 */
export function compareNickname(a: MemberLike, b: MemberLike): number {
  const left = (a.displayName ?? '').trim()
  const right = (b.displayName ?? '').trim()

  if (!left && !right) return a.accountId.localeCompare(b.accountId)
  if (!left) return 1
  if (!right) return -1

  return collator ? collator.compare(left, right) : left.localeCompare(right)
}

/** 创建者 → 管理员 → 成员，组内按昵称拼音。 */
export function sortMembers<T extends MemberLike>(members: T[]): T[] {
  return [...members].sort((a, b) => roleRank(a.role) - roleRank(b.role) || compareNickname(a, b))
}
