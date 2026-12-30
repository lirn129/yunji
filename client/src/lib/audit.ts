import { invoke } from '@tauri-apps/api/core'
import { api, serverUrl } from './api'
import { utf8ToB64, b64ToText } from './files'
import { omkChain } from './orgkeys'
import type { AssigneeChange, AuditChange, AuditRecord, ItemRow, NotePayload, OrgRow, TodoEntry, TodoPayload } from './types'

function clip(text: string, limit = 160): string {
  const flat = text.replace(/\s+/g, ' ').trim()
  return flat.length <= limit ? flat : `${flat.slice(0, limit)}…`
}

function diffNote(before: NotePayload, after: NotePayload): AuditChange[] {
  const changes: AuditChange[] = []

  if ((before.title ?? '') !== (after.title ?? '')) {
    changes.push({ field: '标题', before: clip(before.title ?? ''), after: clip(after.title ?? '') })
  }
  if ((before.body ?? '') !== (after.body ?? '')) {
    changes.push({
      field: '正文',
      before: clip(before.body ?? ''),
      after: clip(after.body ?? ''),
      note: `${(before.body ?? '').length} → ${(after.body ?? '').length} 字`,
    })
  }

  const beforeTags = new Set((before.tags ?? []).map((t) => t.trim()).filter(Boolean))
  const afterTags = new Set((after.tags ?? []).map((t) => t.trim()).filter(Boolean))
  const addedTags = [...afterTags].filter((t) => !beforeTags.has(t))
  const removedTags = [...beforeTags].filter((t) => !afterTags.has(t))
  if (addedTags.length || removedTags.length) changes.push({ field: '标签', added: addedTags, removed: removedTags })

  const beforeFiles = new Map((before.attachments ?? []).map((a) => [a.id, a.name]))
  const afterFiles = new Map((after.attachments ?? []).map((a) => [a.id, a.name]))
  const addedFiles = [...afterFiles].filter(([id]) => !beforeFiles.has(id)).map(([, name]) => name)
  const removedFiles = [...beforeFiles].filter(([id]) => !afterFiles.has(id)).map(([, name]) => name)
  if (addedFiles.length || removedFiles.length) changes.push({ field: '附件', added: addedFiles, removed: removedFiles })

  if (Boolean(before.pinned) !== Boolean(after.pinned)) {
    changes.push({ field: '置顶', before: before.pinned ? '是' : '否', after: after.pinned ? '是' : '否' })
  }

  if (Boolean(before.editingLocked) !== Boolean(after.editingLocked)) {
    changes.push({ field: '编辑锁', before: before.editingLocked ? '已锁定' : '未锁定', after: after.editingLocked ? '已锁定' : '未锁定' })
  }

  return changes
}

function entryLabel(entry: TodoEntry): string {
  return entry.text?.trim() || '未命名待办'
}



function diffTodo(before: TodoPayload, after: TodoPayload): AuditChange[] {
  const changes: AuditChange[] = []

  if ((before.title ?? '') !== (after.title ?? '')) {
    changes.push({ field: '标题', before: clip(before.title ?? ''), after: clip(after.title ?? '') })
  }

  const beforeMap = new Map((before.items ?? []).map((e) => [e.id, e]))
  const afterMap = new Map((after.items ?? []).map((e) => [e.id, e]))

  const added = [...afterMap.values()].filter((e) => !beforeMap.has(e.id)).map(entryLabel)
  const removed = [...beforeMap.values()].filter((e) => !afterMap.has(e.id)).map(entryLabel)
  if (added.length) changes.push({ field: '新增待办', added })
  if (removed.length) changes.push({ field: '删除待办', removed })

  const done: string[] = []
  const undone: string[] = []
  const edited: string[] = []
  const rescheduled: string[] = []
  const reassigned: AssigneeChange[] = []

  for (const [id, entry] of afterMap) {
    const old = beforeMap.get(id)
    if (!old) continue
    if (old.done !== entry.done) (entry.done ? done : undone).push(entryLabel(entry))
    if ((old.due ?? '') !== (entry.due ?? '')) {
      rescheduled.push(`${entryLabel(entry)}（${old.due || '无'} → ${entry.due || '无'}）`)
    }
    if ((old.text ?? '') !== (entry.text ?? '')) {
      edited.push(`${clip(old.text ?? '', 40)} → ${clip(entry.text ?? '', 40)}`)
    }
    if ((old.assignee ?? '') !== (entry.assignee ?? '')) {
      reassigned.push({ item: entryLabel(entry), before: old.assignee || null, after: entry.assignee || null })
    }
  }

  if (done.length) changes.push({ field: '完成', added: done })
  if (undone.length) changes.push({ field: '取消完成', added: undone })
  if (rescheduled.length) changes.push({ field: '改期', added: rescheduled })
  if (reassigned.length) changes.push({ field: '负责人', assigneeChanges: reassigned })
  if (edited.length) changes.push({ field: '修改待办文本', added: edited })

  const beforeFiles = new Map((before.attachments ?? []).map((a) => [a.id, a.name]))
  const afterFiles = new Map((after.attachments ?? []).map((a) => [a.id, a.name]))
  const addedFiles = [...afterFiles].filter(([id]) => !beforeFiles.has(id)).map(([, name]) => name)
  const removedFiles = [...beforeFiles].filter(([id]) => !afterFiles.has(id)).map(([, name]) => name)
  if (addedFiles.length || removedFiles.length) changes.push({ field: '附件', added: addedFiles, removed: removedFiles })

  if (Boolean(before.pinned) !== Boolean(after.pinned)) {
    changes.push({ field: '置顶', before: before.pinned ? '是' : '否', after: after.pinned ? '是' : '否' })
  }

  if (Boolean(before.editingLocked) !== Boolean(after.editingLocked)) {
    changes.push({ field: '编辑锁', before: before.editingLocked ? '已锁定' : '未锁定', after: after.editingLocked ? '已锁定' : '未锁定' })
  }

  return changes
}

export function computeDiff(itemType: 'note' | 'todo', beforeJson: string, afterJson: string): AuditChange[] {
  if (!beforeJson || beforeJson === afterJson) return []
  try {
    if (itemType === 'note') {
      return diffNote(JSON.parse(beforeJson) as NotePayload, JSON.parse(afterJson) as NotePayload)
    }
    return diffTodo(JSON.parse(beforeJson) as TodoPayload, JSON.parse(afterJson) as TodoPayload)
  } catch {
    return []
  }
}

/** 推送成功前调用：把字段级差异加密后写入审计。失败不阻塞同步。 */
export async function recordAudit(org: OrgRow, item: ItemRow): Promise<void> {
  if (!item.base_payload || item.deleted) return
  const changes = computeDiff(item.item_type, item.base_payload, item.payload)
  if (changes.length === 0) return

  const record: AuditRecord = { v: 1, changes }
  try {
    const sealed = await invoke<string>('seal_audit', {
      scope: item.scope,
      omk: org.omk,
      itemId: item.item_id,
      data: utf8ToB64(JSON.stringify(record)),
    })
    await api.postAudit(org.org_id, item.item_id, crypto.randomUUID(), sealed)
  } catch {
    // 审计失败不影响内容同步
  }
}

export interface DecryptedAudit {
  id: string
  actorId: string
  deviceId: string
  createdAt: string
  changes: AuditChange[]
}

export interface AuditHistory {
  entries: DecryptedAudit[]
  /** 审计链校验结果 */
  chainOk: boolean
  chainNote: string
}

const headKey = (orgId: string, itemId: string) => `yunji-audit-head:${serverUrl()}:${orgId}:${itemId}`

/** 重算审计链，并与本机记住的链头比对，发现服务端删改历史。 */
async function verifyChain(
  org: OrgRow,
  itemId: string,
  rows: Array<{ id: string; seq: number; prevHash: string; hash: string; actorId: string; deviceId: string; createdAtMs: number; ciphertext: string }>,
): Promise<{ ok: boolean; note: string }> {
  const chained = rows.filter((r) => r.seq > 0).sort((a, b) => a.seq - b.seq)
  if (chained.length === 0) return { ok: true, note: '旧记录未纳入审计链' }

  let prevHash = ''
  let lastSeq = 0
  for (const [index, row] of chained.entries()) {
    const canonical = `yunji-audit-v1\n${org.org_id}\n${itemId}\n${row.seq}\n${row.prevHash}\n${row.id}\n${row.actorId}\n${row.deviceId}\n${row.createdAtMs}\n${row.ciphertext}`
    const hash = await invoke<string>('sha256_hex', { text: canonical })
    if (hash !== row.hash) return { ok: false, note: '审计记录内容与哈希不匹配，可能被改写' }
    if (index === 0) {
      if (row.seq < 1) return { ok: false, note: '审计序号异常' }
    } else if (row.seq !== lastSeq + 1 || row.prevHash !== prevHash) {
      return { ok: false, note: `审计链在 seq ${lastSeq} → ${row.seq} 处断开，可能有记录被删除` }
    }
    prevHash = row.hash
    lastSeq = row.seq
  }

  const stored = localStorage.getItem(headKey(org.org_id, itemId))
  if (stored) {
    const [seqText, hash] = stored.split(':')
    const seq = Number(seqText)
    if (Number.isFinite(seq) && seq > 0) {
      if (lastSeq < seq) return { ok: false, note: `本机记录的链头是 seq ${seq}，服务端只剩 ${lastSeq}，有记录被删除` }
      const local = chained.find((r) => r.seq === seq)
      if (local && local.hash !== hash) return { ok: false, note: `历史记录 seq ${seq} 的内容与本机记录不一致` }
    }
  }
  localStorage.setItem(headKey(org.org_id, itemId), `${lastSeq}:${prevHash}`)
  return { ok: true, note: '' }
}

export async function loadAuditHistory(org: OrgRow, itemId: string, scope: 'org' | 'private'): Promise<AuditHistory> {
  const res = await api.listAudit(org.org_id, itemId, 100)
  const out: DecryptedAudit[] = []

  for (const entry of res.data) {
    let text: string | null = null
    for (const candidate of [scope, scope === 'org' ? 'private' : 'org'] as const) {
      const keys = candidate === 'org' ? omkChain(org) : [org.omk]
      for (const omk of keys) {
        try {
          const json = await invoke<string>('open_audit', {
            scope: candidate,
            omk,
            itemId,
            data: entry.ciphertext,
          })
          text = b64ToText(json)
          break
        } catch {
          // 换另一种密钥（轮换前的审计需要旧 OMK）
        }
      }
      if (text) break
    }
    if (!text) continue

    try {
      const record = JSON.parse(text) as AuditRecord
      out.push({
        id: entry.id,
        actorId: entry.actorId,
        deviceId: entry.deviceId,
        createdAt: entry.createdAt,
        changes: record.changes ?? [],
      })
    } catch {
      // 跳过损坏记录
    }
  }

  const chain = await verifyChain(org, itemId, res.data)
  return { entries: out, chainOk: chain.ok, chainNote: chain.note }
}
