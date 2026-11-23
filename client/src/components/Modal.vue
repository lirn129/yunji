<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue'
import { X } from 'lucide-vue-next'

withDefaults(defineProps<{ title: string; size?: 'sm' | 'md' | 'lg' }>(), { size: 'md' })
const emit = defineEmits<{ close: [] }>()

const dialog = ref<HTMLElement | null>(null)
let previous: HTMLElement | null = null

function onKeydown(event: KeyboardEvent) {
  if (event.key === 'Escape') {
    event.stopPropagation()
    emit('close')
    return
  }
  if (event.key !== 'Tab' || !dialog.value) return

  const focusables = Array.from(
    dialog.value.querySelectorAll<HTMLElement>(
      'button:not(:disabled), [href], input:not(:disabled), textarea:not(:disabled), select:not(:disabled), [tabindex]:not([tabindex="-1"])',
    ),
  ).filter((el) => el.offsetParent !== null)

  if (focusables.length === 0) return
  const first = focusables[0]
  const last = focusables[focusables.length - 1]

  if (event.shiftKey && document.activeElement === first) {
    event.preventDefault()
    last.focus()
  } else if (!event.shiftKey && document.activeElement === last) {
    event.preventDefault()
    first.focus()
  }
}

onMounted(() => {
  previous = document.activeElement as HTMLElement | null
  // 触屏设备不自动聚焦输入框，否则一打开设置/成员弹窗就会弹出键盘
  const coarse = window.matchMedia('(pointer: coarse)').matches
  const target = coarse
    ? dialog.value
    : dialog.value?.querySelector<HTMLElement>('input, textarea, select') ?? dialog.value
  target?.focus()
  window.addEventListener('keydown', onKeydown, true)
})

onBeforeUnmount(() => {
  window.removeEventListener('keydown', onKeydown, true)
  previous?.focus?.()
})
</script>

<template>
  <div class="dlg-overlay" @click.self="emit('close')">
    <div
      ref="dialog"
      class="dlg"
      :class="`dlg-${size}`"
      role="dialog"
      aria-modal="true"
      :aria-label="title"
      tabindex="-1"
    >
      <div class="dlg-head">
        <h3 class="dlg-title">{{ title }}</h3>
        <button class="dlg-close" title="关闭" @click="emit('close')">
          <X :size="16" />
        </button>
      </div>
      <slot />
    </div>
  </div>
</template>
