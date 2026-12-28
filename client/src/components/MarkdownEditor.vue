<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { Crepe } from '@milkdown/crepe'
import { editorViewOptionsCtx } from '@milkdown/kit/core'
import type { Slice } from '@milkdown/kit/prose/model'
import { openUrl } from '@tauri-apps/plugin-opener'
import { sliceToPlainText } from '../lib/plainText'
import '@milkdown/crepe/theme/common/style.css'
import '@milkdown/crepe/theme/frame.css'

const props = defineProps<{
  modelValue: string
  readonly?: boolean
}>()

const emit = defineEmits<{
  'update:modelValue': [value: string]
  'request-unlock': []
}>()

const root = ref<HTMLElement | null>(null)
let crepe: Crepe | null = null
let armed = false

function isModifyKey(event: KeyboardEvent): boolean {
  if (event.metaKey || event.ctrlKey) {
    // 允许复制/全选/查找；只拦截粘贴与剪切
    return ['v', 'x'].includes(event.key.toLowerCase())
  }
  return event.key.length === 1 || ['Backspace', 'Delete', 'Enter'].includes(event.key)
}

/** 锁定状态下：先允许点选/复制，之后一旦按键修改才提示解锁。 */
function onWindowKeydown(event: KeyboardEvent) {
  if (!props.readonly || !armed) return
  if (!isModifyKey(event)) return
  event.preventDefault()
  event.stopPropagation()
  armed = false
  emit('request-unlock')
}

/** 拦截链接点击：用系统浏览器打开，避免 WebView 被导航走。 */
function onClick(event: MouseEvent) {
  const anchor = (event.target as HTMLElement | null)?.closest?.('a')
  if (!anchor) return
  const href = anchor.getAttribute('href')
  if (!href) return
  event.preventDefault()
  if (/^https?:\/\//i.test(href)) void openUrl(href)
}

function onPointerDown() {
  if (props.readonly) armed = true
}

function onWindowPointerDown(event: PointerEvent) {
  const target = event.target as Node | null
  if (root.value && target && !root.value.contains(target)) armed = false
}

onMounted(async () => {
  if (!root.value) return

  crepe = new Crepe({
    root: root.value,
    defaultValue: props.modelValue || '',
    features: {
      [Crepe.Feature.AI]: false,
    },
    featureConfigs: {
      [Crepe.Feature.Placeholder]: {
        text: '开始写点什么…输入 # 加空格就是标题',
        mode: 'block',
      },
    },
  })

  // 复制时写入剪贴板的纯文本按文档结构提取，避免带出 Markdown 标记
  crepe.editor.config((ctx) => {
    ctx.update(editorViewOptionsCtx, (prev) => ({
      ...prev,
      clipboardTextSerializer: (slice: Slice) => sliceToPlainText(slice),
    }))
  })

  crepe.on((listener) => {
    listener.markdownUpdated((_ctx, markdown) => {
      if (markdown === props.modelValue) return
      emit('update:modelValue', markdown)
    })
  })

  await crepe.create()
  crepe.setReadonly(Boolean(props.readonly))

  window.addEventListener('keydown', onWindowKeydown, true)
  window.addEventListener('pointerdown', onWindowPointerDown, true)
})

watch(
  () => props.readonly,
  (value) => {
    crepe?.setReadonly(Boolean(value))
    armed = false
  },
)

onBeforeUnmount(() => {
  window.removeEventListener('keydown', onWindowKeydown, true)
  window.removeEventListener('pointerdown', onWindowPointerDown, true)
  void crepe?.destroy()
  crepe = null
})
</script>

<template>
  <div
    ref="root"
    class="md-body"
    :class="{ locked: readonly }"
    @pointerdown="onPointerDown"
    @click="onClick"
  />
</template>

<style scoped>
.md-body {
  flex: 1;
  min-height: 0;
  overflow: auto;
  padding: 2px 0 8px;
}

.md-body :deep(.milkdown) {
  min-height: 100%;
  background: transparent;
  --crepe-color-background: transparent;
  --crepe-color-on-background: var(--text);
  --crepe-color-surface: var(--bg-soft);
  --crepe-color-surface-low: var(--bg-soft);
  --crepe-color-on-surface: var(--text);
  --crepe-color-on-surface-variant: var(--text-soft);
  --crepe-color-outline: var(--border);
  --crepe-color-primary: var(--accent);
  --crepe-color-secondary: var(--bg-hover);
  --crepe-color-on-secondary: var(--text);
  --crepe-color-hover: var(--bg-hover);
  --crepe-color-selected: var(--accent-soft);
  --crepe-color-inline-code: #e11d48;
  --crepe-color-inline-area: var(--bg-soft);
  --crepe-base-font-size: 15px;
}

.md-body :deep(.milkdown .ProseMirror) {
  padding: 0 0 32px;
  outline: none;
  caret-color: var(--accent);
}

.md-body :deep(.milkdown .ProseMirror h1) {
  font-size: 1.75em;
}

.md-body :deep(.milkdown .ProseMirror h2) {
  font-size: 1.42em;
}

.md-body :deep(.milkdown .ProseMirror h3) {
  font-size: 1.2em;
}

.md-body :deep(.milkdown .ProseMirror a) {
  color: var(--accent);
}

.md-body :deep(.milkdown .ProseMirror blockquote) {
  border-left: 3px solid var(--border);
  color: var(--text-soft);
}

.md-body.locked :deep(.milkdown .milkdown-toolbar) {
  display: none;
}
</style>
