export interface IdentityInfo {
  identity: string
  account_id: string
  sign_public_key: string
  enc_public_key: string
}

export interface OrgRow {
  org_id: string
  name: string
  role: string
  omk: string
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
}

export interface Attachment {
  id: string
  name: string
  size: number
  mime?: string
}

export type ItemScope = 'org' | 'private'

export interface NotePayload {
  title: string
  body: string
  tags: string[]
  attachments?: Attachment[]
  pinned?: boolean
}

export interface TodoPayload {
  title: string
  items: TodoEntry[]
  pinned?: boolean
  tags?: string[]
}

export type Payload = NotePayload | TodoPayload

export interface RemoteItem {
  itemId: string
  rev: number
  type: 'note' | 'todo'
  deleted: boolean
  keyVersion: number
  wrappedKey: string
  nonce: string
  ciphertext: string
  size: number
  deviceId: string
  updatedAt: string
}

export interface OrgDetail {
  id: string
  name: string
  role: string
  keyVersion: number
  members: Array<{
    accountId: string
    displayName: string | null
    role: string
    joinedAt: string
    deviceCount: number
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
