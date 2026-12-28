<script setup lang="ts">
import { onMounted, ref } from 'vue'
import QRCode from 'qrcode'
import { invoke } from '@tauri-apps/api/core'
import { save } from '@tauri-apps/plugin-dialog'
import { Download } from 'lucide-vue-next'
import Modal from './Modal.vue'

const props = defineProps<{ identity: string; accountId: string }>()
const emit = defineEmits<{ close: [] }>()

const qr = ref('')
const error = ref('')

onMounted(async () => {
  try {
    qr.value = await QRCode.toDataURL(props.identity, {
      margin: 1,
      width: 300,
      color: { dark: '#211c16', light: '#fffdfa' },
    })
  } catch (e) {
    error.value = String(e)
  }
})

async function download() {
  if (!qr.value) return
  const target = await save({
    title: '保存身份二维码',
    defaultPath: 'yunji-identity.png',
    filters: [{ name: 'PNG', extensions: ['png'] }],
  })
  if (!target) return
  await invoke('save_file', { path: target, data: qr.value.split(',')[1] ?? '' })
}
</script>

<template>
  <Modal title="登录二维码" size="sm" @close="emit('close')">
    <div class="qr-wrap">
      <img v-if="qr" :src="qr" alt="身份二维码" class="qr" />
      <p v-else-if="error" class="error">{{ error }}</p>
      <p v-else class="hint">生成中…</p>
      <span class="mono">{{ accountId.slice(0, 8) }}…{{ accountId.slice(-4) }}</span>
    </div>

    <p class="warn">
      这张二维码等同于身份串：<b>扫码即可获得账号全部权限</b>。<br />
      请勿截图、转发或投屏；用完请立即关闭。
    </p>

    <div class="actions">
      <button class="ghost" :disabled="!qr" @click="download">
        <Download :size="14" /> 保存图片
      </button>
      <button class="primary" @click="emit('close')">完成</button>
    </div>
  </Modal>
</template>

<style scoped>
.qr-wrap {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 8px;
  padding: 10px 0 4px;
}

.qr {
  width: 240px;
  height: 240px;
  border-radius: 12px;
  border: 1px solid var(--border);
  background: #fffdfa;
}

.warn {
  margin: 12px 0 0;
  padding: 10px 12px;
  border-radius: 10px;
  background: #fff6ed;
  border: 1px solid #f6dcc6;
  color: #8a4b17;
  font-size: 12px;
  line-height: 1.75;
}

.actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
  margin-top: 16px;
}

.ghost {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  padding: 8px 14px;
  border-radius: 9px;
  background: var(--bg-soft);
  color: var(--text-soft);
  font-size: 12.5px;
}

.primary {
  padding: 8px 18px;
  border-radius: 9px;
  background: var(--accent);
  color: #fff;
  font-size: 12.5px;
  font-weight: 600;
}

.hint {
  color: var(--text-faint);
  font-size: 12px;
}

.error {
  color: var(--danger);
  font-size: 12px;
}
</style>
