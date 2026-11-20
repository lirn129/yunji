import { invoke } from '@tauri-apps/api/core'
import { open, save } from '@tauri-apps/plugin-dialog'
import { api, downloadBlob, uploadBlob } from './api'
import { b64ToText, mimeFromName, safeFileName, utf8ToB64 } from './files'
import type { Attachment, ItemRow, NotePayload, OrgRow, TodoPayload } from './types'

interface BundleFile {
  path: string
  data: string
}

export interface ExportResult {
  files: number
  target: string
}

interface ArchiveItem extends Omit<ItemRow, 'payload'> {
  payload: NotePayload | TodoPayload
}

interface ArchiveAttachment extends Attachment {
  data: string
}

export interface KnotArchive {
  format: string
  org: { name: string; keyVersion: number }
  exportedAt: string
  items: ArchiveItem[]
  attachments: ArchiveAttachment[]
}

function dateStamp(): string {
  const d = new Date()
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${d.getFullYear()}${pad(d.getMonth() + 1)}${pad(d.getDate())}-${pad(d.getHours())}${pad(d.getMinutes())}`
}

function noteMarkdown(payload: NotePayload, meta: ItemRow): string {
  const lines = [`# ${payload.title || '未命名笔记'}`, '']
  if (payload.tags?.length) lines.push(payload.tags.map((t) => `\`#${t}\``).join(' ') + '', '')
  lines.push(payload.body || '（空白笔记）', '')
  if (payload.attachments?.length) {
    lines.push('## 附件', '')
    for (const att of payload.attachments) {
      lines.push(`- ${att.name}（${att.size} B）`)
    }
    lines.push('')
  }
  lines.push('---', `导出时间：${new Date().toISOString()}，条目：${meta.item_id}`)
  return lines.join('\n')
}

function todoMarkdown(payload: TodoPayload, meta: ItemRow): string {
  const lines = [`# ${payload.title || '未命名待办'}`, '']
  for (const entry of payload.items ?? []) {
    const box = entry.done ? '[x]' : '[ ]'
    const due = entry.due ? `  ⏰ ${entry.due.replace('T', ' ')}` : ''
    const repeat = entry.repeat && entry.repeat !== 'none' ? `  🔁 ${entry.repeat}` : ''
    lines.push(`- ${box} ${entry.text}${due}${repeat}`)
  }
  lines.push('', '---', `导出时间：${new Date().toISOString()}，条目：${meta.item_id}`)
  return lines.join('\n')
}

/** 明文导出为 Markdown 目录（含解密后的附件）。 */
export async function exportPlaintext(org: OrgRow): Promise<ExportResult | null> {
  const picked = await open({ directory: true, title: '选择导出目录（将写入明文）' })
  const dir = Array.isArray(picked) ? picked[0] : picked
  if (!dir) return null

  const items = await invoke<ItemRow[]>('item_list', { orgId: org.org_id })
  const files: BundleFile[] = []
  const used = new Set<string>()

  const uniquePath = (path: string): string => {
    if (!used.has(path)) {
      used.add(path)
      return path
    }
    const dot = path.lastIndexOf('.')
    const stem = dot > 0 ? path.slice(0, dot) : path
    const ext = dot > 0 ? path.slice(dot) : ''
    let index = 2
    while (used.has(`${stem}-${index}${ext}`)) index += 1
    const finalPath = `${stem}-${index}${ext}`
    used.add(finalPath)
    return finalPath
  }

  for (const item of items) {
    const payload = JSON.parse(item.payload) as NotePayload & TodoPayload
    const title = safeFileName(payload.title || (item.item_type === 'note' ? '未命名笔记' : '未命名待办'))
    const folder = item.item_type === 'note' ? 'notes' : 'todos'
    const markdown =
      item.item_type === 'note' ? noteMarkdown(payload as NotePayload, item) : todoMarkdown(payload as TodoPayload, item)
    files.push({ path: uniquePath(`${folder}/${title}.md`), data: utf8ToB64(markdown) })

    for (const attachment of (payload as NotePayload).attachments ?? []) {
      const sealed = await downloadBlob(org.org_id, attachment.id)
      const plain = await invoke<string>('open_blob', { omk: org.omk, blobId: attachment.id, data: sealed })
      files.push({ path: uniquePath(`attachments/${safeFileName(attachment.name, attachment.id)}`), data: plain })
    }
  }

  files.push({
    path: 'manifest.json',
    data: utf8ToB64(
      JSON.stringify(
        {
          format: 'knot-markdown-v1',
          org: org.name,
          orgId: org.org_id,
          exportedAt: new Date().toISOString(),
          itemCount: items.length,
        },
        null,
        2,
      ),
    ),
  })

  const count = await invoke<number>('write_bundle', { dir, files })
  return { files: count, target: String(dir) }
}

async function collectArchive(org: OrgRow): Promise<KnotArchive> {
  const items = await invoke<ItemRow[]>('item_list', { orgId: org.org_id })
  const attachments: ArchiveAttachment[] = []
  const seen = new Set<string>()

  for (const item of items) {
    const payload = JSON.parse(item.payload) as NotePayload
    for (const attachment of payload.attachments ?? []) {
      if (seen.has(attachment.id)) continue
      seen.add(attachment.id)
      const sealed = await downloadBlob(org.org_id, attachment.id)
      const plain = await invoke<string>('open_blob', { omk: org.omk, blobId: attachment.id, data: sealed })
      attachments.push({
        ...attachment,
        mime: attachment.mime ?? mimeFromName(attachment.name),
        data: plain,
      })
    }
  }

  return {
    format: 'knot-archive-v1',
    org: { name: org.name, keyVersion: org.key_version },
    exportedAt: new Date().toISOString(),
    items: items.map((item) => ({ ...item, payload: JSON.parse(item.payload) as NotePayload })),
    attachments,
  }
}

/** 加密归档：只有同一身份串能打开。 */
export async function exportArchive(org: OrgRow): Promise<ExportResult | null> {
  const archive = await collectArchive(org)
  const sealed = await invoke<string>('archive_seal', {
    orgId: org.org_id,
    data: utf8ToB64(JSON.stringify(archive)),
  })

  const target = await save({
    title: '保存加密归档',
    defaultPath: `${safeFileName(org.name)}-${dateStamp()}.knotbak`,
    filters: [{ name: 'Knot Archive', extensions: ['knotbak'] }],
  })
  if (!target) return null

  const wrapper = `KNOTBAK1\n${JSON.stringify({ orgId: org.org_id, sealed })}\n`
  await invoke('save_file', { path: target, data: utf8ToB64(wrapper) })
  return { files: archive.items.length + archive.attachments.length, target: String(target) }
}

/** 读取并解密归档文件（不落盘）。 */
export async function readArchiveFile(): Promise<{ archive: KnotArchive; orgId: string } | null> {
  const picked = await open({
    multiple: false,
    title: '选择 .knotbak 归档',
    filters: [{ name: 'Knot Archive', extensions: ['knotbak'] }],
  })
  const path = Array.isArray(picked) ? picked[0] : picked
  if (!path) return null

  const file = await invoke<{ name: string; size: number; data: string }>('read_file', { path })
  const text = b64ToText(file.data)
  const newline = text.indexOf('\n')
  if (newline < 0 || text.slice(0, newline).trim() !== 'KNOTBAK1') {
    throw new Error('不是有效的 Knot 归档文件')
  }
  const headerLine = text.slice(newline + 1).split('\n')[0]
  const header = JSON.parse(headerLine) as { orgId: string; sealed: string }
  const json = await invoke<string>('archive_open', { orgId: header.orgId, data: header.sealed })
  const archive = JSON.parse(b64ToText(json)) as KnotArchive
  if (archive.format !== 'knot-archive-v1') throw new Error('归档版本不支持')
  return { archive, orgId: header.orgId }
}

export async function restoreArchive(archive: KnotArchive): Promise<string> {
  const created = await api.createOrg(`${archive.org.name}（导入）`.slice(0, 60))
  const omk = await invoke<string>('new_omk')
  const org: OrgRow = {
    org_id: created.data.id,
    name: created.data.name,
    role: created.data.role,
    omk,
    key_version: created.data.keyVersion,
    cursor: 0,
    joined_at: new Date().toISOString(),
  }
  await invoke('org_save', { org })

  // 附件用新组织密钥重新封装后上传，ID 保持不变
  for (const attachment of archive.attachments) {
    const sealed = await invoke<string>('seal_blob', {
      omk,
      blobId: attachment.id,
      data: attachment.data,
    })
    await uploadBlob(org.org_id, attachment.id, sealed)
  }

  for (const item of archive.items) {
    // 重新生成条目 ID：同一归档可以重复导入，不会覆盖已有数据
    await invoke('item_save', {
      item: {
        item_id: crypto.randomUUID(),
        org_id: org.org_id,
        item_type: item.item_type,
        payload: JSON.stringify(item.payload),
        scope: item.scope === 'private' ? 'private' : 'org',
        rev: 0,
        dirty: true,
        deleted: false,
        updated_at: new Date().toISOString(),
      },
    })
  }

  return org.org_id
}
