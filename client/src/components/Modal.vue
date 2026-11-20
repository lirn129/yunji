<script setup lang="ts">
import { X } from 'lucide-vue-next'

withDefaults(defineProps<{ title: string; size?: 'sm' | 'md' | 'lg' }>(), { size: 'md' })
const emit = defineEmits<{ close: [] }>()
</script>

<template>
  <div class="dlg-overlay" @click.self="emit('close')">
    <div class="dlg" :class="`dlg-${size}`">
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
