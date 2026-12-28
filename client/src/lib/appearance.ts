import { ref } from 'vue'

export type Accent = 'orange' | 'green' | 'indigo' | 'graphite'
export type Density = 'comfortable' | 'compact'

export const ACCENTS: Array<{ value: Accent; label: string; color: string }> = [
  { value: 'orange', label: '暖橙', color: '#e2621b' },
  { value: 'green', label: '墨绿', color: '#2f7d5a' },
  { value: 'indigo', label: '靛蓝', color: '#4f5fd5' },
  { value: 'graphite', label: '石墨', color: '#3d3831' },
]

interface AppearancePrefs {
  accent: Accent
  density: Density
}

const KEY = 'yunji.appearance'

function load(): AppearancePrefs {
  try {
    const parsed = JSON.parse(localStorage.getItem(KEY) ?? '{}') as Partial<AppearancePrefs>
    return {
      accent: ACCENTS.some((a) => a.value === parsed.accent) ? (parsed.accent as Accent) : 'orange',
      density: parsed.density === 'compact' ? 'compact' : 'comfortable',
    }
  } catch {
    return { accent: 'orange', density: 'comfortable' }
  }
}

export const prefs = ref<AppearancePrefs>(load())

function apply() {
  const root = document.documentElement
  root.dataset.accent = prefs.value.accent
  root.dataset.density = prefs.value.density
}

function persist() {
  localStorage.setItem(KEY, JSON.stringify(prefs.value))
  apply()
}

export function setAccent(accent: Accent) {
  prefs.value.accent = accent
  persist()
}

export function setDensity(density: Density) {
  prefs.value.density = density
  persist()
}

export function initAppearance() {
  apply()
}
