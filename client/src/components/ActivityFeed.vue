<script setup lang="ts">
import { Activity, RefreshCw, X } from 'lucide-vue-next'
import { onMounted, ref } from 'vue'
import { errorMessage } from '../lib/api'
import { feedLastSeen, loadActivity, markFeedSeen, type DecryptedActivity } from '../lib/activity'
import { useSession } from '../stores/session'

const emit = defineEmits<{ close: []; openItem: [orgId: string, itemId: string] }>()
const session = useSession()

const loading = ref(true)
const error = ref('')
const entries = ref<DecryptedActivity[]>([])
const lastSeen = ref(feedLastSeen())

function when(iso: string): string {
  const date = new Date(iso)
  return Number.isNaN(date.getTime()) ? iso : date.toLocaleString()
}

function isNew(entry: DecryptedActivity): boolean {
  return entry.createdAtMs > lastSeen.value
}

async function load() {
  loading.value = true
  error.value = ''
  try {
    entries.value = await loadActivity(session.orgs, session.displayName, 80, session.identity?.account_id)
    markFeedSeen()
    lastSeen.value = feedLastSeen()
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    loading.value = false
  }
}

function open(entry: DecryptedActivity) {
  emit('openItem', entry.orgId, entry.itemId)
  emit('close')
}

onMounted(load)
</script>

<template>
  <div class="dlg-overlay" @click.self="emit('close')">
    <div class="dlg dlg-lg">
      <div class="dlg-head">
        <h3 class="dlg-title"><Activity :size="16" /> 动态</h3>
        <div class="actions">
          <button class="ghost" :disabled="loading" @click="load">
            <RefreshCw :size="13" />
          </button>
          <button class="dlg-close" title="关闭" @click="emit('close')"><X :size="16" /></button>
        </div>
      </div>

      <p class="tip">
        所有组织里最近的修改。内容在本地解密，服务端只知道谁在何时改了哪条。
      </p>

      <p v-if="loading" class="hint">加载中…</p>
      <p v-else-if="error" class="error">{{ error }}</p>
      <p v-else-if="entries.length === 0" class="hint">还没有动态。同步一次后开始记录。</p>

      <ul v-else class="feed">
        <li v-for="entry in entries" :key="entry.kind + entry.id" :class="{ fresh: isNew(entry) }">
          <span class="dot" :class="{ on: isNew(entry) }" />
          <div class="feed-main">
            <div class="feed-head">
              <span class="actor">{{ entry.actorName }}</span>
              <span class="org">{{ entry.orgName }}</span>
              <span v-if="entries[0] && entry === entries[0]" class="badge">最新</span>
              <span v-if="entry.mentionsMe" class="mention">@我</span>
              <span v-if="entry.assignmentsToMe" class="mention">指派给我</span>
              <span class="time">{{ when(entry.createdAt) }}</span>
            </div>
            <p class="summary">{{ entry.summary }}</p>
          </div>
          <button class="open" @click="open(entry)">查看</button>
        </li>
      </ul>
    </div>
  </div>
</template>

<style scoped>
.actions {
  display: flex;
  gap: 4px;
}

.ghost {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 12px;
  color: var(--text-soft);
  padding: 4px 8px;
  border-radius: 6px;
}

.ghost:hover {
  background: var(--bg-hover);
}

.tip {
  font-size: 12px;
  color: var(--text-faint);
  line-height: 1.7;
  margin: 8px 0 10px;
}

.feed {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
}

.feed li {
  display: flex;
  align-items: flex-start;
  gap: 9px;
  padding: 9px 4px;
  border-bottom: 1px solid var(--border);
}

.feed li:last-child {
  border-bottom: none;
}

.feed li.fresh {
  background: var(--bg-inset);
  border-radius: 8px;
}

.dot {
  width: 7px;
  height: 7px;
  margin-top: 6px;
  border-radius: 50%;
  background: var(--border);
  flex-shrink: 0;
}

.dot.on {
  background: var(--accent);
}

.feed-main {
  flex: 1;
  min-width: 0;
}

.feed-head {
  display: flex;
  align-items: baseline;
  gap: 7px;
  flex-wrap: wrap;
}

.actor {
  font-size: 12.5px;
  font-weight: 600;
}

.org {
  font-size: 10.5px;
  color: var(--text-soft);
  background: var(--bg-panel);
  border: 1px solid var(--border);
  border-radius: 999px;
  padding: 0 7px;
}

.badge {
  font-size: 10.5px;
  color: var(--accent);
  background: var(--accent-soft);
  border-radius: 999px;
  padding: 0 7px;
}

.mention {
  font-size: 10.5px;
  color: #8a4b17;
  background: #fff4e5;
  border: 1px solid #f3d6b4;
  border-radius: 999px;
  padding: 0 7px;
}

.time {
  font-size: 11px;
  color: var(--text-faint);
  margin-left: auto;
}

.summary {
  margin: 3px 0 0;
  font-size: 12px;
  color: var(--text-soft);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.open {
  font-size: 11.5px;
  color: var(--accent);
  padding: 3px 8px;
  border-radius: 7px;
  flex-shrink: 0;
}

.open:hover {
  background: var(--accent-soft);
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
