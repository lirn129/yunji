import { isPermissionGranted, requestPermission, sendNotification } from '@tauri-apps/plugin-notification'
import type { TodoView } from './types'

const NOTIFIED_KEY = 'knot.notified'

function loadNotified(): Set<string> {
  try {
    const raw = localStorage.getItem(NOTIFIED_KEY)
    return new Set<string>(raw ? (JSON.parse(raw) as string[]) : [])
  } catch {
    return new Set<string>()
  }
}

function saveNotified(set: Set<string>) {
  // 只保留最近 500 条，避免无限增长
  const list = Array.from(set).slice(-500)
  localStorage.setItem(NOTIFIED_KEY, JSON.stringify(list))
}

let permission: boolean | null = null

export async function ensureNotificationPermission(): Promise<boolean> {
  if (permission !== null) return permission
  try {
    permission = await isPermissionGranted()
    if (!permission) permission = (await requestPermission()) === 'granted'
  } catch {
    permission = false
  }
  return permission
}

/**
 * 找出刚到期且未提醒过的待办，发系统通知。
 * 返回本次提醒的条目，供 UI 弹提示。
 */
export async function fireDueReminders(todos: TodoView[]): Promise<TodoView[]> {
  const now = Date.now()
  const notified = loadNotified()
  const due = todos.filter((t) => !t.entry.done && t.dueTs !== null && t.dueTs <= now)

  const fresh = due.filter((t) => !notified.has(`${t.itemId}:${t.entry.id}:${t.entry.due}`))
  if (fresh.length === 0) return []

  const allowed = await ensureNotificationPermission()
  for (const todo of fresh) {
    notified.add(`${todo.itemId}:${todo.entry.id}:${todo.entry.due}`)
    if (!allowed) continue
    try {
      sendNotification({
        title: `⏰ ${todo.entry.text || '待办到期'}`,
        body: `${todo.orgName} · ${todo.itemTitle || '待办清单'}`,
      })
    } catch {
      // 开发模式下未打包的 macOS 应用可能没有通知权限，忽略
    }
  }
  saveNotified(notified)
  return fresh
}

export function resetReminderMemory() {
  localStorage.removeItem(NOTIFIED_KEY)
}
