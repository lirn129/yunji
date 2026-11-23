<script setup lang="ts">
import { X } from 'lucide-vue-next'

export interface SheetAction {
  key: string
  label: string
  hint?: string
  danger?: boolean
  disabled?: boolean
}

defineProps<{ title?: string; actions: SheetAction[] }>()
const emit = defineEmits<{ close: []; select: [key: string] }>()
</script>

<template>
  <div class="sheet-overlay" @click.self="emit('close')">
    <div class="sheet">
      <div class="sheet-head">
        <span class="sheet-title">{{ title || '操作' }}</span>
        <button class="sheet-close" title="关闭" @click="emit('close')"><X :size="17" /></button>
      </div>
      <button
        v-for="action in actions"
        :key="action.key"
        class="sheet-action"
        :class="{ danger: action.danger }"
        :disabled="action.disabled"
        @click="emit('select', action.key)"
      >
        <span>{{ action.label }}</span>
        <span v-if="action.hint" class="sheet-hint">{{ action.hint }}</span>
      </button>
    </div>
  </div>
</template>

<style scoped>
.sheet-overlay {
  position: fixed;
  inset: 0;
  z-index: 300;
  display: flex;
  align-items: flex-end;
  justify-content: center;
  background: rgba(20, 16, 12, 0.35);
  animation: sheet-fade 0.15s ease-out;
}

.sheet {
  width: 100%;
  max-width: 520px;
  max-height: 80vh;
  overflow-y: auto;
  padding: 6px 14px calc(14px + env(safe-area-inset-bottom));
  border-radius: 18px 18px 0 0;
  background: var(--bg-panel);
  box-shadow: 0 -10px 40px rgba(0, 0, 0, 0.18);
  animation: sheet-up 0.18s ease-out;
}

.sheet-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 8px 4px;
}

.sheet-title {
  font-size: 12px;
  color: var(--text-faint);
  letter-spacing: 0.5px;
}

.sheet-close {
  display: inline-flex;
  padding: 4px;
  border-radius: 8px;
  color: var(--text-soft);
}

.sheet-action {
  width: 100%;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 13px 8px;
  border-top: 1px solid var(--border);
  font-size: 14px;
  color: var(--text);
  text-align: left;
}

.sheet-action:active {
  background: var(--bg-hover);
}

.sheet-action.danger {
  color: var(--danger);
}

.sheet-action:disabled {
  opacity: 0.4;
}

.sheet-hint {
  font-size: 11px;
  color: var(--text-faint);
}

@keyframes sheet-up {
  from { transform: translateY(12px); opacity: 0.6; }
  to { transform: translateY(0); opacity: 1; }
}

@keyframes sheet-fade {
  from { opacity: 0; }
  to { opacity: 1; }
}
</style>
