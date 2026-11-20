<script setup lang="ts">
withDefaults(
  defineProps<{
    variant?: 'inbox' | 'search' | 'todos' | 'reminders'
    title: string
    hint?: string
  }>(),
  { variant: 'inbox', hint: '' },
)
</script>

<template>
  <div class="empty">
    <svg viewBox="161 44 580 316" fill="none" xmlns="http://www.w3.org/2000/svg" aria-hidden="true">
      <rect x="272" y="90" width="290" height="212" rx="22" fill="#fff7ef" stroke="#f0d8c2" stroke-width="2.5" />
      <path d="M272 132h290" stroke="#f0d8c2" stroke-width="2.5" />
      <circle cx="292" cy="111" r="4" fill="#f2b98d" />
      <circle cx="306" cy="111" r="4" fill="#f6cfae" />
      <circle cx="320" cy="111" r="4" fill="#fbe4d0" />

      <template v-if="variant === 'search'">
        <circle cx="404" cy="196" r="34" stroke="#e2621b" stroke-width="4" />
        <path d="M428 221l26 26" stroke="#e2621b" stroke-width="5" stroke-linecap="round" />
        <path d="M390 196h28" stroke="#f0c7aa" stroke-width="4" stroke-linecap="round" />
      </template>

      <template v-else-if="variant === 'todos'">
        <rect x="316" y="162" width="16" height="16" rx="5" stroke="#e2621b" stroke-width="2.5" />
        <path d="M320 170l4 4 8-9" stroke="#e2621b" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round" />
        <rect x="348" y="166" width="130" height="8" rx="4" fill="#f6ddc9" />
        <rect x="316" y="200" width="16" height="16" rx="5" stroke="#e9cdb4" stroke-width="2.5" />
        <rect x="348" y="204" width="104" height="8" rx="4" fill="#f8e7d9" />
        <rect x="316" y="238" width="16" height="16" rx="5" stroke="#f0d8c2" stroke-width="2.5" />
        <rect x="348" y="242" width="118" height="8" rx="4" fill="#fbeee3" />
      </template>

      <template v-else-if="variant === 'reminders'">
        <path
          d="M404 158c22 0 34 16 34 36v18l10 14h-88l10-14v-18c0-20 12-36 34-36z"
          stroke="#e2621b"
          stroke-width="3.5"
          stroke-linejoin="round"
        />
        <path d="M396 236a8 8 0 0016 0" stroke="#e2621b" stroke-width="3.5" stroke-linecap="round" />
        <path d="M404 148v8" stroke="#e2621b" stroke-width="3.5" stroke-linecap="round" />
      </template>

      <template v-else>
        <rect x="330" y="170" width="176" height="12" rx="6" fill="#f7e3d1" />
        <rect x="330" y="196" width="132" height="10" rx="5" fill="#f9ecdf" />
        <rect x="330" y="224" width="152" height="10" rx="5" fill="#fbf1e7" />
      </template>
    </svg>

    <p class="empty-title">{{ title }}</p>
    <p v-if="hint" class="empty-hint">{{ hint }}</p>
  </div>
</template>

<style scoped>
.empty {
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 4px;
  text-align: center;
  padding: 44px 24px;
  color: var(--text-faint);
}

svg {
  width: 148px;
  height: auto;
  margin-bottom: 10px;
  opacity: 0.95;
}

.empty-title {
  margin: 0;
  font-size: 13px;
  color: var(--text-soft);
  font-weight: 550;
}

.empty-hint {
  margin: 2px 0 0;
  font-size: 11.5px;
  color: var(--text-faint);
  max-width: 260px;
  line-height: 1.7;
}
</style>
