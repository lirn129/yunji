<script setup lang="ts">
defineProps<{ title: string }>()
const emit = defineEmits<{ close: [] }>()
</script>

<template>
  <div class="overlay" @click.self="emit('close')">
    <div class="dialog">
      <header>
        <h3>{{ title }}</h3>
        <button class="close" @click="emit('close')">✕</button>
      </header>
      <slot />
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
  z-index: 50;
  padding: 24px;
}

.dialog {
  width: 100%;
  max-width: 460px;
  background: var(--bg-panel);
  border: 1px solid var(--border);
  border-radius: 14px;
  box-shadow: var(--shadow);
  padding: 20px 22px 22px;
  max-height: 86vh;
  overflow: auto;
}

header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 14px;
}

h3 {
  margin: 0;
  font-size: 16px;
}

.close {
  color: var(--text-faint);
  padding: 4px 6px;
  border-radius: 6px;
}

.close:hover {
  background: var(--bg-hover);
}
</style>
