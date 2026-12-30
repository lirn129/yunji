import { describe, expect, it } from 'vitest'
import { threeWayMerge } from '../src/lib/merge'

const note = (extra: Record<string, unknown> = {}) => ({
  title: '标题',
  body: '第一行\n第二行\n第三行\n第四行\n第五行',
  tags: ['旧标签'],
  attachments: [],
  pinned: false,
  ...extra,
})

describe('threeWayMerge', () => {
  it('合并笔记不同字段：标题与正文改动互不覆盖', () => {
    const base = JSON.stringify(note())
    const local = JSON.stringify(note({ body: '第一行（本地改）\n第二行\n第三行\n第四行\n第五行' }))
    const remote = JSON.stringify(note({ title: '远端标题' }))

    const result = threeWayMerge('note', base, local, remote)
    expect(result.conflicts).toHaveLength(0)
    const merged = JSON.parse(result.payload)
    expect(merged.title).toBe('远端标题')
    expect(merged.body).toContain('第一行（本地改）')
  })

  it('正文不同段落行级合并', () => {
    const base = JSON.stringify(note())
    const local = JSON.stringify(note({ body: '第一行（本地改）\n第二行\n第三行\n第四行\n第五行' }))
    const remote = JSON.stringify(note({ body: '第一行\n第二行\n第三行\n第四行\n第五行（远端改）' }))

    const result = threeWayMerge('note', base, local, remote)
    expect(result.conflicts).toHaveLength(0)
    const merged = JSON.parse(result.payload)
    expect(merged.body).toContain('第一行（本地改）')
    expect(merged.body).toContain('第五行（远端改）')
  })

  it('同一字段两边改成不同内容时判定冲突并保留本地内容', () => {
    const base = JSON.stringify(note())
    const local = JSON.stringify(note({ title: '本地标题' }))
    const remote = JSON.stringify(note({ title: '远端标题' }))

    const result = threeWayMerge('note', base, local, remote)
    expect(result.conflicts).toHaveLength(1)
    expect(result.conflicts[0].path).toBe('title')
    expect(JSON.parse(result.payload).title).toBe('本地标题')
  })

  it('标签按集合合并', () => {
    const base = JSON.stringify(note({ tags: ['a'] }))
    const local = JSON.stringify(note({ tags: ['a', 'b'] }))
    const remote = JSON.stringify(note({ tags: ['a', 'c'] }))

    const result = threeWayMerge('note', base, local, remote)
    expect(result.conflicts).toHaveLength(0)
    expect(JSON.parse(result.payload).tags.sort()).toEqual(['a', 'b', 'c'])
  })

  it('待办按 id 合并，不同条目的改动互不影响', () => {
    const base = JSON.stringify({
      title: '清单',
      items: [
        { id: '1', text: '买牛奶', done: false },
        { id: '2', text: '倒垃圾', done: false },
      ],
    })
    const local = JSON.stringify({
      title: '清单',
      items: [
        { id: '1', text: '买牛奶', done: true },
        { id: '2', text: '倒垃圾', done: false },
      ],
    })
    const remote = JSON.stringify({
      title: '清单',
      items: [
        { id: '1', text: '买牛奶', done: false },
        { id: '2', text: '倒垃圾', done: false, assignee: 'member-a' },
      ],
    })

    const result = threeWayMerge('todo', base, local, remote)
    expect(result.conflicts).toHaveLength(0)
    const merged = JSON.parse(result.payload)
    expect(merged.items[0].done).toBe(true)
    expect(merged.items[1].assignee).toBe('member-a')
  })

  it('同一待办项不同字段（完成状态 + 负责人）可同时合并', () => {
    const base = JSON.stringify({ title: '清单', items: [{ id: '1', text: '任务', done: false, assignee: '' }] })
    const local = JSON.stringify({ title: '清单', items: [{ id: '1', text: '任务', done: true, assignee: '' }] })
    const remote = JSON.stringify({ title: '清单', items: [{ id: '1', text: '任务', done: false, assignee: 'member-a' }] })

    const result = threeWayMerge('todo', base, local, remote)
    expect(result.conflicts).toHaveLength(0)
    const merged = JSON.parse(result.payload)
    expect(merged.items[0].done).toBe(true)
    expect(merged.items[0].assignee).toBe('member-a')
  })

  it('两边把同一待办指派给不同负责人时判定冲突', () => {
    const base = JSON.stringify({ title: '清单', items: [{ id: '1', text: '任务', done: false, assignee: '' }] })
    const local = JSON.stringify({ title: '清单', items: [{ id: '1', text: '任务', done: false, assignee: 'member-a' }] })
    const remote = JSON.stringify({ title: '清单', items: [{ id: '1', text: '任务', done: false, assignee: 'member-b' }] })

    const result = threeWayMerge('todo', base, local, remote)
    expect(result.conflicts.length).toBeGreaterThan(0)
    expect(result.conflicts.some((c) => c.label === '负责人')).toBe(true)
  })

  it('待办附件列表按 id 合并新增项', () => {
    const base = JSON.stringify({ title: '清单', items: [], attachments: [] })
    const local = JSON.stringify({ title: '清单', items: [], attachments: [{ id: 'a1', name: '图.png', size: 10 }] })
    const remote = JSON.stringify({
      title: '清单',
      items: [],
      attachments: [
        { id: 'a1', name: '图.png', size: 10 },
        { id: 'a2', name: '文档.pdf', size: 20 },
      ],
    })

    const result = threeWayMerge('todo', base, local, remote)
    expect(result.conflicts).toHaveLength(0)
    const merged = JSON.parse(result.payload)
    expect(merged.attachments.map((a: { id: string }) => a.id)).toEqual(['a1', 'a2'])
  })

  it('缺少基线时安全返回冲突', () => {
    const local = JSON.stringify(note({ title: '本地' }))
    const remote = JSON.stringify(note({ title: '远端' }))
    const result = threeWayMerge('note', '', local, remote)
    expect(result.conflicts.length).toBeGreaterThan(0)
    expect(result.payload).toBe(local)
  })
})
