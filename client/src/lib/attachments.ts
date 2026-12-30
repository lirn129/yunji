import type { Attachment, AttachmentKind } from './types'

export const ATTACHMENT_REF_PREFIX = 'yunji://file/'
export const MAX_ATTACHMENT_BYTES = 100 * 1024 * 1024

const REF_PATTERN = /yunji:\/\/file\/([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/g

export function attachmentRef(id: string): string {
  return `${ATTACHMENT_REF_PREFIX}${id}`
}

export function parseAttachmentRef(url: string): string | null {
  if (!url.startsWith(ATTACHMENT_REF_PREFIX)) return null
  const id = url.slice(ATTACHMENT_REF_PREFIX.length).split(/[?#]/)[0]?.trim() ?? ''
  return /^[0-9a-fA-F-]{36}$/.test(id) ? id : null
}

function extOf(name: string): string {
  const dot = name.lastIndexOf('.')
  return dot > 0 ? name.slice(dot + 1).toLowerCase() : ''
}

export function kindOfAttachment(att: Pick<Attachment, 'name' | 'mime'>): AttachmentKind {
  const mime = (att.mime ?? '').toLowerCase()
  const ext = extOf(att.name ?? '')
  if (mime.startsWith('image/') && mime !== 'image/svg+xml') return 'image'
  if (['png', 'jpg', 'jpeg', 'gif', 'webp', 'bmp', 'avif', 'heic', 'heif'].includes(ext)) return 'image'
  if (mime.startsWith('audio/')) return 'audio'
  if (['mp3', 'm4a', 'wav', 'ogg', 'oga', 'flac', 'aac', 'opus'].includes(ext)) return 'audio'
  if (mime.startsWith('video/')) return 'video'
  if (['mp4', 'm4v', 'mov', 'webm', 'mkv', 'avi'].includes(ext)) return 'video'
  if (mime === 'application/pdf' || ext === 'pdf') return 'pdf'
  if (mime.startsWith('text/') || ['txt', 'md', 'markdown', 'json', 'csv', 'log', 'xml', 'yaml', 'yml', 'ini', 'conf', 'toml'].includes(ext)) return 'text'
  if (['doc', 'docx', 'odt', 'rtf'].includes(ext)) return 'doc'
  if (['xls', 'xlsx', 'ods'].includes(ext)) return 'sheet'
  if (['ppt', 'pptx', 'odp'].includes(ext)) return 'slide'
  return 'file'
}

/** 生成插入正文的 Markdown：统一用图片语法承载 yunji:// 引用，由编辑器解析为文件块。 */
export function attachmentMarkdown(att: Pick<Attachment, 'id' | 'name'>): string {
  const label = (att.name || '附件')
    .replace(/[\r\n]+/g, ' ')
    .replace(/([\\\[\]])/g, '\\$1')
    .trim()
    .slice(0, 120) || '附件'
  return `![${label}](${attachmentRef(att.id)})`
}

export function referencedAttachmentIds(body: string): Set<string> {
  const ids = new Set<string>()
  for (const match of body.matchAll(REF_PATTERN)) ids.add(match[1])
  return ids
}

export function hasAttachmentRef(body: string, id: string): boolean {
  return referencedAttachmentIds(body).has(id)
}

/** 删除附件时同时移除正文中的图片/链接引用，避免留下失效占位。 */
export function removeAttachmentRefs(body: string, id: string): string {
  const escaped = id.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
  return body
    .replace(new RegExp(`!\\[[^\\]]*\\]\\(yunji://file/${escaped}(?:\\s+"[^"]*")?\\)`, 'g'), '')
    .replace(new RegExp(`\\[([^\\]]*)\\]\\(yunji://file/${escaped}(?:\\s+"[^"]*")?\\)`, 'g'), '$1')
    .replace(new RegExp(`yunji://file/${escaped}`, 'g'), '')
    .replace(/[ \t]+\n/g, '\n')
    .replace(/\n{3,}/g, '\n\n')
    .trim()
}

/** 导出 Markdown 时把引用改写成相对路径（保留可读中文，只转义空格与括号）。 */
export function rewriteAttachmentRefs(body: string, paths: Map<string, string>): string {
  return body.replace(REF_PATTERN, (whole, id: string) => {
    const path = paths.get(id)
    if (!path) return whole
    return path.replace(/ /g, '%20').replace(/\(/g, '%28').replace(/\)/g, '%29')
  })
}

export function humanSize(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes < 0) return '0 B'
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
  return `${(bytes / 1024 / 1024).toFixed(2)} MB`
}
