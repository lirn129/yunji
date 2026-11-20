<script setup lang="ts">
import Modal from './Modal.vue'

defineProps<{ mac: boolean }>()
const emit = defineEmits<{ close: [] }>()

const groups = [
  {
    title: '全局',
    items: [
      { keys: ['mod', 'N'], label: '新建笔记' },
      { keys: ['mod', 'Shift', 'N'], label: '新建待办' },
      { keys: ['mod', 'K'], label: '搜索当前组织' },
      { keys: ['?'], label: '打开快捷键帮助' },
      { keys: ['Esc'], label: '关闭弹窗' },
    ],
  },
  {
    title: '视图切换',
    items: [
      { keys: ['mod', '1'], label: '我的待办' },
      { keys: ['mod', '2'], label: '提醒中心' },
      { keys: ['mod', '3'], label: '当前组织' },
    ],
  },
]
</script>

<template>
  <Modal title="快捷键" size="sm" @close="emit('close')">
    <div v-for="group in groups" :key="group.title" class="group">
      <div class="group-title">{{ group.title }}</div>
      <div v-for="item in group.items" :key="item.label" class="row">
        <span class="label">{{ item.label }}</span>
        <span class="keys">
          <kbd v-for="key in item.keys" :key="key">{{ key === 'mod' ? (mac ? '⌘' : 'Ctrl') : key }}</kbd>
        </span>
      </div>
    </div>
    <p class="hint">在输入框中输入文字时，单字符快捷键不会触发。</p>
  </Modal>
</template>

<style scoped>
.group {
  padding: 10px 0;
  border-top: 1px solid var(--border);
}

.group:first-of-type {
  border-top: none;
  padding-top: 2px;
}

.group-title {
  font-size: 11px;
  letter-spacing: 1px;
  text-transform: uppercase;
  color: var(--text-faint);
  margin-bottom: 6px;
}

.row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 5px 0;
  font-size: 12.5px;
}

.keys {
  display: flex;
  gap: 4px;
}

kbd {
  font-family: var(--font-mono);
  font-size: 11px;
  color: var(--text-soft);
  background: var(--bg-soft);
  border: 1px solid var(--border);
  border-bottom-width: 2px;
  border-radius: 5px;
  padding: 1px 6px;
  min-width: 22px;
  text-align: center;
}

.hint {
  margin: 10px 0 0;
  font-size: 11.5px;
  color: var(--text-faint);
}
</style>
