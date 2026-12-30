<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { Crepe } from '@milkdown/crepe'
import { editorViewCtx, editorViewOptionsCtx } from '@milkdown/kit/core'
import { TextSelection } from '@milkdown/kit/prose/state'
import type { Node as ProseNode, Slice } from '@milkdown/kit/prose/model'
import type { EditorView, NodeView } from '@milkdown/kit/prose/view'
import { $nodeSchema, $remark, $view } from '@milkdown/kit/utils'
import { openUrl } from '@tauri-apps/plugin-opener'
import { sliceToPlainText } from '../lib/plainText'
import {
  attachmentRef,
  humanSize,
  kindOfAttachment,
  parseAttachmentRef,
} from '../lib/attachments'
import { transformYunjiFiles, type MdNode } from '../lib/markdownAttachments'
import type { Attachment } from '../lib/types'
import '@milkdown/crepe/theme/common/style.css'
import '@milkdown/crepe/theme/frame.css'

const props = defineProps<{
  modelValue: string
  readonly?: boolean
  attachments?: Attachment[]
  lookupAttachment?: (id: string) => Attachment | undefined
  resolveAttachment?: (attachment: Attachment) => Promise<string>
  openAttachment?: (attachment: Attachment) => void
  downloadAttachment?: (attachment: Attachment) => void
  uploadImage?: (file: File) => Promise<string>
}>()

const emit = defineEmits<{
  'update:modelValue': [value: string]
  'request-unlock': []
}>()

const root = ref<HTMLElement | null>(null)
let crepe: Crepe | null = null
let armed = false

interface FileNodeConfig {
  getAttachment: (id: string) => Attachment | undefined
  resolveAttachment: (attachment: Attachment) => Promise<string>
  openAttachment: (attachment: Attachment) => void
  downloadAttachment: (attachment: Attachment) => void
}

function makeButton(label: string, className: string, onClick: () => void): HTMLButtonElement {
  const button = document.createElement('button')
  button.type = 'button'
  button.className = className
  button.textContent = label
  button.addEventListener('click', (event) => {
    event.preventDefault()
    event.stopPropagation()
    onClick()
  })
  button.addEventListener('mousedown', (event) => event.stopPropagation())
  return button
}

function createFileNodeView(config: FileNodeConfig) {
  return (initialNode: ProseNode, _view: EditorView, _getPos: () => number | undefined): NodeView => {
    let currentNode = initialNode
    let disposed = false
    let renderToken = 0

    const dom = document.createElement('div')
    dom.className = 'yunji-file-block'
    dom.contentEditable = 'false'
    dom.dataset.id = String(initialNode.attrs.id ?? '')
    dom.addEventListener('mousedown', (event) => {
      const target = event.target as HTMLElement | null
      if (target?.closest('button, audio, video, img')) event.stopPropagation()
    })

    function renderCard(attachment: Attachment) {
      const kind = attachment.kind ?? kindOfAttachment(attachment)
      const card = document.createElement('div')
      card.className = `yunji-file-card kind-${kind}`

      const icon = document.createElement('span')
      icon.className = 'yunji-file-icon'
      const dot = attachment.name.lastIndexOf('.')
      icon.textContent = kind === 'image' ? '🖼' : kind === 'audio' ? '♫' : kind === 'video' ? '▶' : kind === 'pdf' ? 'PDF' : dot > 0 ? attachment.name.slice(dot + 1).toUpperCase().slice(0, 4) : 'FILE'

      const main = document.createElement('span')
      main.className = 'yunji-file-main'
      const name = document.createElement('span')
      name.className = 'yunji-file-name'
      name.textContent = attachment.name || '未命名附件'
      const meta = document.createElement('span')
      meta.className = 'yunji-file-meta'
      meta.textContent = `${kindLabel(kind)} · ${humanSize(attachment.size)}`
      main.append(name, meta)

      const actions = document.createElement('span')
      actions.className = 'yunji-file-actions'
      actions.append(
        makeButton('预览', 'yunji-file-btn primary', () => config.openAttachment(attachment)),
        makeButton('保存', 'yunji-file-btn', () => config.downloadAttachment(attachment)),
      )

      card.append(icon, main, actions)
      dom.replaceChildren(card)
    }

    function renderMedia(kind: 'image' | 'audio' | 'video', attachment: Attachment, url: string) {
      const wrap = document.createElement('div')
      wrap.className = `yunji-media kind-${kind}`
      if (kind === 'image') {
        const img = document.createElement('img')
        img.className = 'yunji-inline-image'
        img.src = url
        img.alt = attachment.name
        img.title = `${attachment.name}（点击放大）`
        img.addEventListener('click', () => config.openAttachment(attachment))
        wrap.append(img)
      } else if (kind === 'audio') {
        const audio = document.createElement('audio')
        audio.controls = true
        audio.preload = 'metadata'
        audio.src = url
        wrap.append(audio)
      } else {
        const video = document.createElement('video')
        video.controls = true
        video.preload = 'metadata'
        video.src = url
        wrap.append(video)
      }
      const caption = document.createElement('div')
      caption.className = 'yunji-file-caption'
      const text = document.createElement('span')
      text.textContent = `${attachment.name} · ${humanSize(attachment.size)}`
      const actions = document.createElement('span')
      actions.className = 'yunji-file-actions'
      actions.append(
        makeButton('保存', 'yunji-file-btn', () => config.downloadAttachment(attachment)),
      )
      caption.append(text, actions)
      wrap.append(caption)
      dom.replaceChildren(wrap)
    }

    async function render() {
      const token = ++renderToken
      const id = String(currentNode.attrs.id ?? '')
      const attachment = config.getAttachment(id)
      dom.dataset.id = id
      dom.classList.remove('missing', 'loading')
      if (!attachment) {
        dom.classList.add('missing')
        const missing = document.createElement('div')
        missing.className = 'yunji-file-missing'
        missing.textContent = `附件不存在或已被移除（${String(currentNode.attrs.label || id)}）`
        dom.replaceChildren(missing)
        return
      }
      const kind = attachment.kind ?? kindOfAttachment(attachment)
      if (kind === 'image' || kind === 'audio' || kind === 'video') {
        dom.classList.add('loading')
        const loading = document.createElement('div')
        loading.className = 'yunji-file-loading'
        loading.textContent = `正在解密 ${attachment.name}…`
        dom.replaceChildren(loading)
        try {
          const url = await config.resolveAttachment(attachment)
          if (disposed || token !== renderToken) return
          renderMedia(kind, attachment, url)
        } catch (error) {
          if (disposed || token !== renderToken) return
          dom.classList.remove('loading')
          dom.classList.add('missing')
          const failed = document.createElement('div')
          failed.className = 'yunji-file-missing'
          failed.textContent = `无法读取附件「${attachment.name}」`
          failed.append(
            makeButton('重试', 'yunji-file-btn', () => void render()),
          )
          dom.replaceChildren(failed)
          void error
        }
      } else {
        renderCard(attachment)
      }
    }

    void render()
    return {
      dom,
      update: (node: ProseNode) => {
        if (node.type !== initialNode.type) return false
        const changed = node.attrs.id !== currentNode.attrs.id || node.attrs.label !== currentNode.attrs.label
        currentNode = node
        if (changed) void render()
        return true
      },
      destroy: () => {
        disposed = true
        dom.remove()
      },
    }
  }
}

function kindLabel(kind: string): string {
  const labels: Record<string, string> = {
    pdf: 'PDF 文档',
    text: '文本',
    doc: 'Word 文档',
    sheet: '表格',
    slide: '演示文稿',
    file: '文件',
    image: '图片',
    audio: '音频',
    video: '视频',
  }
  return labels[kind] ?? '文件'
}

function createYunjiFilePlugins(config: FileNodeConfig) {
  const schema = $nodeSchema('yunji-file', () => ({
    inline: false,
    group: 'block',
    atom: true,
    selectable: true,
    draggable: true,
    isolating: true,
    attrs: {
      id: { default: '' },
      label: { default: '' },
    },
    parseDOM: [
      {
        tag: 'div[data-yunji-file]',
        getAttrs: (dom) => ({
          id: (dom as HTMLElement).getAttribute('data-id') || '',
          label: (dom as HTMLElement).getAttribute('data-label') || '',
        }),
      },
    ],
    toDOM: (node) => [
      'div',
      { 'data-yunji-file': '', 'data-id': node.attrs.id, 'data-label': node.attrs.label },
    ],
    parseMarkdown: {
      match: ({ type }) => type === 'yunji-file',
      runner: (state, node, type) => {
        state.addNode(type, {
          id: String(node.id ?? ''),
          label: String(node.label ?? ''),
        })
      },
    },
    toMarkdown: {
      match: (node) => node.type.name === 'yunji-file',
      runner: (state, node) => {
        state.openNode('paragraph')
        state.addNode('image', undefined, undefined, {
          url: attachmentRef(String(node.attrs.id)),
          alt: String(node.attrs.label || '附件'),
          title: '',
        })
        state.closeNode()
      },
    },
  }))
  const remark = $remark('yunji-file-remark', () => () => (tree: unknown) => {
    transformYunjiFiles(tree as MdNode)
  })
  const view = $view(schema.node, () => createFileNodeView(config))
  return [remark, schema, view]
}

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
  if (href.startsWith('yunji://file/')) {
    const id = parseAttachmentRef(href)
    const attachment = props.attachments?.find((item) => item.id === id)
    if (attachment) props.openAttachment?.(attachment)
    return
  }
  if (/^https?:\/\//i.test(href)) void openUrl(href)
}

function onPointerDown() {
  if (props.readonly) armed = true
}

function onWindowPointerDown(event: PointerEvent) {
  const target = event.target as Node | null
  if (root.value && target && !root.value.contains(target)) armed = false
}

function findAttachment(id: string): Attachment | undefined {
  return props.lookupAttachment?.(id) ?? props.attachments?.find((item) => item.id === id)
}

/** 在光标所在段落之后插入一个文件块。 */
function insertAttachment(id: string, label: string) {
  if (!crepe || props.readonly) return
  crepe.editor.action((ctx) => {
    const view = ctx.get(editorViewCtx)
    const nodeType = view.state.schema.nodes['yunji-file']
    const paragraphType = view.state.schema.nodes.paragraph
    if (!nodeType || !paragraphType) return
    const node = nodeType.create({ id, label })
    const selection = view.state.selection
    const from = selection.$from
    let pos = view.state.doc.content.size
    if (from.depth >= 1) pos = from.after(1)
    const tr = view.state.tr
      .insert(pos, node)
      .insert(pos + node.nodeSize, paragraphType.create())
    tr.setSelection(TextSelection.create(tr.doc, pos + node.nodeSize + 1))
    view.dispatch(tr.scrollIntoView())
    view.focus()
  })
}

/** 删除正文中指向某个附件的文件块（用于附件移除时同步清理正文）。 */
function removeAttachment(id: string) {
  if (!crepe || props.readonly) return
  crepe.editor.action((ctx) => {
    const view = ctx.get(editorViewCtx)
    const ranges: Array<[number, number]> = []
    view.state.doc.descendants((node, pos) => {
      if (node.type.name === 'yunji-file' && String(node.attrs.id) === id) {
        ranges.push([pos, pos + node.nodeSize])
      }
    })
    if (ranges.length === 0) return
    const tr = view.state.tr
    for (const [from, to] of ranges.reverse()) tr.delete(from, to)
    view.dispatch(tr)
  })
}

defineExpose({ insertAttachment, removeAttachment })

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
      [Crepe.Feature.ImageBlock]: {
        onUpload: (file: File) => {
          if (!props.uploadImage) return Promise.reject(new Error('当前不支持上传图片'))
          return props.uploadImage(file)
        },
        proxyDomURL: (url: string) => {
          if (!url.startsWith('yunji://file/')) return url
          const id = parseAttachmentRef(url)
          const attachment = id ? findAttachment(id) : undefined
          if (!attachment || !props.resolveAttachment) return url
          return props.resolveAttachment(attachment).catch(() => url)
        },
      },
    },
  })

  const fileConfig: FileNodeConfig = {
    getAttachment: (id) => findAttachment(id),
    resolveAttachment: (attachment) => {
      if (!props.resolveAttachment) return Promise.reject(new Error('缺少附件解析器'))
      return props.resolveAttachment(attachment)
    },
    openAttachment: (attachment) => props.openAttachment?.(attachment),
    downloadAttachment: (attachment) => props.downloadAttachment?.(attachment),
  }
  for (const plugin of createYunjiFilePlugins(fileConfig)) {
    crepe.editor.use(plugin)
  }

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

/* ---------- 正文内嵌附件块 ---------- */
.md-body :deep(.yunji-file-block) {
  margin: 10px 0;
  max-width: 100%;
  user-select: none;
}

.md-body :deep(.yunji-file-block.missing),
.md-body :deep(.yunji-file-block.loading) {
  border: 1px dashed var(--border);
  border-radius: 10px;
  padding: 10px 12px;
  background: var(--bg-soft);
}

.md-body :deep(.yunji-file-loading),
.md-body :deep(.yunji-file-missing) {
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: 12px;
  color: var(--text-faint);
}

.md-body :deep(.yunji-media) {
  margin: 0;
  border: 1px solid var(--border);
  border-radius: 12px;
  background: var(--bg-soft);
  overflow: hidden;
}

.md-body :deep(.yunji-inline-image) {
  display: block;
  max-width: 100%;
  max-height: 520px;
  object-fit: contain;
  cursor: zoom-in;
  background: var(--bg-inset);
}

.md-body :deep(.yunji-media audio),
.md-body :deep(.yunji-media video) {
  display: block;
  width: 100%;
  max-height: 520px;
  background: #000;
}

.md-body :deep(.yunji-media audio) {
  height: 42px;
  background: var(--bg-soft);
  padding: 4px 8px;
}

.md-body :deep(.yunji-file-caption) {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  padding: 6px 10px;
  border-top: 1px solid var(--border);
  font-size: 11.5px;
  color: var(--text-faint);
}

.md-body :deep(.yunji-file-card) {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 10px 12px;
  border: 1px solid var(--border);
  border-radius: 12px;
  background: var(--bg-soft);
}

.md-body :deep(.yunji-file-card:hover) {
  border-color: var(--accent);
  background: var(--bg-panel);
}

.md-body :deep(.yunji-file-icon) {
  width: 38px;
  height: 38px;
  display: grid;
  place-items: center;
  border-radius: 10px;
  background: var(--accent-soft);
  color: var(--accent-strong);
  font-size: 11px;
  font-weight: 700;
  flex-shrink: 0;
  letter-spacing: 0.3px;
}

.md-body :deep(.yunji-file-main) {
  display: flex;
  flex-direction: column;
  min-width: 0;
  flex: 1;
}

.md-body :deep(.yunji-file-name) {
  font-size: 13px;
  font-weight: 600;
  color: var(--text);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.md-body :deep(.yunji-file-meta) {
  margin-top: 2px;
  font-size: 11px;
  color: var(--text-faint);
}

.md-body :deep(.yunji-file-actions) {
  display: flex;
  align-items: center;
  gap: 4px;
  flex-shrink: 0;
}

.md-body :deep(.yunji-file-btn) {
  padding: 4px 9px;
  border-radius: 7px;
  font-size: 11.5px;
  color: var(--text-soft);
  background: var(--bg-panel);
  border: 1px solid var(--border);
}

.md-body :deep(.yunji-file-btn:hover) {
  color: var(--text);
  background: var(--bg-hover);
}

.md-body :deep(.yunji-file-btn.primary) {
  color: var(--accent);
  border-color: transparent;
  background: var(--accent-soft);
  font-weight: 600;
}

@media (max-width: 640px) {
  .md-body :deep(.yunji-file-card) {
    flex-wrap: wrap;
  }
  .md-body :deep(.yunji-file-actions) {
    width: 100%;
    justify-content: flex-end;
  }
}
</style>
