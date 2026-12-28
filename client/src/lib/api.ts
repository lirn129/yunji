import { invoke } from '@tauri-apps/api/core'

const SERVER_KEY = 'yunji.server'
const TOKEN_KEY = 'yunji.token'
const REFRESH_KEY = 'yunji.refresh'
const DEVICE_KEY = 'yunji.device'

export const DEFAULT_SERVER =
  (import.meta.env.VITE_YUNJI_DEFAULT_SERVER as string | undefined) ||
  (import.meta.env.PROD ? 'http://211.159.162.130:8800' : 'http://127.0.0.1:5099')

/** 允许用户省略协议，自动补 http://，并去掉尾部斜杠。 */
export function normalizeServerUrl(input: string): string {
  let value = input.trim()
  if (!value) return DEFAULT_SERVER
  if (!/^https?:\/\//i.test(value)) value = `http://${value}`
  let parsed: URL
  try {
    parsed = new URL(value)
  } catch {
    throw new Error('服务端地址格式不正确')
  }
  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
    throw new Error('只支持 http 或 https 地址')
  }
  return `${parsed.origin}${parsed.pathname}`.replace(/\/+$/, '')
}

export class ApiError extends Error {
  status: number
  code: string

  constructor(status: number, code: string, message: string) {
    super(message)
    this.status = status
    this.code = code
  }
}

export function serverUrl(): string {
  return (localStorage.getItem(SERVER_KEY) || DEFAULT_SERVER).replace(/\/+$/, '')
}

export function setServerUrl(url: string) {
  localStorage.setItem(SERVER_KEY, url.trim().replace(/\/+$/, ''))
  accessToken = null
  refreshToken = null
  localStorage.removeItem(TOKEN_KEY)
  localStorage.removeItem(REFRESH_KEY)
}

export function deviceId(): string {
  let id = localStorage.getItem(DEVICE_KEY)
  if (!id) {
    id = crypto.randomUUID()
    localStorage.setItem(DEVICE_KEY, id)
  }
  return id
}

export function platform(): string {
  const ua = navigator.userAgent.toLowerCase()
  if (ua.includes('android')) return 'android'
  if (ua.includes('iphone') || ua.includes('ipad')) return 'ios'
  if (ua.includes('mac')) return 'macos'
  if (ua.includes('win')) return 'windows'
  return 'linux'
}

type ReauthHandler = () => Promise<boolean>
let reauthHandler: ReauthHandler | null = null

/** 由会话层注册：access/refresh 都失效时，用身份串重新签名登录。 */
export function setReauthHandler(handler: ReauthHandler | null) {
  reauthHandler = handler
}

let accessToken: string | null = localStorage.getItem(TOKEN_KEY)
let refreshToken: string | null = localStorage.getItem(REFRESH_KEY)

function setTokens(access: string, refresh: string) {
  accessToken = access
  refreshToken = refresh
  localStorage.setItem(TOKEN_KEY, access)
  localStorage.setItem(REFRESH_KEY, refresh)
}

export function clearTokens() {
  accessToken = null
  refreshToken = null
  localStorage.removeItem(TOKEN_KEY)
  localStorage.removeItem(REFRESH_KEY)
}

interface RequestOptions {
  method?: 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE'
  body?: unknown
  headers?: Record<string, string>
  auth?: boolean
  retryOn401?: boolean
}

export interface ApiResponse<T> {
  status: number
  data: T
}

export async function request<T = unknown>(path: string, options: RequestOptions = {}): Promise<ApiResponse<T>> {
  const { method = 'GET', body, headers = {}, auth = true, retryOn401 = true } = options
  const finalHeaders: Record<string, string> = { ...headers }
  if (body !== undefined) finalHeaders['Content-Type'] = 'application/json'
  if (auth && accessToken) finalHeaders.Authorization = `Bearer ${accessToken}`

  const response = await invoke<{ status: number; body: string }>('http_request', {
    method,
    url: serverUrl() + path,
    body: body === undefined ? null : JSON.stringify(body),
    headers: finalHeaders,
  })

  if (response.status === 401 && auth && retryOn401) {
    if (await tryRefresh()) return request<T>(path, { ...options, retryOn401: false })
    if (reauthHandler && (await reauthHandler())) {
      return request<T>(path, { ...options, retryOn401: false })
    }
  }

  const text = response.body
  const data = text ? JSON.parse(text) : null

  if (response.status >= 400) {
    const error = (data as { error?: { code?: string; message?: string } })?.error
    throw new ApiError(response.status, error?.code ?? 'http_error', error?.message ?? `HTTP ${response.status}`)
  }
  return { status: response.status, data: data as T }
}

async function tryRefresh(): Promise<boolean> {
  if (!refreshToken) return false
  try {
    const res = await invoke<{ status: number; body: string }>('http_request', {
      method: 'POST',
      url: serverUrl() + '/v1/auth/refresh',
      body: JSON.stringify({ refreshToken }),
      headers: { 'Content-Type': 'application/json' },
    })
    if (res.status >= 400) return false
    const data = JSON.parse(res.body) as { accessToken: string; refreshToken: string }
    setTokens(data.accessToken, data.refreshToken)
    return true
  } catch {
    return false
  }
}

export interface SessionResult {
  accessToken: string
  refreshToken: string
  expiresIn: number
  account: { id: string; displayName: string | null }
}

/** 挑战-签名登录。signature 由 Rust 侧生成，私钥不进入 JS。 */
export async function login(
  accountId: string,
  sign: (challengeId: string, nonce: string) => Promise<string>,
  publicKey: string,
  deviceName: string,
  encPublicKey?: string,
): Promise<SessionResult> {
  const challenge = await request<{ challengeId: string; nonce: string }>('/v1/auth/challenge', {
    method: 'POST',
    body: { accountId, encPublicKey },
    auth: false,
  })
  const signature = await sign(challenge.data.challengeId, challenge.data.nonce)
  const verified = await request<SessionResult>('/v1/auth/verify', {
    method: 'POST',
    auth: false,
    body: {
      challengeId: challenge.data.challengeId,
      signature,
      deviceId: deviceId(),
      deviceName,
      platform: platform(),
      publicKey,
    },
  })
  setTokens(verified.data.accessToken, verified.data.refreshToken)
  return verified.data
}

export const api = {
  me: () => request<{ id: string; displayName: string | null; devices: Array<Record<string, unknown>> }>('/v1/me'),
  rename: (displayName: string) =>
    request<{ id: string; displayName: string | null }>('/v1/me', {
      method: 'PATCH',
      body: { displayName },
    }),
  activity: (take = 50, before?: string) =>
    request<import('./types').ActivityItem[]>(
      `/v1/activity?take=${take}${before ? `&before=${encodeURIComponent(before)}` : ''}`,
    ),
  listOrgs: () =>
    request<Array<{ id: string; name: string; role: string; keyVersion: number; memberCount: number }>>('/v1/orgs'),
  createOrg: (name: string) =>
    request<{ id: string; name: string; role: string; keyVersion: number }>('/v1/orgs', { method: 'POST', body: { name } }),
  orgDetail: (orgId: string) => request<import('./types').OrgDetail>(`/v1/orgs/${orgId}`),
  createInvite: (orgId: string, payload: { inviteId: string; secretHash: string; expiresInHours: number; maxUses: number; label?: string }) =>
    request(`/v1/orgs/${orgId}/invites`, { method: 'POST', body: payload }),
  listInvites: (orgId: string) =>
    request<Array<{ inviteId: string; label: string | null; maxUses: number; uses: number; expiresAt: string; revoked: boolean }>>(
      `/v1/orgs/${orgId}/invites`,
    ),
  join: (orgId: string, secret: string) =>
    request<{ orgId: string; name: string; role: string; keyVersion: number }>(`/v1/orgs/${orgId}/join`, {
      method: 'POST',
      body: { secret },
    }),
  changes: (orgId: string, cursor: number, limit = 200) =>
    request<{ items: import('./types').RemoteItem[]; nextCursor: number; hasMore: boolean }>(
      `/v1/orgs/${orgId}/changes?cursor=${cursor}&limit=${limit}`,
    ),
  putItem: (orgId: string, itemId: string, rev: number, body: unknown, idempotencyKey: string) =>
    request<{ itemId: string; rev: number; updatedAt: string }>(`/v1/orgs/${orgId}/items/${itemId}`, {
      method: 'PUT',
      body,
      headers: { 'If-Match': String(rev), 'Idempotency-Key': idempotencyKey },
    }),
  deleteItem: (orgId: string, itemId: string, rev: number) =>
    request<{ itemId: string; rev: number; updatedAt: string }>(`/v1/orgs/${orgId}/items/${itemId}`, {
      method: 'DELETE',
      headers: { 'If-Match': String(rev) },
    }),
  getItem: (orgId: string, itemId: string) =>
    request<import('./types').RemoteItem>(`/v1/orgs/${orgId}/items/${itemId}`),
  keyring: () => request<Array<{ orgId: string; wrapped: string; updatedAt: string }>>('/v1/me/keyring'),
  putKeyring: (orgId: string, wrapped: string) =>
    request(`/v1/me/keyring/${orgId}`, { method: 'PUT', body: { wrapped } }),
  rotationBegin: (orgId: string, keyVersion: number) =>
    request<{ keyVersion: number; fromKeyVersion: number }>(`/v1/orgs/${orgId}/rotation/begin`, {
      method: 'POST',
      body: { keyVersion },
    }),
  rotationKeyring: (orgId: string, entries: Array<{ accountId: string; wrapped: string }>) =>
    request<{ count: number; keyVersion: number }>(`/v1/orgs/${orgId}/rotation/keyring`, {
      method: 'PUT',
      body: { entries },
    }),
  rotationComplete: (orgId: string) =>
    request<{ keyVersion: number }>(`/v1/orgs/${orgId}/rotation/complete`, { method: 'POST' }),
  rotationCancel: (orgId: string) =>
    request<{ keyVersion: number }>(`/v1/orgs/${orgId}/rotation/cancel`, { method: 'POST' }),
  deleteAccount: () => request<void>('/v1/me', { method: 'DELETE' }),
  rotateIdentity: (body: {
    newAccountId: string
    newSignPublicKey: string
    newEncPublicKey: string
    proof: string
  }) =>
    request<{ accountId: string; rotatedAt: string }>('/v1/me/rotate-identity', { method: 'POST', body }),
  renameOrg: (orgId: string, name: string) =>
    request(`/v1/orgs/${orgId}`, { method: 'PATCH', body: { name } }),
  updateOrg: (orgId: string, body: { name?: string; createPolicy?: 'everyone' | 'admins' }) =>
    request(`/v1/orgs/${orgId}`, { method: 'PATCH', body }),
  deleteOrg: (orgId: string) => request(`/v1/orgs/${orgId}`, { method: 'DELETE' }),
  leaveOrg: (orgId: string) => request(`/v1/orgs/${orgId}/leave`, { method: 'POST' }),
  removeMember: (orgId: string, accountId: string) =>
    request(`/v1/orgs/${orgId}/members/${accountId}`, { method: 'DELETE' }),
  revokeInvite: (orgId: string, inviteId: string) =>
    request(`/v1/orgs/${orgId}/invites/${inviteId}`, { method: 'DELETE' }),
  revokeDevice: (deviceId: string) => request(`/v1/me/devices/${deviceId}`, { method: 'DELETE' }),
  getAcl: (orgId: string, itemId: string) =>
    request<import('./types').AclInfo>(`/v1/orgs/${orgId}/items/${itemId}/acl`),
  putAcl: (orgId: string, itemId: string, rules: import('./types').AclRule[]) =>
    request(`/v1/orgs/${orgId}/items/${itemId}/acl`, { method: 'PUT', body: { rules } }),
  listAudit: (orgId: string, itemId: string, take = 50, before?: string) =>
    request<import('./types').AuditEntry[]>(
      `/v1/orgs/${orgId}/items/${itemId}/audit?take=${take}${before ? `&before=${encodeURIComponent(before)}` : ''}`,
    ),
  postAudit: (orgId: string, itemId: string, id: string, ciphertext: string) =>
    request(`/v1/orgs/${orgId}/items/${itemId}/audit`, { method: 'POST', body: { id, ciphertext } }),
  presence: (orgId: string) =>
    request<Array<{ accountId: string; deviceId: string; itemId: string | null; updatedAt: string }>>(
      `/v1/orgs/${orgId}/presence`,
    ),
  touchPresence: (orgId: string, itemId: string | null) =>
    request<Array<{ accountId: string; deviceId: string; itemId: string | null; updatedAt: string }>>(
      `/v1/orgs/${orgId}/presence`,
      { method: 'POST', body: { itemId } },
    ),
  listComments: (orgId: string, itemId: string, take = 100) =>
    request<import('./types').CommentRow[]>(
      `/v1/orgs/${orgId}/items/${itemId}/comments?take=${take}`,
    ),
  postComment: (orgId: string, itemId: string, id: string, ciphertext: string) =>
    request<import('./types').CommentRow>(`/v1/orgs/${orgId}/items/${itemId}/comments`, {
      method: 'POST',
      body: { id, ciphertext },
    }),
  deleteComment: (orgId: string, itemId: string, commentId: string) =>
    request(`/v1/orgs/${orgId}/items/${itemId}/comments/${commentId}`, { method: 'DELETE' }),
  listVersions: (orgId: string, itemId: string, take = 30) =>
    request<import('./types').ItemVersionSummary[]>(
      `/v1/orgs/${orgId}/items/${itemId}/versions?take=${take}`,
    ),
  getVersion: (orgId: string, itemId: string, versionId: string) =>
    request<import('./types').ItemVersionDetail>(
      `/v1/orgs/${orgId}/items/${itemId}/versions/${versionId}`,
    ),
  deleteBlob: (orgId: string, blobId: string) =>
    request(`/v1/orgs/${orgId}/blobs/${blobId}`, { method: 'DELETE' }),
  transferOwner: (orgId: string, accountId: string) =>
    request<{ ownerId: string; myRole: string; targetRole: string }>(`/v1/orgs/${orgId}/transfer-owner`, {
      method: 'POST',
      body: { accountId },
    }),
  setMemberRole: (orgId: string, accountId: string, role: string) =>
    request(`/v1/orgs/${orgId}/members/${accountId}`, { method: 'PATCH', body: { role } }),
}

export function getAccessToken(): string | null {
  return accessToken
}

/** 附件密文上传（二进制经 Rust 转发）。 */
export async function uploadBlob(orgId: string, blobId: string, sealedB64: string): Promise<void> {
  const token = accessToken ?? ''
  const res = await invoke<{ status: number; data: string }>('http_binary', {
    method: 'POST',
    url: `${serverUrl()}/v1/orgs/${orgId}/blobs`,
    body: sealedB64,
    headers: {
      'Content-Type': 'application/octet-stream',
      'X-Blob-Id': blobId,
      Authorization: `Bearer ${token}`,
    },
  })
  if (res.status >= 400) throw new ApiError(res.status, 'blob_upload', `附件上传失败（${res.status}）`)
}

/** 下载附件密文，返回 Base64。 */
export async function downloadBlob(orgId: string, blobId: string): Promise<string> {
  const token = accessToken ?? ''
  const res = await invoke<{ status: number; data: string }>('http_binary', {
    method: 'GET',
    url: `${serverUrl()}/v1/orgs/${orgId}/blobs/${blobId}`,
    body: null,
    headers: { Authorization: `Bearer ${token}` },
  })
  if (res.status >= 400) throw new ApiError(res.status, 'blob_download', `附件下载失败（${res.status}）`)
  return res.data
}

export function errorMessage(error: unknown): string {
  if (error instanceof ApiError) return `${error.message}（${error.status}）`
  if (error instanceof Error) return error.message
  if (typeof error === 'string') return error
  if (error && typeof error === 'object') {
    const record = error as { message?: unknown; code?: unknown; error?: unknown }
    if (typeof record.message === 'string') return record.message
    if (typeof record.error === 'string') return record.error
    if (typeof record.code === 'string') return record.code
    try {
      return JSON.stringify(error)
    } catch {
      return '未知错误'
    }
  }
  return String(error)
}
