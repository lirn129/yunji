import { invoke } from '@tauri-apps/api/core'
import { omkChain } from './orgkeys'
import type { ItemScope, OrgRow } from './types'

/**
 * 附件加解密：
 * - 组织可见条目：用 OMK 派生的 blob 子密钥（历史密钥也尝试）；
 * - 仅自己可见条目：新附件使用身份派生的 personal 密钥，其他成员无法解密；
 * - 读取时两种密钥都回退尝试，兼容旧版本用 OMK 加密的私有附件、以及切换可见范围后的附件。
 */
export async function sealAttachment(
  org: OrgRow,
  scope: ItemScope,
  blobId: string,
  data: string,
): Promise<string> {
  if (scope === 'private') {
    return invoke<string>('seal_private_blob', { blobId, data })
  }
  return invoke<string>('seal_blob', { omk: org.omk, blobId, data })
}

export async function openAttachment(
  org: OrgRow,
  scope: ItemScope,
  blobId: string,
  data: string,
  format?: 'chunked' | null,
): Promise<string> {
  const attempts: Array<() => Promise<string>> = []
  const chain = omkChain(org)
  if (format === 'chunked') {
    if (scope === 'private') attempts.push(() => invoke<string>('open_private_chunked_blob', { blobId, data }))
    for (const omk of chain) attempts.push(() => invoke<string>('open_chunked_blob', { omk, blobId, data }))
    if (scope !== 'private') attempts.push(() => invoke<string>('open_private_chunked_blob', { blobId, data }))
  }
  if (scope === 'private') attempts.push(() => invoke<string>('open_private_blob', { blobId, data }))
  for (const omk of chain) attempts.push(() => invoke<string>('open_blob', { omk, blobId, data }))
  if (scope !== 'private') attempts.push(() => invoke<string>('open_private_blob', { blobId, data }))
  if (format !== 'chunked') {
    if (scope === 'private') attempts.push(() => invoke<string>('open_private_chunked_blob', { blobId, data }))
    for (const omk of chain) attempts.push(() => invoke<string>('open_chunked_blob', { omk, blobId, data }))
    if (scope !== 'private') attempts.push(() => invoke<string>('open_private_chunked_blob', { blobId, data }))
  }

  let lastError: unknown = null
  for (const attempt of attempts) {
    try {
      return await attempt()
    } catch (error) {
      lastError = error
    }
  }
  throw lastError ?? new Error('附件解密失败')
}
