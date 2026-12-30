/**
 * 条目内容的三方合并（base / local / remote）。
 *
 * 服务端只保存密文，无法参与合并；客户端拿到远端密文并解密后，用
 * 「上次同步基线 base_payload + 本地当前内容 + 远端当前内容」做自动合并：
 * - 只有一方改动的字段直接采用改动方；
 * - 标题、正文、待办文字按行做 diff3 合并，不同段落的修改互不影响；
 * - 标签按集合合并，待办项按 id 对齐、逐项合并；
 * - 只有同一字段/同一条待办被两边改成了不同内容时才记为冲突。
 */
export interface MergeConflict {
  path: string
  label: string
  base: unknown
  local: unknown
  remote: unknown
}

export interface MergeResult {
  payload: string
  conflicts: MergeConflict[]
}

type Dict = Record<string, unknown>

function isDict(value: unknown): value is Dict {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function equal(a: unknown, b: unknown): boolean {
  if (Object.is(a, b)) return true
  if (typeof a !== typeof b) return false
  if (Array.isArray(a) || Array.isArray(b)) {
    if (!Array.isArray(a) || !Array.isArray(b) || a.length !== b.length) return false
    return a.every((item, index) => equal(item, b[index]))
  }
  if (isDict(a) && isDict(b)) {
    const ak = Object.keys(a)
    const bk = Object.keys(b)
    if (ak.length !== bk.length) return false
    return ak.every((key) => Object.prototype.hasOwnProperty.call(b, key) && equal(a[key], b[key]))
  }
  return false
}

interface Hunk {
  bStart: number
  bEnd: number
  lines: string[]
}

/** 计算 base → other 的行级改动块；文档过大时返回 null，由调用方按冲突处理。 */
function diffHunks(base: string[], other: string[]): Hunk[] | null {
  const n = base.length
  const m = other.length
  if (n === 0) return m === 0 ? [] : [{ bStart: 0, bEnd: 0, lines: other.slice() }]
  if (m === 0) return [{ bStart: 0, bEnd: n, lines: [] }]
  if (n * m > 4_000_000) return null

  const cols = m + 1
  const dp = new Uint32Array((n + 1) * cols)
  for (let i = n - 1; i >= 0; i -= 1) {
    for (let j = m - 1; j >= 0; j -= 1) {
      dp[i * cols + j] =
        base[i] === other[j]
          ? dp[(i + 1) * cols + j + 1] + 1
          : Math.max(dp[(i + 1) * cols + j], dp[i * cols + j + 1])
    }
  }

  type Op = { kind: 'eq' | 'del' | 'ins'; line: string; baseIndex: number }
  const ops: Op[] = []
  let i = 0
  let j = 0
  while (i < n || j < m) {
    if (i < n && j < m && base[i] === other[j]) {
      ops.push({ kind: 'eq', line: base[i], baseIndex: i })
      i += 1
      j += 1
    } else if (i < n && (j === m || dp[(i + 1) * cols + j] >= dp[i * cols + j + 1])) {
      ops.push({ kind: 'del', line: base[i], baseIndex: i })
      i += 1
    } else {
      ops.push({ kind: 'ins', line: other[j], baseIndex: i })
      j += 1
    }
  }

  const hunks: Hunk[] = []
  let cursor = 0
  let current: Hunk | null = null
  const flush = () => {
    if (current) {
      hunks.push(current)
      current = null
    }
  }
  for (const op of ops) {
    if (op.kind === 'eq') {
      flush()
      cursor = op.baseIndex + 1
      continue
    }
    if (!current) {
      current = { bStart: cursor, bEnd: cursor, lines: [] }
    }
    if (op.kind === 'del') {
      cursor = op.baseIndex + 1
      current.bEnd = cursor
    } else {
      current.lines.push(op.line)
    }
  }
  flush()
  return hunks
}

function hunksOverlap(a: Hunk, c: Hunk): boolean {
  const aEmpty = a.bStart === a.bEnd
  const cEmpty = c.bStart === c.bEnd
  if (aEmpty && cEmpty) return a.bStart === c.bStart
  if (aEmpty) return c.bStart <= a.bStart && a.bStart <= c.bEnd
  if (cEmpty) return a.bStart <= c.bStart && c.bStart <= a.bEnd
  return a.bStart < c.bEnd && c.bStart < a.bEnd
}

function sameLines(a: string[], c: string[]): boolean {
  return a.length === c.length && a.every((line, index) => line === c[index])
}

/** 行级 diff3 文本合并。 */
function mergeText(base: string, local: string, remote: string): { value: string; conflict: boolean } {
  if (local === remote) return { value: local, conflict: false }
  if (local === base) return { value: remote, conflict: false }
  if (remote === base) return { value: local, conflict: false }

  const b = base.split('\n')
  const l = local.split('\n')
  const r = remote.split('\n')
  const lh = diffHunks(b, l)
  const rh = diffHunks(b, r)
  if (!lh || !rh) return { value: local, conflict: true }

  const out: string[] = []
  let pos = 0
  let i = 0
  let j = 0

  const apply = (hunk: Hunk): boolean => {
    if (hunk.bStart < pos) return false
    out.push(...b.slice(pos, hunk.bStart), ...hunk.lines)
    pos = hunk.bEnd
    return true
  }

  while (i < lh.length || j < rh.length) {
    const a = lh[i]
    const c = rh[j]
    if (!a && !c) break
    if (!c) {
      if (!apply(a)) return { value: local, conflict: true }
      i += 1
      continue
    }
    if (!a) {
      if (!apply(c)) return { value: local, conflict: true }
      j += 1
      continue
    }
    if (!hunksOverlap(a, c)) {
      const aFirst = a.bStart < c.bStart || (a.bStart === c.bStart && a.bEnd <= c.bEnd)
      const first = aFirst ? a : c
      if (!apply(first)) return { value: local, conflict: true }
      if (aFirst) i += 1
      else j += 1
      continue
    }
    if (a.bStart === c.bStart && a.bEnd === c.bEnd && sameLines(a.lines, c.lines)) {
      if (!apply(a)) return { value: local, conflict: true }
      i += 1
      j += 1
      continue
    }
    return { value: local, conflict: true }
  }
  out.push(...b.slice(pos))
  return { value: out.join('\n'), conflict: false }
}

function pushConflict(
  conflicts: MergeConflict[],
  path: string,
  label: string,
  base: unknown,
  local: unknown,
  remote: unknown,
): void {
  conflicts.push({ path, label, base, local, remote })
}

function mergeTextValue(
  base: unknown,
  local: unknown,
  remote: unknown,
  path: string,
  label: string,
  conflicts: MergeConflict[],
): unknown {
  if (typeof base === 'string' && typeof local === 'string' && typeof remote === 'string') {
    const result = mergeText(base, local, remote)
    if (result.conflict) pushConflict(conflicts, path, label, base, local, remote)
    return result.value
  }
  return mergeValue(base, local, remote, path, label, conflicts)
}

function mergeValue(
  base: unknown,
  local: unknown,
  remote: unknown,
  path: string,
  label: string,
  conflicts: MergeConflict[],
): unknown {
  if (equal(local, remote)) return local
  if (equal(local, base)) return remote
  if (equal(remote, base)) return local

  if (isDict(base) && isDict(local) && isDict(remote)) {
    const out: Dict = {}
    const keys = new Set([...Object.keys(base), ...Object.keys(local), ...Object.keys(remote)])
    for (const key of keys) {
      const value = mergeValue(
        base[key],
        local[key],
        remote[key],
        path ? `${path}.${key}` : key,
        label,
        conflicts,
      )
      if (value !== undefined) out[key] = value
    }
    return out
  }

  pushConflict(conflicts, path, label, base, local, remote)
  return local
}

function mergeTags(base: unknown, local: unknown, remote: unknown): unknown {
  const hasAny = Array.isArray(base) || Array.isArray(local) || Array.isArray(remote)
  if (!hasAny) return local
  const b = Array.isArray(base) ? base.filter((x): x is string => typeof x === 'string') : []
  const l = Array.isArray(local) ? local.filter((x): x is string => typeof x === 'string') : []
  const r = Array.isArray(remote) ? remote.filter((x): x is string => typeof x === 'string') : []
  const bSet = new Set(b)
  const lSet = new Set(l)
  const rSet = new Set(r)
  const removed = new Set<string>()
  for (const tag of bSet) {
    if (!lSet.has(tag) || !rSet.has(tag)) removed.add(tag)
  }
  const result: string[] = []
  for (const tag of b) {
    if (!removed.has(tag) && !result.includes(tag)) result.push(tag)
  }
  for (const tag of l) {
    if (!bSet.has(tag) && !result.includes(tag)) result.push(tag)
  }
  for (const tag of r) {
    if (!bSet.has(tag) && !result.includes(tag)) result.push(tag)
  }
  return result
}

function mergeAttachmentEntry(
  base: Dict,
  local: Dict,
  remote: Dict,
  path: string,
  conflicts: MergeConflict[],
): Dict {
  const out: Dict = {}
  const keys = new Set([...Object.keys(base), ...Object.keys(local), ...Object.keys(remote)])
  for (const key of keys) {
    const value = mergeValue(base[key], local[key], remote[key], `${path}.${key}`, '附件', conflicts)
    if (value !== undefined) out[key] = value
  }
  return out
}

function mergeById(
  baseRaw: unknown,
  localRaw: unknown,
  remoteRaw: unknown,
  path: string,
  label: string,
  mergeEntry: (base: Dict, local: Dict, remote: Dict, path: string) => Dict,
  conflicts: MergeConflict[],
): Dict[] {
  const toList = (value: unknown): Dict[] =>
    Array.isArray(value) ? value.filter((entry): entry is Dict => isDict(entry) && typeof entry.id === 'string') : []
  const base = toList(baseRaw)
  const local = toList(localRaw)
  const remote = toList(remoteRaw)
  const bMap = new Map(base.map((entry) => [String(entry.id), entry]))
  const lMap = new Map(local.map((entry) => [String(entry.id), entry]))
  const rMap = new Map(remote.map((entry) => [String(entry.id), entry]))

  const ids: string[] = []
  const seen = new Set<string>()
  for (const entry of base) {
    const id = String(entry.id)
    if (!seen.has(id)) { seen.add(id); ids.push(id) }
  }
  for (const entry of local) {
    const id = String(entry.id)
    if (!seen.has(id)) { seen.add(id); ids.push(id) }
  }
  for (const entry of remote) {
    const id = String(entry.id)
    if (!seen.has(id)) { seen.add(id); ids.push(id) }
  }

  const result: Dict[] = []
  for (const id of ids) {
    const b = bMap.get(id)
    const l = lMap.get(id)
    const r = rMap.get(id)
    const itemPath = `${path}.${id}`
    if (b) {
      if (l && r) {
        result.push(mergeEntry(b, l, r, itemPath))
      } else if (l && !r) {
        if (equal(l, b)) continue
        pushConflict(conflicts, itemPath, label, b, l, undefined)
        result.push(l)
      } else if (!l && r) {
        if (equal(r, b)) continue
        pushConflict(conflicts, itemPath, label, b, undefined, r)
        result.push(r)
      }
      continue
    }
    if (l && r) {
      if (equal(l, r)) result.push(l)
      else {
        pushConflict(conflicts, itemPath, label, undefined, l, r)
        result.push(l)
      }
    } else if (l) {
      result.push(l)
    } else if (r) {
      result.push(r)
    }
  }
  return result
}

function mergeTodoEntry(
  base: Dict,
  local: Dict,
  remote: Dict,
  path: string,
  conflicts: MergeConflict[],
): Dict {
  const out: Dict = {}
  const keys = new Set([...Object.keys(base), ...Object.keys(local), ...Object.keys(remote)])
  for (const key of keys) {
    let value: unknown
    if (key === 'text') {
      value = mergeTextValue(base[key], local[key], remote[key], `${path}.text`, '待办文字', conflicts)
    } else {
      const label =
        key === 'done'
          ? '完成状态'
          : key === 'due'
            ? '截止时间'
            : key === 'repeat'
              ? '重复规则'
              : key === 'assignee'
                ? '负责人'
                : '待办字段'
      value = mergeValue(base[key], local[key], remote[key], `${path}.${key}`, label, conflicts)
    }
    if (value !== undefined) out[key] = value
  }
  return out
}

function mergeNote(base: Dict, local: Dict, remote: Dict, conflicts: MergeConflict[]): Dict {
  const out: Dict = {}
  const handled = new Set(['title', 'body', 'tags', 'attachments', 'pinned', 'editingLocked', 'conflictOf', 'conflictAt'])
  if ('title' in base || 'title' in local || 'title' in remote) {
    out.title = mergeTextValue(base.title, local.title, remote.title, 'title', '标题', conflicts)
  }
  if ('body' in base || 'body' in local || 'body' in remote) {
    out.body = mergeTextValue(base.body, local.body, remote.body, 'body', '正文', conflicts)
  }
  if ('tags' in base || 'tags' in local || 'tags' in remote) {
    out.tags = mergeTags(base.tags, local.tags, remote.tags)
  }
  if ('attachments' in base || 'attachments' in local || 'attachments' in remote) {
    out.attachments = mergeById(
      base.attachments,
      local.attachments,
      remote.attachments,
      'attachments',
      '附件',
      (b, l, r, path) => mergeAttachmentEntry(b, l, r, path, conflicts),
      conflicts,
    )
  }
  for (const key of ['pinned', 'editingLocked', 'conflictOf', 'conflictAt'] as const) {
    if (key in base || key in local || key in remote) {
      const label = key === 'pinned' ? '置顶' : key === 'editingLocked' ? '编辑锁' : '冲突信息'
      out[key] = mergeValue(base[key], local[key], remote[key], key, label, conflicts)
    }
  }
  const extra = new Set([...Object.keys(base), ...Object.keys(local), ...Object.keys(remote)])
  for (const key of extra) {
    if (!handled.has(key)) {
      const value = mergeValue(base[key], local[key], remote[key], key, key, conflicts)
      if (value !== undefined) out[key] = value
    }
  }
  return out
}

function mergeTodo(base: Dict, local: Dict, remote: Dict, conflicts: MergeConflict[]): Dict {
  const out: Dict = {}
  const handled = new Set(['title', 'items', 'tags', 'attachments', 'pinned', 'editingLocked', 'conflictOf', 'conflictAt'])
  if ('title' in base || 'title' in local || 'title' in remote) {
    out.title = mergeTextValue(base.title, local.title, remote.title, 'title', '标题', conflicts)
  }
  if ('items' in base || 'items' in local || 'items' in remote) {
    out.items = mergeById(
      base.items,
      local.items,
      remote.items,
      'items',
      '待办项',
      (b, l, r, path) => mergeTodoEntry(b, l, r, path, conflicts),
      conflicts,
    )
  }
  if ('tags' in base || 'tags' in local || 'tags' in remote) {
    out.tags = mergeTags(base.tags, local.tags, remote.tags)
  }
  if ('attachments' in base || 'attachments' in local || 'attachments' in remote) {
    out.attachments = mergeById(
      base.attachments,
      local.attachments,
      remote.attachments,
      'attachments',
      '附件',
      (b, l, r, path) => mergeAttachmentEntry(b, l, r, path, conflicts),
      conflicts,
    )
  }
  for (const key of ['pinned', 'editingLocked', 'conflictOf', 'conflictAt'] as const) {
    if (key in base || key in local || key in remote) {
      const label = key === 'pinned' ? '置顶' : key === 'editingLocked' ? '编辑锁' : '冲突信息'
      out[key] = mergeValue(base[key], local[key], remote[key], key, label, conflicts)
    }
  }
  const extra = new Set([...Object.keys(base), ...Object.keys(local), ...Object.keys(remote)])
  for (const key of extra) {
    if (!handled.has(key)) {
      const value = mergeValue(base[key], local[key], remote[key], key, key, conflicts)
      if (value !== undefined) out[key] = value
    }
  }
  return out
}

export function threeWayMerge(
  itemType: 'note' | 'todo',
  baseRaw: string,
  localRaw: string,
  remoteRaw: string,
): MergeResult {
  if (localRaw === remoteRaw) return { payload: localRaw, conflicts: [] }
  const fail = (): MergeResult => ({
    payload: localRaw,
    conflicts: [{ path: '', label: '内容', base: baseRaw, local: localRaw, remote: remoteRaw }],
  })
  if (!baseRaw) return fail()

  let base: unknown
  let local: unknown
  let remote: unknown
  try {
    base = JSON.parse(baseRaw)
    local = JSON.parse(localRaw)
    remote = JSON.parse(remoteRaw)
  } catch {
    return fail()
  }
  if (!isDict(base) || !isDict(local) || !isDict(remote)) return fail()

  const conflicts: MergeConflict[] = []
  const merged = itemType === 'note'
    ? mergeNote(base, local, remote, conflicts)
    : mergeTodo(base, local, remote, conflicts)
  if (conflicts.length > 0) {
    return { payload: localRaw, conflicts }
  }
  return { payload: JSON.stringify(merged), conflicts }
}
