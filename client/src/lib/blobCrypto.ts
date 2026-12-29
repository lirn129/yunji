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
): Promise<string> {
  let lastError: unknown = null

  if (scope === 'private') {
    try {
      return await invoke<string>('open_private_blob', { blobId, data })
    } catch (error) {
      lastError = error
    }
  }

  for (const omk of omkChain(org)) {
    try {
      return await invoke<string>('open_blob', { omk, blobId, data })
    } catch (error) {
      lastError = error
    }
  }

  // 条目范围从私有切回组织、但附件仍用 personal 密钥加密时的兼容回退
  if (scope !== 'private') {
    try {
      return await invoke<string>('open_private_blob', { blobId, data })
    } catch (error) {
      lastError = error
    }
  }

  throw lastError ?? new Error('附件解密失败')
}
