import { describe, expect, it } from 'vitest'
import {
  attachmentMarkdown,
  attachmentRef,
  kindOfAttachment,
  referencedAttachmentIds,
  removeAttachmentRefs,
  rewriteAttachmentRefs,
} from '../src/lib/attachments'

const id = '11111111-2222-3333-4444-555555555555'

describe('attachments helpers', () => {
  it('根据扩展名/mime 推导类型', () => {
    expect(kindOfAttachment({ name: 'photo.png', mime: 'image/png' })).toBe('image')
    expect(kindOfAttachment({ name: 'photo.svg', mime: 'image/svg+xml' })).toBe('file')
    expect(kindOfAttachment({ name: 'voice.m4a', mime: '' })).toBe('audio')
    expect(kindOfAttachment({ name: 'clip.mp4', mime: 'video/mp4' })).toBe('video')
    expect(kindOfAttachment({ name: 'readme.txt', mime: 'text/plain' })).toBe('text')
    expect(kindOfAttachment({ name: '合同.docx', mime: '' })).toBe('doc')
    expect(kindOfAttachment({ name: '报价.xlsx', mime: '' })).toBe('sheet')
    expect(kindOfAttachment({ name: '演示.pptx', mime: '' })).toBe('slide')
    expect(kindOfAttachment({ name: 'report.pdf', mime: 'application/pdf' })).toBe('pdf')
    expect(kindOfAttachment({ name: 'archive.bin', mime: '' })).toBe('file')
  })

  it('生成并解析正文引用', () => {
    const markdown = attachmentMarkdown({ id, name: '产品图 [终稿].png' })
    expect(markdown).toBe(`![产品图 \\[终稿\\].png](${attachmentRef(id)})`)
    expect(referencedAttachmentIds(`文字\n${markdown}\n![again](${attachmentRef(id)})`)).toEqual(new Set([id]))
  })

  it('删除附件引用时清理图片与链接包装', () => {
    const body = [
      '开头',
      `![图片](${attachmentRef(id)})`,
      `[下载文档](${attachmentRef(id)})`,
      '结尾',
    ].join('\n\n')
    const cleaned = removeAttachmentRefs(body, id)
    expect(cleaned).not.toContain('yunji://file/')
    expect(cleaned).toContain('开头')
    expect(cleaned).toContain('结尾')
    expect(cleaned).toContain('下载文档')
  })

  it('导出时改写为相对路径并转义空格', () => {
    const body = `![图](${attachmentRef(id)})\n[文档](${attachmentRef(id)})`
    const paths = new Map([[id, 'attachments/我的 图.png']])
    const rewritten = rewriteAttachmentRefs(body, paths)
    expect(rewritten).toBe('![图](attachments/我的%20图.png)\n[文档](attachments/我的%20图.png)')
    expect(rewriteAttachmentRefs(body, new Map())).toBe(body)
  })
})
