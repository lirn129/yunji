import { invoke } from '@tauri-apps/api/core'
import { downloadBlob, platform } from './api'
import { b64ToBlobUrl, mimeFromName } from './files'
import { openAttachment } from './blobCrypto'
import { kindOfAttachment } from './attachments'
import { omkChain } from './orgkeys'
import type { Attachment, ItemScope, OrgRow } from './types'

interface CacheEntry {
  full: Promise<string>
  thumb?: Promise<string | null>
  used: number
}

const MAX_ENTRIES = 80
const THUMB_SIZE = 320
const cache = new Map<string, CacheEntry>()

const keyOf = (orgId: string, attachmentId: string) => `${orgId}:${attachmentId}`

function revokeEntry(entry: CacheEntry) {
  void entry.full
    .then((url) => {
      if (url.startsWith('blob:')) URL.revokeObjectURL(url)
    })
    .catch(() => undefined)
}

function mediaStreamUrl(streamId: string): string {
  const p = platform()
  const base = p === 'windows' || p === 'android' ? 'http://yunji-media.localhost' : 'yunji-media://localhost'
  return `${base}/${streamId}`
}

function trimCache() {
  if (cache.size <= MAX_ENTRIES) return
  const sorted = [...cache.entries()].sort((a, b) => a[1].used - b[1].used)
  for (let i = 0; i < sorted.length && cache.size > MAX_ENTRIES; i += 1) {
    const [key, entry] = sorted[i]
    cache.delete(key)
    revokeEntry(entry)
  }
}

async function loadFull(org: OrgRow, scope: ItemScope, attachment: Attachment): Promise<string> {
  const kind = attachment.kind ?? kindOfAttachment(attachment)
  const mime = attachment.mime || mimeFromName(attachment.name)
  // 音频/视频走自定义协议按需解密 + Range，支持大文件流式播放
  if ((kind === 'audio' || kind === 'video') && typeof window !== 'undefined' && '__TAURI_INTERNALS__' in window) {
    try {
      const streamId = await invoke<string>('register_attachment_stream', {
        blobId: attachment.id,
        orgId: org.org_id,
        scope,
        format: attachment.format ?? null,
        mime,
        omkChain: omkChain(org),
      })
      return mediaStreamUrl(streamId)
    } catch {
      // 回退到内存 Blob URL
    }
  }
  const sealed = await downloadBlob(org.org_id, attachment.id)
  const plain = await openAttachment(org, scope, attachment.id, sealed, attachment.format)
  return b64ToBlobUrl(plain, mime)
}

function ensureEntry(org: OrgRow, scope: ItemScope, attachment: Attachment): CacheEntry {
  const key = keyOf(org.org_id, attachment.id)
  let entry = cache.get(key)
  if (!entry) {
    let full!: Promise<string>
    full = (async () => {
      try {
        return await loadFull(org, scope, attachment)
      } catch (error) {
        const current = cache.get(key)
        if (current && current.full === full) cache.delete(key)
        throw error
      }
    })()
    entry = { full, used: Date.now() }
    cache.set(key, entry)
    trimCache()
  }
  entry.used = Date.now()
  return entry
}

export function resolveAttachmentUrl(org: OrgRow, scope: ItemScope, attachment: Attachment): Promise<string> {
  return ensureEntry(org, scope, attachment).full
}

function imageThumbnail(url: string): Promise<string | null> {
  if (typeof document === 'undefined') return Promise.resolve(null)
  return new Promise((resolve) => {
    const img = new Image()
    img.onload = () => {
      try {
        const width = img.naturalWidth || img.width
        const height = img.naturalHeight || img.height
        if (!width || !height) return resolve(null)
        const scale = Math.min(1, THUMB_SIZE / Math.max(width, height))
        const canvas = document.createElement('canvas')
        canvas.width = Math.max(1, Math.round(width * scale))
        canvas.height = Math.max(1, Math.round(height * scale))
        const ctx = canvas.getContext('2d')
        if (!ctx) return resolve(null)
        ctx.drawImage(img, 0, 0, canvas.width, canvas.height)
        resolve(canvas.toDataURL('image/jpeg', 0.82))
      } catch {
        resolve(null)
      }
    }
    img.onerror = () => resolve(null)
    img.src = url
  })
}

function videoThumbnail(url: string): Promise<string | null> {
  if (typeof document === 'undefined') return Promise.resolve(null)
  return new Promise((resolve) => {
    const video = document.createElement('video')
    video.muted = true
    video.playsInline = true
    video.preload = 'metadata'
    let finished = false
    const finish = (value: string | null) => {
      if (finished) return
      finished = true
      window.clearTimeout(timer)
      video.removeAttribute('src')
      video.load()
      resolve(value)
    }
    const timer = window.setTimeout(() => finish(null), 6000)
    video.onerror = () => finish(null)
    video.onloadeddata = () => {
      const duration = Number.isFinite(video.duration) && video.duration > 0 ? video.duration : 1
      try {
        video.currentTime = Math.min(0.5, duration * 0.1)
      } catch {
        finish(null)
      }
    }
    video.onseeked = () => {
      try {
        const width = video.videoWidth
        const height = video.videoHeight
        if (!width || !height) return finish(null)
        const scale = Math.min(1, THUMB_SIZE / Math.max(width, height))
        const canvas = document.createElement('canvas')
        canvas.width = Math.max(1, Math.round(width * scale))
        canvas.height = Math.max(1, Math.round(height * scale))
        const ctx = canvas.getContext('2d')
        if (!ctx) return finish(null)
        ctx.drawImage(video, 0, 0, canvas.width, canvas.height)
        finish(canvas.toDataURL('image/jpeg', 0.82))
      } catch {
        finish(null)
      }
    }
    video.src = url
  })
}

/** 返回图片/视频的缩略图 DataURL；生成失败时回退到完整明文 Blob URL。 */
export async function resolveThumbnailUrl(org: OrgRow, scope: ItemScope, attachment: Attachment): Promise<string> {
  const entry = ensureEntry(org, scope, attachment)
  const kind = attachment.kind ?? kindOfAttachment(attachment)
  if (kind !== 'image' && kind !== 'video') return entry.full
  if (!entry.thumb) {
    entry.thumb = (async () => {
      try {
        const full = await entry.full
        return kind === 'image' ? await imageThumbnail(full) : await videoThumbnail(full)
      } catch {
        return null
      }
    })()
  }
  const thumb = await entry.thumb.catch(() => null)
  return thumb ?? entry.full
}

export function removeCachedAttachment(orgId: string, attachmentId: string) {
  const key = keyOf(orgId, attachmentId)
  const entry = cache.get(key)
  if (!entry) return
  cache.delete(key)
  revokeEntry(entry)
}

export function clearAttachmentCache() {
  for (const entry of cache.values()) revokeEntry(entry)
  cache.clear()
}
