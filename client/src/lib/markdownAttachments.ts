import { parseAttachmentRef } from './attachments'

export interface MdNode {
  type: string
  url?: string
  alt?: string
  title?: string
  value?: string
  children?: MdNode[]
  id?: string
  label?: string
}

function labelFromChildren(children?: MdNode[]): string {
  return (children ?? [])
    .map((child) => child.value ?? labelFromChildren(child.children))
    .join('')
    .replace(/\s+/g, ' ')
    .trim()
}

function yunjiFileNode(url: string | undefined, label: string): MdNode | null {
  if (!url) return null
  const id = parseAttachmentRef(url)
  if (!id) return null
  return { type: 'yunji-file', id, label: label.trim() || '附件' }
}

/** 把 Markdown 中指向 yunji://file 的图片/链接转成可交互的文件块节点。 */
export function asYunjiFile(node: MdNode): MdNode | null {
  if (node.type === 'image-block') {
    return yunjiFileNode(node.url, node.alt || '附件')
  }
  if (node.type === 'paragraph' && node.children?.length === 1) {
    const child = node.children[0]
    if (child.type === 'image') return yunjiFileNode(child.url, child.alt || '附件')
    if (child.type === 'link') return yunjiFileNode(child.url, labelFromChildren(child.children))
  }
  return null
}

export function transformYunjiFiles(tree: MdNode): void {
  if (!Array.isArray(tree.children)) return
  for (let index = 0; index < tree.children.length; index += 1) {
    const child = tree.children[index]
    transformYunjiFiles(child)
    const replacement = asYunjiFile(child)
    if (replacement) tree.children[index] = replacement
  }
}
