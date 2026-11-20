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
}

export interface Attachment {
  id: string
  name: string
  size: number
  mime?: string
}

export interface NotePayload {
  title: string
  body: string
  tags: string[]
  attachments?: Attachment[]
}

export interface TodoPayload {
  title: string
  items: TodoEntry[]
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
