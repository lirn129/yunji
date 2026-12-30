import { describe, expect, it } from 'vitest'
import { computeDiff } from '../src/lib/audit'

describe('audit computeDiff', () => {
  it('笔记字段差异：标题、正文、标签、置顶', () => {
    const before = JSON.stringify({ title: '旧', body: '正文', tags: ['a'], attachments: [], pinned: false })
    const after = JSON.stringify({ title: '新', body: '正文改', tags: ['a', 'b'], attachments: [], pinned: true })

    const changes = computeDiff('note', before, after)
    const fields = changes.map((c) => c.field)
    expect(fields).toContain('标题')
    expect(fields).toContain('正文')
    expect(fields).toContain('标签')
    expect(fields).toContain('置顶')
  })

  it('待办负责人变更保存为账号 ID 供 UI 解析昵称', () => {
    const before = JSON.stringify({
      title: '清单',
      items: [{ id: '1', text: '任务', done: false, assignee: '' }],
    })
    const after = JSON.stringify({
      title: '清单',
      items: [{ id: '1', text: '任务', done: false, assignee: 'acc-123' }],
    })

    const changes = computeDiff('todo', before, after)
    const reassigned = changes.find((c) => c.field === '负责人')
    expect(reassigned?.assigneeChanges).toEqual([{ item: '任务', before: null, after: 'acc-123' }])
  })

  it('待办完成状态、改期、文本修改可识别', () => {
    const before = JSON.stringify({
      title: '清单',
      items: [{ id: '1', text: '旧文本', done: false, due: '2026-12-29T09:00' }],
    })
    const after = JSON.stringify({
      title: '清单',
      items: [{ id: '1', text: '新文本', done: true, due: '2026-12-30T09:00' }],
    })

    const fields = computeDiff('todo', before, after).map((c) => c.field)
    expect(fields).toContain('完成')
    expect(fields).toContain('改期')
    expect(fields).toContain('修改待办文本')
  })

  it('待办附件增删可识别', () => {
    const before = JSON.stringify({
      title: '清单',
      items: [],
      attachments: [{ id: 'a1', name: '旧图.png', size: 10 }],
    })
    const after = JSON.stringify({
      title: '清单',
      items: [],
      attachments: [{ id: 'a2', name: '新文档.pdf', size: 20 }],
    })
    const change = computeDiff('todo', before, after).find((c) => c.field === '附件')
    expect(change).toBeDefined()
    expect(change?.added).toEqual(['新文档.pdf'])
    expect(change?.removed).toEqual(['旧图.png'])
  })

  it('无变化或不可解析的基线返回空差异', () => {
    const same = JSON.stringify({ title: '同', body: '内容', tags: [], attachments: [] })
    expect(computeDiff('note', same, same)).toEqual([])
    expect(computeDiff('note', 'v1:密文基线', same)).toEqual([])
  })
})
