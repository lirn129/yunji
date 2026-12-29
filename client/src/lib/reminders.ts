import { isPermissionGranted, requestPermission, sendNotification } from '@tauri-apps/plugin-notification'
import type { TodoView } from './types'

const NOTIFIED_KEY = 'yunji.notified'
const LOG_KEY = 'yunji.reminderLog'

export interface ReminderLogEntry {
  id: string
  itemId: string
  entryId: string
  orgId: string
  orgName: string
  itemTitle: string
  text: string
  due: string
  firedAt: string
}

function loadNotified(): Set<string> {
  try {
    const raw = localStorage.getItem(NOTIFIED_KEY)
    return new Set<string>(raw ? (JSON.parse(raw) as string[]) : [])
  } catch {
    return new Set<string>()
  }
}

function saveNotified(set: Set<string>) {
  const list = Array.from(set).slice(-500)
  localStorage.setItem(NOTIFIED_KEY, JSON.stringify(list))
}

function notifiedKey(todo: TodoView): string {
  return `${todo.itemId}:${todo.entry.id}:${todo.entry.due}`
}

export function forgetNotified(itemId: string, entryId: string, due: string) {
  const set = loadNotified()
  set.delete(`${itemId}:${entryId}:${due}`)
  saveNotified(set)
}

export function loadReminderLog(): ReminderLogEntry[] {
  try {
    const raw = localStorage.getItem(LOG_KEY)
    return raw ? (JSON.parse(raw) as ReminderLogEntry[]) : []
  } catch {
    return []
  }
}

export function appendReminderLog(entries: ReminderLogEntry[]) {
  if (entries.length === 0) return
  const log = [...entries, ...loadReminderLog()].slice(0, 200)
  localStorage.setItem(LOG_KEY, JSON.stringify(log))
}

export function saveReminderLog(entries: ReminderLogEntry[]) {
  localStorage.setItem(LOG_KEY, JSON.stringify(entries.slice(0, 200)))
}

export function clearReminderLog() {
  localStorage.removeItem(LOG_KEY)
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

/** 发送本地系统通知（桌面托盘 / 移动端前台）；无权限时静默跳过。 */
export async function notifyLocal(title: string, body: string): Promise<void> {
  if (!(await ensureNotificationPermission())) return
  try {
    sendNotification({ title, body })
  } catch {
    // 未打包的 macOS 等环境可能没有通知权限
  }
}

/**
 * 找出刚到期且未提醒过的待办：发系统通知 + 写入提醒中心日志。
 */
export async function fireDueReminders(
  todos: TodoView[],
  meAccountId = '',
): Promise<ReminderLogEntry[]> {
  const now = Date.now()
  const notified = loadNotified()
  // 有负责人时只提醒负责人；未指派的待办保持原有行为
  const due = todos.filter(
    (t) =>
      !t.entry.done &&
      t.dueTs !== null &&
      t.dueTs <= now &&
      (!t.entry.assignee || !meAccountId || t.entry.assignee === meAccountId),
  )

  const fresh = due.filter((t) => !notified.has(notifiedKey(t)))
  if (fresh.length === 0) return []

  const allowed = await ensureNotificationPermission()
  const logged: ReminderLogEntry[] = []

  for (const todo of fresh) {
    notified.add(notifiedKey(todo))
    logged.push({
      id: crypto.randomUUID(),
      itemId: todo.itemId,
      entryId: todo.entry.id,
      orgId: todo.orgId,
      orgName: todo.orgName,
      itemTitle: todo.itemTitle,
      text: todo.entry.text,
      due: todo.entry.due ?? '',
      firedAt: new Date().toISOString(),
    })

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
  appendReminderLog(logged)
  return logged
}

export function resetReminderMemory() {
  localStorage.removeItem(NOTIFIED_KEY)
}
