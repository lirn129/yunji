<script setup lang="ts">
const emit = defineEmits<{ confirm: []; cancel: [] }>()
</script>

<template>
  <div class="dlg-overlay" @click.self="emit('cancel')">
    <div class="dlg dlg-sm">
      <div class="dlg-head"><h3 class="dlg-title">修改已锁定的条目？</h3></div>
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
