<script setup lang="ts">
import { Download, X } from 'lucide-vue-next'
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { errorMessage } from '../lib/api'
import { humanSize, kindOfAttachment } from '../lib/attachments'
import type { Attachment } from '../lib/types'

const props = defineProps<{
  attachment: Attachment
  resolve: (attachment: Attachment) => Promise<string>
  download: (attachment: Attachment) => void | Promise<void>
}>()
const emit = defineEmits<{ close: [] }>()

const kind = computed(() => props.attachment.kind ?? kindOfAttachment(props.attachment))
const loading = ref(false)
const error = ref('')
const url = ref('')
const textPreview = ref('')
const tooLargeText = ref(false)
const TEXT_PREVIEW_LIMIT = 1024 * 1024

async function load() {
  error.value = ''
  url.value = ''
  textPreview.value = ''
  tooLargeText.value = false
  if (kind.value === 'doc' || kind.value === 'sheet' || kind.value === 'slide' || kind.value === 'file') {
    return
  }
  if (kind.value === 'text' && props.attachment.size > TEXT_PREVIEW_LIMIT) {
    tooLargeText.value = true
    return
  }
  loading.value = true
  try {
    const resolved = await props.resolve(props.attachment)
    url.value = resolved
    if (kind.value === 'text') {
      const response = await fetch(resolved)
      textPreview.value = await response.text()
      if (textPreview.value.length > 200_000) {
        textPreview.value = `${textPreview.value.slice(0, 200_000)}\n\n…（内容较长，已截断预览）`
      }
    }
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    loading.value = false
  }
}

function kindText(): string {
  const labels: Record<string, string> = {
    image: '图片',
    audio: '音频',
    video: '视频',
    pdf: 'PDF 文档',
    text: '文本文件',
    doc: 'Word 文档',
    sheet: '表格',
    slide: '演示文稿',
    file: '文件',
  }
  return labels[kind.value] ?? '文件'
}

function close() {
  emit('close')
}

onMounted(() => void load())
onBeforeUnmount(() => {
  // Blob URL 由 NoteEditor 的附件缓存统一回收，这里只解除引用
  url.value = ''
})
</script>

<template>
  <div class="dlg-overlay" @click.self="close">
    <div class="dlg dlg-lg preview-dlg">
      <div class="dlg-head">
        <h3 class="dlg-title">{{ attachment.name }}</h3>
        <button class="dlg-close" title="关闭" @click="close"><X :size="16" /></button>
      </div>

      <p class="preview-meta">{{ kindText() }} · {{ humanSize(attachment.size) }}</p>

      <p v-if="loading" class="hint">正在解密加载…</p>
      <div v-else-if="error" class="preview-error">
        <p>{{ error }}</p>
        <button class="mini-btn" @click="load">重试</button>
      </div>
      <p v-else-if="tooLargeText" class="hint">文本文件较大（超过 1 MB），请保存到本地后查看。</p>
      <iframe v-else-if="kind === 'pdf' && url" :src="url" class="preview-pdf" title="PDF 预览" />
      <pre v-else-if="kind === 'text' && url" class="preview-text">{{ textPreview || '（空文件）' }}</pre>
      <img v-else-if="kind === 'image' && url" :src="url" class="preview-image" :alt="attachment.name" />
      <audio v-else-if="kind === 'audio' && url" :src="url" controls class="preview-audio" />
      <video v-else-if="kind === 'video' && url" :src="url" controls class="preview-video" />
      <div v-else class="preview-unsupported">
        <p>此类文件暂不支持内置预览，可保存到本地后用系统应用打开。</p>
      </div>

      <div class="preview-foot">
        <span class="hint-inline">附件已端到端加密，仅在本地解密显示</span>
        <button class="mini-btn primary" @click="download(attachment)">
          <Download :size="13" /> 保存到本地
        </button>
      </div>
    </div>
  </div>
</template>

<style scoped>
.preview-dlg {
  width: min(900px, 92vw);
}

.preview-meta {
  margin: -6px 0 10px;
  font-size: 11.5px;
  color: var(--text-faint);
}

.preview-image {
  display: block;
  max-width: 100%;
  max-height: 68vh;
  margin: 0 auto;
  border-radius: 10px;
  background: var(--bg-soft);
}

.preview-pdf {
  width: 100%;
  height: 68vh;
  border: 1px solid var(--border);
  border-radius: 10px;
  background: #fff;
}

.preview-text {
  max-height: 62vh;
  overflow: auto;
  margin: 0;
  padding: 12px;
  border: 1px solid var(--border);
  border-radius: 10px;
  background: var(--bg-soft);
  font-size: 12.5px;
  line-height: 1.65;
  white-space: pre-wrap;
  word-break: break-word;
}

.preview-audio {
  width: 100%;
  margin: 20px 0;
}

.preview-video {
  display: block;
  width: 100%;
  max-height: 66vh;
  border-radius: 10px;
  background: #000;
}

.preview-unsupported,
.preview-error {
  padding: 28px 16px;
  border: 1px dashed var(--border);
  border-radius: 10px;
  text-align: center;
  color: var(--text-soft);
  font-size: 13px;
}

.preview-error {
  color: var(--danger);
}

.preview-foot {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  margin-top: 14px;
  padding-top: 12px;
  border-top: 1px solid var(--border);
}

.hint-inline {
  font-size: 11.5px;
  color: var(--text-faint);
}

.mini-btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 5px 11px;
  border-radius: 8px;
  font-size: 12px;
  color: var(--text-soft);
  background: var(--bg-soft);
}

.mini-btn:hover {
  background: var(--bg-hover);
  color: var(--text);
}

.mini-btn.primary {
  background: var(--accent);
  color: #fff;
}

.hint {
  color: var(--text-faint);
  font-size: 12.5px;
  padding: 20px 0;
}
</style>
