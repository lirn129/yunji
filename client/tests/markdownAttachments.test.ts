import { describe, expect, it } from 'vitest'
import { transformYunjiFiles, type MdNode } from '../src/lib/markdownAttachments'

const id = '11111111-2222-3333-4444-555555555555'
const url = `yunji://file/${id}`

describe('markdown attachment syntax transform', () => {
  it('段落中的单个图片引用转为文件块节点', () => {
    const tree: MdNode = {
      type: 'root',
      children: [
        {
          type: 'paragraph',
          children: [{ type: 'image', url, alt: '产品图.png' }],
        },
      ],
    }
    transformYunjiFiles(tree)
    expect(tree.children?.[0]).toEqual({ type: 'yunji-file', id, label: '产品图.png' })
  })

  it('Crepe image-block 节点中的引用也转为文件块', () => {
    const tree: MdNode = {
      type: 'root',
      children: [{ type: 'image-block', url, alt: '截图.png' }],
    }
    transformYunjiFiles(tree)
    expect(tree.children?.[0]).toEqual({ type: 'yunji-file', id, label: '截图.png' })
  })

  it('段落中的单个文件链接转为文件块并保留链接文字', () => {
    const tree: MdNode = {
      type: 'root',
      children: [
        {
          type: 'paragraph',
          children: [
            {
              type: 'link',
              url,
              children: [{ type: 'text', value: '合同.docx' }],
            },
          ],
        },
      ],
    }
    transformYunjiFiles(tree)
    expect(tree.children?.[0]).toEqual({ type: 'yunji-file', id, label: '合同.docx' })
  })

  it('普通外链图片与普通段落保持不变', () => {
    const tree: MdNode = {
      type: 'root',
      children: [
        { type: 'paragraph', children: [{ type: 'image', url: 'https://example.com/a.png', alt: 'a' }] },
        { type: 'paragraph', children: [{ type: 'text', value: '正文' }] },
        {
          type: 'paragraph',
          children: [
            { type: 'text', value: '前文 ' },
            { type: 'link', url, children: [{ type: 'text', value: '附件' }] },
          ],
        },
      ],
    }
    transformYunjiFiles(tree)
    expect(tree.children?.[0].children?.[0].type).toBe('image')
    expect(tree.children?.[2].type).toBe('paragraph')
    expect(tree.children?.[2].children?.[1].type).toBe('link')
  })

  it('递归处理嵌套列表中的引用', () => {
    const tree: MdNode = {
      type: 'root',
      children: [
        {
          type: 'list',
          children: [
            {
              type: 'listItem',
              children: [{ type: 'paragraph', children: [{ type: 'image', url, alt: '音频.mp3' }] }],
            },
          ],
        },
      ],
    }
    transformYunjiFiles(tree)
    expect(tree.children?.[0].children?.[0].children?.[0]).toEqual({
      type: 'yunji-file',
      id,
      label: '音频.mp3',
    })
  })
})
