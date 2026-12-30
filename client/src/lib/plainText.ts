import type { Node as ProseMirrorNode, Slice } from '@milkdown/kit/prose/model'

function leafText(node: ProseMirrorNode): string {
  switch (node.type.name) {
    case 'hardbreak':
      return '\n'
    case 'image':
      return node.attrs.alt || node.attrs.title || ''
    case 'image-block':
      return node.attrs.caption || ''
    case 'yunji-file':
      return node.attrs.label || '附件'
    default:
      return ''
  }
}

/**
 * 把编辑器的 ProseMirror 选区转成纯文本。
 *
 * 直接按文档结构提取文本，而不是通过 Markdown 序列化，这样复制出来的
 * 内容不会带 `##`、`**`、列表符号等标记；文本里原本就存在的 `#` 等字符
 * 也不会被误删。
 */
export function sliceToPlainText(slice: Slice): string {
  return slice.content.textBetween(0, slice.content.size, '\n', leafText)
}
