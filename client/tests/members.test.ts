import { describe, expect, it } from 'vitest'
import { sortMembers } from '../src/lib/members'

describe('sortMembers', () => {
  it('按创建者 → 管理员 → 成员排序，同角色按昵称拼音', () => {
    const sorted = sortMembers([
      { accountId: 'm2', displayName: '张三', role: 'member' },
      { accountId: 'm1', displayName: '李四', role: 'member' },
      { accountId: 'a1', displayName: '王五', role: 'admin' },
      { accountId: 'o1', displayName: '赵六', role: 'owner' },
    ])
    expect(sorted.map((m) => m.accountId)).toEqual(['o1', 'a1', 'm1', 'm2'])
  })

  it('无昵称成员排在同角色末尾并保持稳定', () => {
    const sorted = sortMembers([
      { accountId: 'b', displayName: null, role: 'member' },
      { accountId: 'a', displayName: null, role: 'member' },
      { accountId: 'c', displayName: '阿狸', role: 'member' },
    ])
    expect(sorted[0].accountId).toBe('c')
    expect(sorted.slice(1).map((m) => m.accountId)).toEqual(['a', 'b'])
  })
})
