<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { api, errorMessage } from '../lib/api'
import { loadAuditHistory, type DecryptedAudit } from '../lib/audit'
import type { AuditChange, ItemRow, OrgDetail } from '../lib/types'
import { useSession } from '../stores/session'

const props = defineProps<{ item: ItemRow }>()
const emit = defineEmits<{ close: [] }>()
const session = useSession()

const loading = ref(true)
const error = ref('')
const entries = ref<DecryptedAudit[]>([])
const members = ref<OrgDetail['members']>([])

const nameOf = computed(() => {
  const map = new Map(members.value.map((m) => [m.accountId, m.displayName || m.accountId.slice(0, 8)]))
  return (accountId: string) => map.get(accountId) ?? `${accountId.slice(0, 8)}…`
})

function when(iso: string): string {
  const d = new Date(iso)
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString()
}

function summarize(change: AuditChange): string {
  if (change.before !== undefined || change.after !== undefined) {
    return `${change.before || '（空）'} → ${change.after || '（空）'}`
  }
  const parts: string[] = []
  if (change.added?.length) parts.push(`+ ${change.added.join('、')}`)
  if (change.removed?.length) parts.push(`- ${change.removed.join('、')}`)
  return parts.join('  ')
}

async function load() {
  const org = session.currentOrg
  if (!org) return
  loading.value = true
  error.value = ''
  try {
    const [history, detail] = await Promise.all([
      loadAuditHistory(org, props.item.item_id, props.item.scope ?? 'org'),
      api.orgDetail(org.org_id),
    ])
    entries.value = history
    members.value = detail.data.members
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    loading.value = false
  }
}

onMounted(load)
</script>

<template>
  <div class="overlay" @click.self="emit('close')">
    <div class="dialog">
      <header>
        <h3>修改历史</h3>
        <div class="actions">
          <button class="ghost" @click="load">刷新</button>
          <button class="close" @click="emit('close')">✕</button>
        </div>
      </header>

      <p class="tip">历史记录以密文同步，只有组织成员能解密查看；服务端仅记录操作者与时间。</p>

      <p v-if="loading" class="hint">加载中…</p>
      <p v-else-if="error" class="error">{{ error }}</p>
      <p v-else-if="entries.length === 0" class="hint">还没有修改记录。同步一次后开始记录。</p>

      <div v-else class="timeline">
        <div v-for="entry in entries" :key="entry.id" class="entry">
          <div class="entry-head">
            <span class="actor">{{ nameOf(entry.actorId) }}</span>
            <span class="time">{{ when(entry.createdAt) }}</span>
          </div>
          <ul class="changes">
            <li v-for="(change, index) in entry.changes" :key="index">
              <span class="field">{{ change.field }}</span>
              <span class="detail">{{ summarize(change) }}</span>
              <span v-if="change.note" class="note">{{ change.note }}</span>
            </li>
          </ul>
        </div>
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
  z-index: 60;
  padding: 24px;
}

.dialog {
  width: 100%;
  max-width: 520px;
  max-height: 86vh;
  overflow: auto;
  background: var(--bg-panel);
  border: 1px solid var(--border);
  border-radius: 14px;
  box-shadow: var(--shadow);
  padding: 20px 22px 22px;
}

header {
  display: flex;
  align-items: center;
  justify-content: space-between;
}

h3 {
  margin: 0;
  font-size: 16px;
}

.actions {
  display: flex;
  gap: 4px;
}

.ghost {
  font-size: 12px;
  color: var(--text-soft);
  padding: 4px 8px;
  border-radius: 6px;
}

.ghost:hover {
  background: var(--bg-hover);
}

.close {
  color: var(--text-faint);
  padding: 4px 6px;
  border-radius: 6px;
}

.tip {
  font-size: 12px;
  color: var(--text-faint);
  line-height: 1.7;
  margin: 8px 0 12px;
}

.timeline {
  display: flex;
  flex-direction: column;
  gap: 14px;
  border-left: 2px solid var(--border);
  padding-left: 14px;
  margin-top: 12px;
}

.entry {
  position: relative;
}

.entry::before {
  content: '';
  position: absolute;
  left: -20px;
  top: 5px;
  width: 8px;
  height: 8px;
  border-radius: 50%;
  background: var(--accent);
}

.entry-head {
  display: flex;
  align-items: baseline;
  justify-content: space-between;
  gap: 10px;
}

.actor {
  font-size: 13px;
  font-weight: 600;
}

.time {
  font-size: 11px;
  color: var(--text-faint);
}

.changes {
  list-style: none;
  margin: 6px 0 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.changes li {
  font-size: 12.5px;
  color: var(--text-soft);
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  align-items: baseline;
}

.field {
  font-size: 11px;
  color: var(--accent);
  background: var(--accent-soft);
  border-radius: 999px;
  padding: 1px 7px;
  flex-shrink: 0;
}

.detail {
  word-break: break-word;
}

.note {
  font-size: 11px;
  color: var(--text-faint);
}

.hint {
  color: var(--text-faint);
  font-size: 12.5px;
  margin: 12px 0 0;
}

.error {
  color: var(--danger);
  font-size: 12.5px;
  margin: 12px 0 0;
}
</style>
