export type Repeat = 'none' | 'daily' | 'weekdays' | 'weekly' | 'monthly'

export const REPEAT_OPTIONS: Array<{ value: Repeat; label: string }> = [
  { value: 'none', label: '不重复' },
  { value: 'daily', label: '每天' },
  { value: 'weekdays', label: '工作日' },
  { value: 'weekly', label: '每周' },
  { value: 'monthly', label: '每月' },
]

export function normalizeRepeat(value?: string | null): Repeat {
  return value === 'daily' || value === 'weekdays' || value === 'weekly' || value === 'monthly'
    ? value
    : 'none'
}

export function toLocalInput(date: Date): string {
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(
    date.getHours(),
  )}:${pad(date.getMinutes())}`
}

/**
 * 计算下一次到期时间：以「当前到期时间」为基准，若已过期则以现在为基准。
 * 返回 datetime-local 字符串。
 */
export function nextOccurrence(due: string | null | undefined, repeat: Repeat): string {
  if (repeat === 'none') return due ?? ''

  const now = new Date()
  let base = due ? new Date(due) : now
  if (Number.isNaN(base.getTime()) || base.getTime() <= now.getTime()) base = now

  const next = new Date(base)
  switch (repeat) {
    case 'daily':
      next.setDate(next.getDate() + 1)
      break
    case 'weekdays':
      do {
        next.setDate(next.getDate() + 1)
      } while (next.getDay() === 0 || next.getDay() === 6)
      break
    case 'weekly':
      next.setDate(next.getDate() + 7)
      break
    case 'monthly':
      next.setMonth(next.getMonth() + 1)
      break
  }
  return toLocalInput(next)
}
