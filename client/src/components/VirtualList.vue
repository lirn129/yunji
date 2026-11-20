<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'

const props = defineProps<{ count: number; itemHeight: number }>()

const el = ref<HTMLElement | null>(null)
const scrollTop = ref(0)
const viewport = ref(600)
let observer: ResizeObserver | undefined

const start = computed(() => Math.max(0, Math.floor(scrollTop.value / props.itemHeight) - 3))
const end = computed(() =>
  Math.min(props.count, Math.ceil((scrollTop.value + viewport.value) / props.itemHeight) + 3),
)

function onScroll() {
  scrollTop.value = el.value?.scrollTop ?? 0
}

onMounted(() => {
  if (!el.value) return
  viewport.value = el.value.clientHeight
  observer = new ResizeObserver(() => {
    if (el.value) viewport.value = el.value.clientHeight
  })
  observer.observe(el.value)
})

onBeforeUnmount(() => observer?.disconnect())
</script>

<template>
  <div ref="el" class="vlist" @scroll.passive="onScroll">
    <div class="vlist-inner" :style="{ height: `${count * itemHeight}px` }">
      <div class="vlist-window" :style="{ transform: `translateY(${start * itemHeight}px)` }">
        <slot :start="start" :end="end" />
      </div>
    </div>
  </div>
</template>

<style scoped>
.vlist {
  flex: 1;
  overflow: auto;
  min-height: 0;
}

.vlist-inner {
  position: relative;
}

.vlist-window {
  position: absolute;
  inset: 0 0 auto 0;
}
</style>
