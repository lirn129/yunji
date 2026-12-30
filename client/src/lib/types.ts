export interface IdentityInfo {
  identity: string
  account_id: string
  sign_public_key: string
  enc_public_key: string
}

export interface OrgRow {
  org_id: string
  server: string
  name: string
  role: string
  omk: string
  /** 历史 OMK（JSON 数组，旧→新），用于解开旧版本密文与历史审计 */
  omk_history: string
  key_version: number
  cursor: number
  joined_at: string
}

export interface ItemRow {
  item_id: string
  org_id: string
  item_type: 'note' | 'todo'
  payload: string
  scope: ItemScope
  base_payload: string
  locked: boolean
  rev: number
  dirty: boolean
  deleted: boolean
  updated_at: string
}

export interface TodoEntry {
  id: string
  text: string
  done: boolean
  due?: string | null
  repeat?: 'none' | 'daily' | 'weekdays' | 'weekly' | 'monthly'
  /** 负责人账号 ID（空字符串表示未指派） */
  assignee?: string | null
}

export type AttachmentKind =
  | 'image'
  | 'audio'
  | 'video'
  | 'pdf'
  | 'text'
  | 'doc'
  | 'sheet'
  | 'slide'
  | 'file'

export interface Attachment {
  id: string
  name: string
  size: number
  mime?: string
  /** 附件密文格式；缺省为旧版整段 AES-GCM，chunked 为 4MiB 分块加密 */
  format?: 'chunked'
  /** 可选缓存字段；缺省时按 mime/扩展名推导 */
  kind?: AttachmentKind
  width?: number
  height?: number
}

export type ItemScope = 'org' | 'private'

export interface NotePayload {
  title: string
  body: string
  tags: string[]
  attachments?: Attachment[]
  pinned?: boolean
  /** 防误改锁：为 true 时默认只读 */
  editingLocked?: boolean
  /** 冲突副本指向的原条目 */
  conflictOf?: string
  conflictAt?: string
}

export interface TodoPayload {
  title: string
  items: TodoEntry[]
  pinned?: boolean
  tags?: string[]
  attachments?: Attachment[]
  editingLocked?: boolean
  conflictOf?: string
  conflictAt?: string
}

export type Payload = NotePayload | TodoPayload

export interface RemoteItem {
  itemId: string
  rev: number
  type: 'note' | 'todo'
  deleted: boolean
  scope?: ItemScope
  keyVersion: number
  wrappedKey: string
  nonce: string
  ciphertext: string
  size: number
  deviceId: string
  createdBy?: string
  updatedBy?: string
  createdAt?: string
  updatedAt: string
}

export interface OrgDetail {
  id: string
  name: string
  role: string
  keyVersion: number
  createPolicy?: 'everyone' | 'admins'
  rotationInProgress?: boolean
  members: Array<{
    accountId: string
    displayName: string | null
    role: string
    joinedAt: string
    deviceCount: number
    encPublicKey?: string | null
  }>
}


/** 「我的待办」聚合视图中的一行 */
export interface TodoView {
  orgId: string
  orgName: string
  itemId: string
  itemTitle: string
  entry: TodoEntry
  dueTs: number | null
  overdue: boolean
}

export interface InviteRow {
  inviteId: string
  label: string | null
  maxUses: number
  uses: number
  expiresAt: string
  revoked: boolean
  createdAt?: string
}


export interface AclRule {
  principalType: 'everyone' | 'user'
  principalId: string
  canRead: boolean
  canEdit: boolean
  canDelete: boolean
  canAdd: boolean
}

export interface AclInfo {
  itemId: string
  createdBy: string
  canManage: boolean
  defaults: { canRead: boolean; canEdit: boolean; canDelete: boolean; canAdd: boolean }
  rules: AclRule[]
}

export interface AuditEntry {
  id: string
  /** 条目内序号（旧记录为 0） */
  seq: number
  prevHash: string
  hash: string
  actorId: string
  deviceId: string
  createdAt: string
  createdAtMs: number
  ciphertext: string
}

export interface AssigneeChange {
  item: string
  before?: string | null
  after?: string | null
}

export interface AuditChange {
  field: string
  before?: string
  after?: string
  added?: string[]
  removed?: string[]
  note?: string
  /** 负责人变更保存账号 ID，展示时再解析为当前成员昵称 */
  assigneeChanges?: AssigneeChange[]
}

export interface AuditRecord {
  v: number
  changes: AuditChange[]
}


export interface ItemVersionSummary {
  id: string
  rev: number
  type: 'note' | 'todo'
  scope: ItemScope
  deleted: boolean
  size: number
  actorId: string
  createdAt: string
}

export interface ItemVersionDetail extends ItemVersionSummary {
  keyVersion: number
  wrappedKey: string
  nonce: string
  ciphertext: string
}

export interface ActivityItem {
  kind: 'audit' | 'comment'
  orgId: string
  orgName: string
  itemId: string
  id: string
  actorId: string
  deviceId: string
  createdAt: string
  createdAtMs: number
  ciphertext: string
}

export interface CommentRow {
  id: string
  authorId: string
  deviceId: string
  createdAt: string
  deleted: boolean
  ciphertext: string | null
}
