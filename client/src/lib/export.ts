import { invoke } from '@tauri-apps/api/core'
import { open, save } from '@tauri-apps/plugin-dialog'
import { api, downloadBlob, serverUrl, uploadBlob } from './api'
import { openAttachment } from './blobCrypto'
import { rewriteAttachmentRefs } from './attachments'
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

interface ArchiveSealed {
  wrappedKey: string
  nonce: string
  ciphertext: string
}

interface ArchiveItem extends Omit<ItemRow, 'payload'> {
  payload?: NotePayload | TodoPayload
  /** 密码锁定条目：直接搬运密文，恢复后仍需原条目密码 */
  sealed?: ArchiveSealed
}

interface ArchiveAttachment extends Attachment {
  data: string
}

export interface YunjiArchive {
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
  if (payload.attachments?.length) {
    lines.push('', '## 附件', '')
    for (const att of payload.attachments) lines.push(`- ${att.name}（${att.size} B）`)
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

    // 正文里的 yunji://file/<id> 引用导出为相对路径，Markdown 可直接打开附件
    const attachmentPaths = new Map<string, string>()
    for (const attachment of payload.attachments ?? []) {
      const sealed = await downloadBlob(org.org_id, attachment.id)
      const plain = await openAttachment(org, item.scope ?? 'org', attachment.id, sealed, attachment.format)
      const relative = uniquePath(`attachments/${safeFileName(attachment.name, attachment.id)}`)
      attachmentPaths.set(attachment.id, relative)
      files.push({ path: relative, data: plain })
    }

    if (item.item_type === 'note' && 'body' in payload && typeof payload.body === 'string') {
      payload.body = rewriteAttachmentRefs(payload.body, attachmentPaths)
    }
    const markdown =
      item.item_type === 'note' ? noteMarkdown(payload as NotePayload, item) : todoMarkdown(payload as TodoPayload, item)
    files.push({ path: uniquePath(`${folder}/${title}.md`), data: utf8ToB64(markdown) })
  }

  files.push({
    path: 'manifest.json',
    data: utf8ToB64(
      JSON.stringify(
        {
          format: 'yunji-markdown-v1',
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

interface CollectedArchive {
  archive: YunjiArchive
  skipped: number
  locked: number
}

async function collectArchive(org: OrgRow): Promise<CollectedArchive> {
  const items = await invoke<ItemRow[]>('item_list', { orgId: org.org_id })
  const attachments: ArchiveAttachment[] = []
  const seen = new Set<string>()
  const collected: ArchiveItem[] = []
  let skipped = 0
  let locked = 0

  for (const item of items) {
    if (item.locked) {
      // 密码锁定：从服务端取密文原样搬运，无需解锁
      try {
        const record = await api.getItem(org.org_id, item.item_id)
        collected.push({
          item_id: item.item_id,
          org_id: item.org_id,
          item_type: item.item_type,
          scope: item.scope,
          base_payload: '',
          locked: true,
          rev: item.rev,
          dirty: item.dirty,
          deleted: item.deleted,
          updated_at: item.updated_at,
          sealed: {
            wrappedKey: record.data.wrappedKey,
            nonce: record.data.nonce,
            ciphertext: record.data.ciphertext,
          },
        })
        locked += 1
      } catch {
        skipped += 1
      }
      continue
    }

    if (!item.payload) {
      skipped += 1
      continue
    }

    let payload: NotePayload
    try {
      payload = JSON.parse(item.payload) as NotePayload
    } catch {
      skipped += 1
      continue
    }
    collected.push({ ...item, payload })

    for (const attachment of payload.attachments ?? []) {
      if (seen.has(attachment.id)) continue
      seen.add(attachment.id)
      const sealed = await downloadBlob(org.org_id, attachment.id)
      const plain = await openAttachment(org, item.scope ?? 'org', attachment.id, sealed, attachment.format)
      attachments.push({
        ...attachment,
        mime: attachment.mime ?? mimeFromName(attachment.name),
        data: plain,
      })
    }
  }

  return {
    archive: {
      format: 'yunji-archive-v1',
      org: { name: org.name, keyVersion: org.key_version },
      exportedAt: new Date().toISOString(),
      items: collected,
      attachments,
    },
    skipped,
    locked,
  }
}

/** 加密归档：只有同一身份串能打开。 */
export async function exportArchive(org: OrgRow): Promise<ExportResult | null> {
  const { archive } = await collectArchive(org)
  const sealed = await invoke<string>('archive_seal', {
    orgId: org.org_id,
    data: utf8ToB64(JSON.stringify(archive)),
  })

  const target = await save({
    title: '保存加密归档',
    defaultPath: `${safeFileName(org.name)}-${dateStamp()}.yunjibak`,
    filters: [{ name: '云记归档', extensions: ['yunjibak'] }],
  })
  if (!target) return null

  const wrapper = `YUNJIBAK1\n${JSON.stringify({ orgId: org.org_id, sealed })}\n`
  await invoke('save_file', { path: target, data: utf8ToB64(wrapper) })
  return { files: archive.items.length + archive.attachments.length, target: String(target) }
}

/** 读取并解密归档文件（不落盘）。 */
export async function readArchiveFile(): Promise<{ archive: YunjiArchive; orgId: string } | null> {
  const picked = await open({
    multiple: false,
    title: '选择 .yunjibak 归档',
    filters: [{ name: '云记归档', extensions: ['yunjibak'] }],
  })
  const path = Array.isArray(picked) ? picked[0] : picked
  if (!path) return null

  const file = await invoke<{ name: string; size: number; data: string }>('read_file', { path })
  const text = b64ToText(file.data)
  const newline = text.indexOf('\n')
  if (newline < 0 || text.slice(0, newline).trim() !== 'YUNJIBAK1') {
    throw new Error('不是有效的云记归档文件')
  }
  const headerLine = text.slice(newline + 1).split('\n')[0]
  const header = JSON.parse(headerLine) as { orgId: string; sealed: string }
  const json = await invoke<string>('archive_open', { orgId: header.orgId, data: header.sealed })
  const archive = JSON.parse(b64ToText(json)) as YunjiArchive
  if (archive.format !== 'yunji-archive-v1') throw new Error('归档版本不支持')
  return { archive, orgId: header.orgId }
}

export async function restoreArchive(archive: YunjiArchive): Promise<string> {
  const created = await api.createOrg(`${archive.org.name}（导入）`.slice(0, 60))
  const omk = await invoke<string>('new_omk')
  const org: OrgRow = {
    org_id: created.data.id,
    server: serverUrl(),
    name: created.data.name,
    role: created.data.role,
    omk,
    omk_history: '[]',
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
    if (item.sealed) {
      // 密码锁定条目：原样写入密文，保留原条目密码
      const res = await api.putItem(
        org.org_id,
        item.item_id,
        0,
        {
          type: item.item_type,
          deleted: false,
          keyVersion: 1,
          scope: item.scope,
          wrappedKey: item.sealed.wrappedKey,
          nonce: item.sealed.nonce,
          ciphertext: item.sealed.ciphertext,
        },
        crypto.randomUUID(),
      )
      await invoke('item_adopt_locked', {
        itemId: item.item_id,
        orgId: org.org_id,
        itemType: item.item_type,
        scope: item.scope,
        wrappedKey: item.sealed.wrappedKey,
        nonce: item.sealed.nonce,
        ciphertext: item.sealed.ciphertext,
        rev: res.data.rev,
        updatedAt: res.data.updatedAt,
      })
      continue
    }

    // 重新生成条目 ID：同一归档可以重复导入，不会覆盖已有数据
    await invoke('item_save', {
      item: {
        item_id: crypto.randomUUID(),
        org_id: org.org_id,
        item_type: item.item_type,
        payload: JSON.stringify(item.payload ?? {}),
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


/**
 * 可移植备份：用独立密码加密，任何账号拿到文件+密码都能恢复。
 * 文件格式：YUNJIORG1\n + base64(密码加密的 JSON)
 */
export async function exportPortableBackup(
  org: OrgRow,
  password: string,
): Promise<{ target: string; items: number; skipped: number; locked: number } | null> {
  const { archive, skipped, locked } = await collectArchive(org)
  const sealed = await invoke<string>('backup_seal', {
    password,
    data: utf8ToB64(JSON.stringify(archive)),
  })

  const target = await save({
    title: '保存组织备份',
    defaultPath: `${safeFileName(org.name)}-${dateStamp()}.yunjiorg`,
    filters: [{ name: '云记组织备份', extensions: ['yunjiorg'] }],
  })
  if (!target) return null

  await invoke('save_file', {
    path: target,
    data: utf8ToB64(`YUNJIORG1\n${sealed}\n`),
  })

  return { target: String(target), items: archive.items.length, skipped, locked }
}

/** 读取可移植备份并用密码解开（不落盘）。 */
export async function readPortableBackup(): Promise<{
  archive: YunjiArchive
  encrypted: string
} | null> {
  const picked = await open({
    multiple: false,
    title: '选择 .yunjiorg 组织备份',
    filters: [{ name: '云记组织备份', extensions: ['yunjiorg'] }],
  })
  const path = Array.isArray(picked) ? picked[0] : picked
  if (!path) return null

  const file = await invoke<{ name: string; size: number; data: string }>('read_file', { path })
  const text = b64ToText(file.data)
  const newline = text.indexOf('\n')
  if (newline < 0 || text.slice(0, newline).trim() !== 'YUNJIORG1') {
    throw new Error('不是有效的组织备份文件')
  }
  const encrypted = text.slice(newline + 1).trim()
  return { archive: {} as YunjiArchive, encrypted }
}

/** 用密码解开备份文件内容。 */
export async function decryptPortableBackup(encrypted: string, password: string): Promise<YunjiArchive> {
  const json = await invoke<string>('backup_open', { password, data: encrypted })
  const archive = JSON.parse(b64ToText(json)) as YunjiArchive
  if (archive.format !== 'yunji-archive-v1') throw new Error('备份格式版本不支持')
  return archive
}
