<script setup lang="ts">
import { invoke } from '@tauri-apps/api/core'
import { RotateCcw, X } from 'lucide-vue-next'
import { computed, onMounted, ref } from 'vue'
import { api, errorMessage } from '../lib/api'
import { loadAuditHistory, type DecryptedAudit } from '../lib/audit'
import { loadOrgMembers } from '../lib/meta'
import type { AuditChange, ItemRow, ItemVersionSummary, OrgDetail, Payload } from '../lib/types'
import { useSession } from '../stores/session'

const props = defineProps<{ item: ItemRow }>()
const emit = defineEmits<{ close: [] }>()
const session = useSession()

const loading = ref(true)
const error = ref('')
const entries = ref<DecryptedAudit[]>([])
const members = ref<OrgDetail['members']>([])
const tab = ref<'audit' | 'versions'>('audit')
const versions = ref<ItemVersionSummary[]>([])
const previews = ref<Record<string, string | null>>({})
const restoring = ref('')
const pendingVersion = ref<ItemVersionSummary | null>(null)
const chainOk = ref(true)
const chainNote = ref('')

const nameOf = computed(() => {
  const map = new Map(members.value.map((m) => [m.accountId, m.displayName || m.accountId.slice(0, 8)]))
  return (accountId: string) => map.get(accountId) ?? `${accountId.slice(0, 8)}…`
})

function when(iso: string): string {
  const d = new Date(iso)
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString()
}

function summarize(change: AuditChange): string {
  if (change.assigneeChanges?.length) {
    return change.assigneeChanges
      .map((item) => {
        const before = item.before ? nameOf.value(item.before) : '未指派'
        const after = item.after ? nameOf.value(item.after) : '未指派'
        return `${item.item}（${before} → ${after}）`
      })
      .join('、')
  }
  if (change.before !== undefined || change.after !== undefined) {
    return `${change.before || '（空）'} → ${change.after || '（空）'}`
  }
  const parts: string[] = []
  if (change.added?.length) parts.push(`+ ${change.added.join('、')}`)
  if (change.removed?.length) parts.push(`- ${change.removed.join('、')}`)
  return parts.join('  ')
}

/** 版本快照预览：只尝试解密标题与首行，失败说明当前无法解密。 */
async function loadPreview(version: ItemVersionSummary) {
  if (version.id in previews.value) return
  const org = session.currentOrg
  if (!org) return
  previews.value = { ...previews.value, [version.id]: null }
  try {
    const detail = await api.getVersion(org.org_id, props.item.item_id, version.id)
    const payload = JSON.parse(
      await invoke<string>('open_item', {
        scope: detail.data.scope,
        omk: org.omk,
        itemId: props.item.item_id,
        itemType: detail.data.type,
        wrappedKey: detail.data.wrappedKey,
        nonce: detail.data.nonce,
        ciphertext: detail.data.ciphertext,
      }),
    ) as Payload
    const title = payload.title || '（无标题）'
    const body =
      'body' in payload && payload.body
        ? payload.body.replace(/[#>*`\-]/g, ' ').replace(/\s+/g, ' ').trim().slice(0, 60)
        : 'items' in payload
          ? payload.items.map((t) => t.text).slice(0, 3).join('、')
          : ''
    previews.value = { ...previews.value, [version.id]: body ? `${title} · ${body}` : title }
  } catch {
    previews.value = { ...previews.value, [version.id]: null }
  }
}

async function restore(version: ItemVersionSummary) {
  restoring.value = version.id
  error.value = ''
  try {
    await session.restoreVersion(props.item.item_id, version.id)
    pendingVersion.value = null
    emit('close')
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    restoring.value = ''
  }
}

async function load() {
  const org = session.currentOrg
  if (!org) return
  loading.value = true
  error.value = ''
  try {
    const [history, memberList] = await Promise.all([
      loadAuditHistory(org, props.item.item_id, props.item.scope ?? 'org'),
      loadOrgMembers(org.org_id),
    ])
    entries.value = history.entries
    chainOk.value = history.chainOk
    chainNote.value = history.chainNote
    members.value = memberList
    versions.value = (await api.listVersions(org.org_id, props.item.item_id)).data
    for (const version of versions.value.slice(0, 8)) void loadPreview(version)
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    loading.value = false
  }
}

onMounted(load)
</script>

<template>
  <div class="dlg-overlay" @click.self="emit('close')">
    <div class="dlg dlg-lg">
      <div class="dlg-head">
        <h3 class="dlg-title">修改历史</h3>
        <div class="actions">
          <button class="ghost" @click="load">刷新</button>
          <button class="dlg-close" title="关闭" @click="emit('close')"><X :size="16" /></button>
        </div>
      </div>

      <div class="tabs">
        <button :class="{ active: tab === 'audit' }" @click="tab = 'audit'">修改记录</button>
        <button :class="{ active: tab === 'versions' }" @click="tab = 'versions'">
          版本快照<template v-if="versions.length"> · {{ versions.length }}</template>
        </button>
      </div>

      <p v-if="loading" class="hint">加载中…</p>
      <p v-else-if="error && !versions.length && !entries.length" class="error">{{ error }}</p>

      <template v-else-if="tab === 'audit'">
        <p class="tip">历史记录以密文同步，只有组织成员能解密查看；服务端仅记录操作者与时间。</p>
        <p v-if="!chainOk" class="chain-bad">审计链校验失败：{{ chainNote }}。记录可能被服务端删改，请谨慎信任。</p>
        <p v-else-if="chainNote" class="chain-note">{{ chainNote }}</p>
        <p v-if="entries.length === 0" class="hint">还没有修改记录。同步一次后开始记录。</p>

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
      </template>

      <template v-else>
        <p class="tip">
          每次保存都会在服务端留一份密文快照，保留 90 天。恢复会以旧内容生成一个新版本，不会丢失当前记录。
        </p>
        <p v-if="error" class="error">{{ error }}</p>
        <p v-if="versions.length === 0" class="hint">还没有可用版本。下次保存后开始记录。</p>

        <div v-else class="versions">
          <div v-for="version in versions" :key="version.id" class="version">
            <div class="version-main">
              <div class="version-head">
                <span class="rev">rev {{ version.rev }}</span>
                <span class="time">{{ when(version.createdAt) }}</span>
                <span class="actor">{{ nameOf(version.actorId) }}</span>
                <span v-if="version.deleted" class="badge">已删除</span>
              </div>
              <p class="version-preview">
                {{ previews[version.id] ?? '无法解密（可能需要密码或已无权限）' }}
              </p>
            </div>
            <button class="restore" @click="pendingVersion = version">
              <RotateCcw :size="13" /> 恢复
            </button>
          </div>
        </div>

        <div v-if="pendingVersion" class="restore-confirm">
          <p>
            恢复 <b>rev {{ pendingVersion.rev }}</b>（{{ when(pendingVersion.createdAt) }}）的内容？当前内容会作为新版本保留。
          </p>
          <div class="actions">
            <button class="ghost" @click="pendingVersion = null">取消</button>
            <button
              class="primary"
              :disabled="!!restoring"
              @click="restore(pendingVersion)"
            >
              {{ restoring ? '恢复中…' : '确认恢复' }}
            </button>
          </div>
        </div>
      </template>
    </div>
  </div>
</template>

<style scoped>
.tabs {
  display: flex;
  gap: 4px;
  padding: 3px;
  border-radius: 10px;
  background: var(--bg-inset);
  border: 1px solid var(--border);
  margin: 10px 0 4px;
}

.tabs button {
  flex: 1;
  padding: 6px 10px;
  border-radius: 8px;
  font-size: 12px;
  color: var(--text-soft);
}

.tabs button.active {
  background: var(--bg-panel);
  color: var(--text);
  box-shadow: 0 1px 3px rgba(0, 0, 0, 0.08);
}

.chain-bad {
  margin: 8px 0 0;
  padding: 8px 10px;
  border-radius: 9px;
  background: #fff4e5;
  border: 1px solid #f3d6b4;
  color: #8a4b17;
  font-size: 12px;
  line-height: 1.6;
}

.chain-note {
  margin: 8px 0 0;
  font-size: 11.5px;
  color: var(--text-faint);
}

.versions {
  display: flex;
  flex-direction: column;
  gap: 8px;
  margin-top: 8px;
}

.version {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 9px 11px;
  border: 1px solid var(--border);
  border-radius: 10px;
  background: var(--bg-panel);
}

.version-main {
  flex: 1;
  min-width: 0;
}

.version-head {
  display: flex;
  align-items: baseline;
  gap: 8px;
  flex-wrap: wrap;
}

.rev {
  font-size: 11px;
  font-weight: 600;
  color: var(--accent);
  background: var(--accent-soft);
  border-radius: 999px;
  padding: 1px 7px;
}

.badge {
  font-size: 10.5px;
  color: var(--danger);
  border: 1px solid currentColor;
  border-radius: 999px;
  padding: 0 6px;
}

.version-preview {
  margin: 4px 0 0;
  font-size: 12px;
  color: var(--text-soft);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.restore {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 5px 10px;
  border-radius: 8px;
  border: 1px solid var(--border);
  color: var(--text-soft);
  font-size: 12px;
  white-space: nowrap;
}

.restore:hover {
  border-color: var(--accent);
  color: var(--accent);
}

.restore-confirm {
  margin-top: 12px;
  padding: 10px 12px;
  border-radius: 10px;
  border: 1px solid var(--border);
  background: var(--bg-inset);
  font-size: 12.5px;
  color: var(--text-soft);
}

.restore-confirm .actions {
  justify-content: flex-end;
  margin-top: 8px;
}

.primary {
  padding: 5px 12px;
  border-radius: 8px;
  background: var(--accent);
  color: #fff;
  font-size: 12px;
}

.primary:disabled {
  opacity: 0.6;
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
