<script setup lang="ts">
const emit = defineEmits<{ confirm: []; cancel: [] }>()
</script>

<template>
  <div class="overlay" @click.self="emit('cancel')">
    <div class="dialog">
      <h3>修改已锁定的条目？</h3>
      <p class="tip">
        该条目已锁定，用于防止误改。确认后本次编辑将临时解锁，
        修改会立即同步到其他设备；离开该条目后会自动重新锁定。
      </p>
      <div class="actions">
        <button class="ghost" @click="emit('cancel')">取消</button>
        <button class="primary" @click="emit('confirm')">确定修改</button>
      </div>
    </div>
  </div>
</template>

<style scoped>
.overlay {
  position: fixed;
  inset: 0;
  background: rgba(12, 14, 20, 0.45);
  backdrop-filter: blur(2px);
  display: grid;
  place-items: center;
  z-index: 80;
  padding: 24px;
}

.dialog {
  width: 100%;
  max-width: 360px;
  background: var(--bg-panel);
  border: 1px solid var(--border);
  border-radius: 14px;
  box-shadow: var(--shadow);
  padding: 20px 22px;
}

h3 {
  margin: 0 0 10px;
  font-size: 15px;
}

.tip {
  font-size: 12.5px;
  color: var(--text-soft);
  line-height: 1.7;
  margin: 0 0 16px;
}

.actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
}

.ghost {
  padding: 7px 14px;
  border-radius: 8px;
  color: var(--text-soft);
  background: var(--bg-soft);
}

.primary {
  padding: 7px 14px;
  border-radius: 8px;
  background: var(--accent);
  color: #fff;
  font-weight: 600;
}
</style>
