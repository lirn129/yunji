<script setup lang="ts">
import { AtSign, MessageSquare, RefreshCw, Send, Trash2, X } from 'lucide-vue-next'
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { api, errorMessage } from '../lib/api'
import { loadComments, postComment, type CommentThreadItem } from '../lib/comments'
import type { ItemRow, OrgDetail } from '../lib/types'
import { useSession } from '../stores/session'

const props = defineProps<{ item: ItemRow }>()
const emit = defineEmits<{ close: [] }>()
const session = useSession()

const loading = ref(true)
const error = ref('')
const comments = ref<CommentThreadItem[]>([])
const members = ref<OrgDetail['members']>([])
const draft = ref('')
const sending = ref(false)
const input = ref<HTMLTextAreaElement | null>(null)
let refreshTimer: number | undefined

const meId = computed(() => session.identity?.account_id ?? '')
const canModerate = computed(() => session.currentOrg?.role === 'owner' || session.currentOrg?.role === 'admin')

const nameOf = computed(() => {
  const map = new Map(members.value.map((m) => [m.accountId, m.displayName || m.accountId.slice(0, 8)]))
  if (session.displayName) map.set(meId.value, session.displayName)
  return (accountId: string) => map.get(accountId) ?? `${accountId.slice(0, 6)}…`
})

/** 输入中正在 @ 的人（用于候选列表）。 */
const mentionQuery = computed(() => {
  const match = /@([^\s@]*)$/.exec(draft.value)
  return match ? match[1] : null
})

const mentionCandidates = computed(() => {
  const query = mentionQuery.value
  if (query === null) return []
  return members.value
    .filter((m) => m.accountId !== meId.value)
    .filter((m) => !query || nameOf.value(m.accountId).toLowerCase().includes(query.toLowerCase()))
    .slice(0, 6)
})

function insertMention(accountId: string) {
  const name = nameOf.value(accountId)
  draft.value = draft.value.replace(/@([^\s@]*)$/, `@${name} `)
  input.value?.focus()
}

/** 把正文按 @名字 切成可高亮的片段。 */
function segments(body: string): Array<{ text: string; mention: boolean }> {
  const names = members.value.map((m) => m.displayName).filter(Boolean) as string[]
  if (nameOf.value(meId.value)) names.push(nameOf.value(meId.value))
  if (names.length === 0) return [{ text: body, mention: false }]

  const escaped = Array.from(new Set(names))
    .sort((a, b) => b.length - a.length)
    .map((n) => n.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'))
  const pattern = new RegExp(`(@(?:${escaped.join('|')}))`, 'g')
  const names2 = new Set(names)
  return body
    .split(pattern)
    .filter((part) => part.length > 0)
    .map((part) => ({
      text: part,
      mention: part.startsWith('@') && names2.has(part.slice(1)),
    }))
}

function when(iso: string): string {
  const date = new Date(iso)
  return Number.isNaN(date.getTime()) ? iso : date.toLocaleString()
}

async function load(silent = false) {
  const org = session.currentOrg
  if (!org) return
  if (!silent) {
    loading.value = true
    error.value = ''
  }
  try {
    const [thread, detail] = await Promise.all([
      loadComments(org, props.item.item_id, props.item.scope ?? 'org'),
      api.orgDetail(org.org_id),
    ])
    comments.value = thread
    members.value = detail.data.members
  } catch (e) {
    if (!silent) error.value = errorMessage(e)
  } finally {
    if (!silent) loading.value = false
  }
}

async function send() {
  const org = session.currentOrg
  const body = draft.value.trim()
  if (!org || !body || sending.value) return
  sending.value = true
  error.value = ''
  try {
    await postComment(org, props.item.item_id, props.item.scope ?? 'org', body)
    draft.value = ''
    await load()
    await nextTick()
    input.value?.focus()
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    sending.value = false
  }
}

async function remove(comment: CommentThreadItem) {
  const org = session.currentOrg
  if (!org) return
  try {
    await api.deleteComment(org.org_id, props.item.item_id, comment.id)
    await load()
  } catch (e) {
    error.value = errorMessage(e)
  }
}

function onKeydown(event: KeyboardEvent) {
  if (event.key === 'Enter' && (event.metaKey || event.ctrlKey)) {
    event.preventDefault()
    void send()
  }
}

watch(
  () => session.commentEvent,
  (event) => {
    const org = session.currentOrg
    if (!event || !org || event.orgId !== org.org_id || event.itemId !== props.item.item_id) return
    void load(true)
  },
)

onMounted(() => {
  void load()
  // SSE 断线时的兜底轮询；正常情况由服务端评论事件即时刷新
  refreshTimer = window.setInterval(() => {
    if (document.visibilityState === 'visible' && !sending.value) void load(true)
  }, 15000)
})

onBeforeUnmount(() => window.clearInterval(refreshTimer))
</script>

<template>
  <div class="dlg-overlay" @click.self="emit('close')">
    <div class="dlg dlg-lg">
      <div class="dlg-head">
        <h3 class="dlg-title"><MessageSquare :size="16" /> 讨论</h3>
        <div class="head-actions">
          <button class="dg-ghost" title="刷新评论" @click="load(true)"><RefreshCw :size="13" /></button>
          <button class="dlg-close" title="关闭" @click="emit('close')"><X :size="16" /></button>
        </div>
      </div>

      <p class="tip">评论与正文一样端到端加密，只有组织成员能读。用 @名字 可以提醒对方。</p>

      <p v-if="loading" class="hint">加载中…</p>
      <div v-else class="thread">
        <p v-if="comments.length === 0" class="hint">还没有评论，说点什么吧。</p>
        <div v-for="comment in comments" :key="comment.id" class="comment">
          <div class="comment-head">
            <span class="avatar small">{{ nameOf(comment.authorId).slice(0, 1).toUpperCase() }}</span>
            <span class="author">{{ nameOf(comment.authorId) }}</span>
            <span v-if="comment.authorId === meId" class="self">（我）</span>
            <span class="time">{{ when(comment.createdAt) }}</span>
            <button
              v-if="!comment.deleted && (comment.authorId === meId || canModerate)"
              class="mini danger"
              @click="remove(comment)"
            >
              <Trash2 :size="12" />
            </button>
          </div>
          <p v-if="comment.deleted" class="deleted">（评论已删除）</p>
          <p v-else class="body">
            <span
              v-for="(segment, index) in segments(comment.body)"
              :key="index"
              :class="{ mention: segment.mention }"
            >{{ segment.text }}</span>
          </p>
        </div>
      </div>

      <div class="composer">
        <textarea
          ref="input"
          v-model="draft"
          class="field textarea"
          rows="3"
          placeholder="写下评论… 用 @ 提醒成员，⌘/Ctrl + Enter 发送"
          @keydown="onKeydown"
        />
        <div v-if="mentionCandidates.length" class="mentions">
          <button
            v-for="candidate in mentionCandidates"
            :key="candidate.accountId"
            @click="insertMention(candidate.accountId)"
          >
            <AtSign :size="12" /> {{ nameOf(candidate.accountId) }}
          </button>
        </div>
        <div class="composer-foot">
          <span v-if="error" class="error">{{ error }}</span>
          <span v-else class="hint-inline">评论会同步给所有成员</span>
          <button class="submit" :disabled="!draft.trim() || sending" @click="send">
            <Send :size="13" /> {{ sending ? '发送中…' : '发送' }}
          </button>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.tip {
  font-size: 12px;
  color: var(--text-faint);
  line-height: 1.7;
  margin: 8px 0 10px;
}

.head-actions {
  display: flex;
  align-items: center;
  gap: 2px;
  margin-left: auto;
}

.dg-ghost {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 28px;
  height: 28px;
  border-radius: 8px;
  color: var(--text-soft);
}

.dg-ghost:hover {
  background: var(--bg-hover);
  color: var(--text);
}

.thread {
  display: flex;
  flex-direction: column;
  gap: 12px;
  max-height: 46vh;
  overflow-y: auto;
  padding-right: 4px;
}

.comment {
  border-bottom: 1px solid var(--border);
  padding-bottom: 9px;
}

.comment:last-child {
  border-bottom: none;
}

.comment-head {
  display: flex;
  align-items: center;
  gap: 6px;
}

.author {
  font-size: 12.5px;
  font-weight: 600;
}

.self {
  font-size: 11px;
  color: var(--text-faint);
}

.time {
  margin-left: auto;
  font-size: 11px;
  color: var(--text-faint);
}

.body {
  margin: 5px 0 0 26px;
  font-size: 13px;
  line-height: 1.7;
  color: var(--text);
  white-space: pre-wrap;
  word-break: break-word;
}

.mention {
  color: var(--accent);
  background: var(--accent-soft);
  border-radius: 5px;
  padding: 0 3px;
}

.deleted {
  margin: 5px 0 0 26px;
  font-size: 12px;
  color: var(--text-faint);
  font-style: italic;
}

.avatar.small {
  width: 20px;
  height: 20px;
  font-size: 10px;
}

.composer {
  margin-top: 10px;
  padding-top: 10px;
  border-top: 1px solid var(--border);
}

.composer-foot {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  margin-top: 8px;
}

.hint-inline {
  font-size: 11px;
  color: var(--text-faint);
}

.mentions {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  margin-top: 7px;
}

.mentions button {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 11.5px;
  padding: 3px 8px;
  border: 1px solid var(--border);
  border-radius: 999px;
  color: var(--text-soft);
}

.mentions button:hover {
  border-color: var(--accent);
  color: var(--accent);
}

.submit {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 6px 13px;
  border-radius: 9px;
  background: var(--accent);
  color: #fff;
  font-size: 12.5px;
}

.submit:disabled {
  opacity: 0.55;
}

.hint {
  color: var(--text-faint);
  font-size: 12.5px;
  margin: 4px 0;
}

.error {
  color: var(--danger);
  font-size: 12px;
}
</style>
