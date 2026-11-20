<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useSession } from './stores/session'
import { api, errorMessage, serverUrl, setServerUrl } from './lib/api'
import type { ItemRow, OrgDetail } from './lib/types'
import SetupView from './components/SetupView.vue'
import NoteEditor from './components/NoteEditor.vue'
import TodoEditor from './components/TodoEditor.vue'
import Modal from './components/Modal.vue'

const session = useSession()

onMounted(() => {
  void session.init()
})

const showCreateOrg = ref(false)
const showJoin = ref(false)
const showInvite = ref(false)
const showSettings = ref(false)
const showMembers = ref(false)

const query = ref('')
const orgName = ref('')
const joinText = ref('')
const inviteText = ref('')
const inviteHours = ref(72)
const inviteUses = ref(1)
const busy = ref(false)
const modalError = ref('')
const serverInput = ref(serverUrl())
const members = ref<OrgDetail['members']>([])
const toast = ref('')

const accountLabel = computed(() => {
  const id = session.identity?.account_id ?? ''
  return id ? `${id.slice(0, 4)}…${id.slice(-4)}` : ''
})

const canManage = computed(() => {
  const role = session.currentOrg?.role ?? ''
  return role === 'owner' || role === 'admin'
})

function flash(message: string) {
  toast.value = message
  window.setTimeout(() => {
    if (toast.value === message) toast.value = ''
  }, 2200)
}

async function copy(text: string, message = '已复制') {
  try {
    await navigator.clipboard.writeText(text)
    flash(message)
  } catch {
    flash('复制失败，请手动选择文本')
  }
}

function titleOf(item: ItemRow): string {
  try {
    const parsed = JSON.parse(item.payload) as { title?: string }
    return parsed.title?.trim() || '未命名'
  } catch {
    return '未命名'
  }
}

function searchable(item: ItemRow): string {
  try {
    const parsed = JSON.parse(item.payload) as {
      title?: string
      body?: string
      items?: Array<{ text: string }>
    }
    return [parsed.title ?? '', parsed.body ?? '', ...(parsed.items ?? []).map((i) => i.text)]
      .join(' ')
      .toLowerCase()
  } catch {
    return ''
  }
}

const filteredItems = computed(() => {
  const q = query.value.trim().toLowerCase()
  if (!q) return session.items
  return session.items.filter((item) => searchable(item).includes(q))
})

function previewOf(item: ItemRow): string {
  try {
    const parsed = JSON.parse(item.payload) as { body?: string; items?: Array<{ text: string; done: boolean }> }
    if (item.item_type === 'todo') {
      const list = parsed.items ?? []
      const left = list.filter((i) => !i.done).length
      return list.length === 0 ? '空清单' : `剩余 ${left} / 共 ${list.length}`
    }
    return (parsed.body ?? '').replace(/\s+/g, ' ').slice(0, 60) || '空白笔记'
  } catch {
    return ''
  }
}

function shortDate(iso: string): string {
  const date = new Date(iso)
  if (Number.isNaN(date.getTime())) return ''
  const now = new Date()
  return date.toDateString() === now.toDateString()
    ? date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
    : date.toLocaleDateString()
}

async function createOrg() {
  if (!orgName.value.trim()) return
  busy.value = true
  modalError.value = ''
  try {
    await session.createOrg(orgName.value.trim())
    showCreateOrg.value = false
    orgName.value = ''
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

async function joinOrg() {
  if (!joinText.value.trim()) return
  busy.value = true
  modalError.value = ''
  try {
    await session.joinOrg(joinText.value)
    showJoin.value = false
    joinText.value = ''
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

async function createInvite() {
  busy.value = true
  modalError.value = ''
  try {
    inviteText.value = await session.createInvite(inviteUses.value, inviteHours.value)
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

async function openMembers() {
  showMembers.value = true
  members.value = []
  modalError.value = ''
  try {
    const res = await api.orgDetail(session.currentOrgId)
    members.value = res.data.members
  } catch (error) {
    modalError.value = errorMessage(error)
  }
}

async function applyServer() {
  setServerUrl(serverInput.value)
  busy.value = true
  try {
    await session.enter()
    flash('服务端已更新')
  } catch (error) {
    modalError.value = errorMessage(error)
  } finally {
    busy.value = false
  }
}

async function logout() {
  await session.logout()
  showSettings.value = false
}
</script>

<template>
  <div v-if="!session.ready" class="boot">正在启动…</div>

  <SetupView v-else-if="!session.identity" />

  <div v-else class="shell" :class="{ 'mobile-editor': !!session.selectedItemId }">
    <aside class="sidebar">
      <div class="brand">
        <span class="mark">K</span>
        <span>Knot</span>
      </div>

      <div class="section-label">组织</div>
      <nav class="orgs">
        <button
          v-for="org in session.orgs"
          :key="org.org_id"
          class="org"
          :class="{ active: org.org_id === session.currentOrgId }"
          @click="session.selectOrg(org.org_id)"
        >
          <span class="org-name">{{ org.name }}</span>
          <span class="org-role">{{ org.role === 'owner' ? '创建者' : org.role === 'admin' ? '管理员' : '成员' }}</span>
        </button>
        <p v-if="session.orgs.length === 0" class="empty-hint">还没有组织</p>
      </nav>

      <div class="org-actions">
        <button @click="showCreateOrg = true">＋ 新建组织</button>
        <button @click="showJoin = true">⇢ 加入组织</button>
      </div>

      <div class="spacer" />

      <button class="account" @click="showSettings = true">
        <span class="avatar">{{ accountLabel.slice(0, 1).toUpperCase() }}</span>
        <span class="account-text">
          <span class="account-name">我的身份</span>
          <span class="mono">{{ accountLabel }}</span>
        </span>
      </button>
    </aside>

    <section class="list">
      <header>
        <h2>{{ session.currentOrg?.name ?? '未选择组织' }}</h2>
        <div class="list-actions">
          <button class="ghost" :disabled="!canManage" @click="showInvite = true">邀请</button>
          <button class="ghost" @click="openMembers">成员</button>
        </div>
      </header>

      <div class="new-row">
        <button class="primary-soft" @click="session.newItem('note')">＋ 笔记</button>
        <button class="primary-soft" @click="session.newItem('todo')">＋ 待办</button>
      </div>

      <div class="search-row">
        <input v-model="query" class="search" placeholder="搜索标题、正文、待办…" />
        <span v-if="query" class="search-count">{{ filteredItems.length }}/{{ session.items.length }}</span>
      </div>

      <div class="items">
        <button
          v-for="item in filteredItems"
          :key="item.item_id"
          class="item"
          :class="{ active: item.item_id === session.selectedItemId }"
          @click="session.selectedItemId = item.item_id"
        >
          <span class="item-icon">{{ item.item_type === 'todo' ? '☑' : '✎' }}</span>
          <span class="item-main">
            <span class="item-title">{{ titleOf(item) }}</span>
            <span class="item-preview">{{ previewOf(item) }}</span>
          </span>
          <span class="item-meta">
            {{ shortDate(item.updated_at) }}
            <span v-if="item.dirty" class="dot" title="待同步" />
          </span>
        </button>
        <p v-if="session.items.length === 0" class="empty-hint">这里还没有内容</p>
        <p v-else-if="filteredItems.length === 0" class="empty-hint">没有匹配「{{ query }}」的内容</p>
      </div>

      <footer>
        <button class="sync" :disabled="session.syncing || !session.currentOrg" @click="session.sync()">
          {{ session.syncing ? '同步中…' : '同步' }}
        </button>
        <span class="status">{{ session.error || session.status }}</span>
      </footer>
    </section>

    <main class="editor">
      <button class="back" @click="session.selectedItemId = ''">‹ 列表</button>
      <NoteEditor
        v-if="session.selectedItem && session.selectedItem.item_type === 'note'"
        :key="session.selectedItemId"
        :item="session.selectedItem"
      />
      <TodoEditor
        v-else-if="session.selectedItem && session.selectedItem.item_type === 'todo'"
        :key="session.selectedItemId"
        :item="session.selectedItem"
      />
      <div v-else class="empty-editor">
        <p>选择左侧记录，或新建一条</p>
      </div>
    </main>
  </div>

  <Modal v-if="showCreateOrg" title="新建组织" @close="showCreateOrg = false">
    <label class="field-label">组织名称</label>
    <input v-model="orgName" class="field" placeholder="例如：家庭 / 工作室" @keyup.enter="createOrg" />
    <p class="tip">组织密钥只存在于你的设备，服务端无法解密任何内容。</p>
    <p v-if="modalError" class="error">{{ modalError }}</p>
    <button class="submit" :disabled="busy" @click="createOrg">{{ busy ? '创建中…' : '创建' }}</button>
  </Modal>

  <Modal v-if="showJoin" title="用邀请串加入" @close="showJoin = false">
    <label class="field-label">邀请串</label>
    <textarea v-model="joinText" class="field textarea" rows="5" placeholder="kni1...." spellcheck="false" />
    <p class="tip">邀请串包含组织密钥，请通过可信渠道传输。</p>
    <p v-if="modalError" class="error">{{ modalError }}</p>
    <button class="submit" :disabled="busy" @click="joinOrg">{{ busy ? '加入中…' : '加入' }}</button>
  </Modal>

  <Modal v-if="showInvite" title="邀请成员" @close="showInvite = false">
    <div class="row-2">
      <div>
        <label class="field-label">有效小时</label>
        <input v-model.number="inviteHours" type="number" min="1" max="2160" class="field" />
      </div>
      <div>
        <label class="field-label">可用次数</label>
        <input v-model.number="inviteUses" type="number" min="1" max="1000" class="field" />
      </div>
    </div>

    <button class="submit" :disabled="busy" @click="createInvite">
      {{ busy ? '生成中…' : inviteText ? '重新生成' : '生成邀请串' }}
    </button>

    <template v-if="inviteText">
      <textarea class="field textarea invite" rows="5" readonly :value="inviteText" />
      <button class="submit secondary" @click="copy(inviteText, '邀请串已复制')">复制邀请串</button>
      <p class="tip">对方打开 Knot → 加入组织 → 粘贴即可。持有此串等于拥有该组织的读取权限。</p>
    </template>

    <p v-if="modalError" class="error">{{ modalError }}</p>
  </Modal>

  <Modal v-if="showMembers" title="成员" @close="showMembers = false">
    <ul class="members">
      <li v-for="m in members" :key="m.accountId">
        <span class="avatar small">{{ (m.displayName || m.accountId).slice(0, 1).toUpperCase() }}</span>
        <span class="member-main">
          <span>{{ m.displayName || '匿名成员' }}</span>
          <span class="mono">{{ m.accountId.slice(0, 6) }}…{{ m.accountId.slice(-4) }}</span>
        </span>
        <span class="role-pill">{{ m.role === 'owner' ? '创建者' : m.role === 'admin' ? '管理员' : '成员' }}</span>
      </li>
    </ul>
    <p v-if="modalError" class="error">{{ modalError }}</p>
  </Modal>

  <Modal v-if="showSettings" title="设置" @close="showSettings = false">
    <label class="field-label">服务端地址</label>
    <input v-model="serverInput" class="field mono" />
    <button class="submit secondary" :disabled="busy" @click="applyServer">保存并重连</button>

    <div class="divider" />

    <label class="field-label">我的身份串（唯一凭据，请离线备份）</label>
    <textarea class="field textarea mono" rows="3" readonly :value="session.identity?.identity ?? ''" />
    <div class="row-2">
      <button class="submit secondary" @click="copy(session.identity?.identity ?? '', '身份串已复制')">复制身份串</button>
      <button class="submit secondary" @click="copy(session.identity?.account_id ?? '', '账号 ID 已复制')">复制账号 ID</button>
    </div>

    <div class="divider" />
    <button class="submit danger-ghost" @click="logout">退出并清除本机身份</button>
    <p class="tip">退出只删除本机身份文件，笔记仍加密保存在本地数据库。</p>
  </Modal>

  <div v-if="toast" class="toast">{{ toast }}</div>
</template>

<style scoped>
.shell {
  display: grid;
  grid-template-columns: 224px 312px minmax(0, 1fr);
  height: 100%;
}

.boot {
  height: 100%;
  display: grid;
  place-items: center;
  color: var(--text-soft);
}

.sidebar {
  display: flex;
  flex-direction: column;
  gap: 14px;
  padding: 16px 12px;
  background: var(--bg-soft);
  border-right: 1px solid var(--border);
}

.brand {
  display: flex;
  align-items: center;
  gap: 8px;
  font-weight: 700;
  padding: 2px 6px 6px;
}

.mark {
  width: 26px;
  height: 26px;
  border-radius: 8px;
  background: var(--accent);
  color: #fff;
  display: grid;
  place-items: center;
  font-size: 13px;
}

.section-label {
  font-size: 11px;
  letter-spacing: 1px;
  color: var(--text-faint);
  padding: 0 8px;
}

.orgs {
  display: flex;
  flex-direction: column;
  gap: 2px;
  overflow: auto;
}

.org {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 8px 10px;
  border-radius: 8px;
  text-align: left;
}

.org:hover {
  background: var(--bg-hover);
}

.org.active {
  background: var(--bg-panel);
  box-shadow: var(--shadow);
}

.org-name {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.org-role {
  font-size: 10px;
  color: var(--text-faint);
  flex-shrink: 0;
}

.org-actions {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.org-actions button {
  text-align: left;
  padding: 7px 10px;
  border-radius: 8px;
  color: var(--text-soft);
  font-size: 13px;
}

.org-actions button:hover {
  background: var(--bg-hover);
  color: var(--text);
}

.spacer {
  flex: 1;
}

.account {
  display: flex;
  align-items: center;
  gap: 9px;
  padding: 8px;
  border-radius: 10px;
  text-align: left;
}

.account:hover {
  background: var(--bg-hover);
}

.avatar {
  width: 30px;
  height: 30px;
  border-radius: 50%;
  background: var(--accent-soft);
  color: var(--accent);
  display: grid;
  place-items: center;
  font-weight: 700;
  font-size: 12px;
}

.avatar.small {
  width: 24px;
  height: 24px;
  font-size: 11px;
}

.account-text {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.account-name {
  font-size: 12px;
}

.list {
  display: flex;
  flex-direction: column;
  background: var(--bg-panel);
  border-right: 1px solid var(--border);
  min-width: 0;
}

.list header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 16px 14px 8px;
}

h2 {
  margin: 0;
  font-size: 16px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.list-actions {
  display: flex;
  gap: 2px;
}

.ghost {
  font-size: 12px;
  color: var(--text-soft);
  padding: 4px 7px;
  border-radius: 6px;
}

.ghost:hover:not(:disabled) {
  background: var(--bg-hover);
  color: var(--text);
}

.ghost:disabled {
  opacity: 0.4;
  cursor: default;
}

.new-row {
  display: flex;
  gap: 6px;
  padding: 0 14px 10px;
}

.primary-soft {
  flex: 1;
  padding: 7px;
  border-radius: 8px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 13px;
}

.search-row {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 0 14px 10px;
}

.search {
  flex: 1;
  border: 1px solid var(--border);
  background: var(--bg);
  border-radius: 8px;
  padding: 6px 10px;
  font-size: 12.5px;
  outline: none;
}

.search:focus {
  border-color: var(--accent);
}

.search-count {
  font-size: 11px;
  color: var(--text-faint);
}

.items {
  flex: 1;
  overflow: auto;
  padding: 0 8px 8px;
}

.item {
  width: 100%;
  display: flex;
  gap: 9px;
  align-items: flex-start;
  padding: 9px 10px;
  border-radius: 9px;
  text-align: left;
}

.item:hover {
  background: var(--bg-soft);
}

.item.active {
  background: var(--accent-soft);
}

.item-icon {
  color: var(--text-faint);
  font-size: 12px;
  padding-top: 2px;
}

.item-main {
  flex: 1;
  min-width: 0;
}

.item-title {
  display: block;
  font-size: 13.5px;
  font-weight: 550;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.item-preview {
  display: block;
  font-size: 12px;
  color: var(--text-faint);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  margin-top: 2px;
}

.item-meta {
  font-size: 11px;
  color: var(--text-faint);
  display: flex;
  align-items: center;
  gap: 5px;
  flex-shrink: 0;
}

.dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: var(--accent);
  display: inline-block;
}

.list footer {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 8px 12px;
  border-top: 1px solid var(--border);
}

.sync {
  font-size: 12px;
  padding: 5px 10px;
  border-radius: 7px;
  background: var(--bg-soft);
  color: var(--text-soft);
}

.sync:hover:not(:disabled) {
  background: var(--bg-hover);
  color: var(--text);
}

.sync:disabled {
  opacity: 0.5;
}

.status {
  font-size: 11px;
  color: var(--text-faint);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.editor {
  min-width: 0;
  background: var(--bg-panel);
}

.empty-editor {
  height: 100%;
  display: grid;
  place-items: center;
  color: var(--text-faint);
}

.empty-hint {
  color: var(--text-faint);
  font-size: 12px;
  padding: 8px;
  margin: 0;
}

.back {
  display: none;
}

.field-label {
  display: block;
  font-size: 12px;
  color: var(--text-soft);
  margin: 12px 0 6px;
}

.field {
  width: 100%;
  border: 1px solid var(--border);
  background: var(--bg);
  border-radius: 9px;
  padding: 9px 11px;
  outline: none;
}

.field:focus {
  border-color: var(--accent);
}

.textarea {
  resize: vertical;
  line-height: 1.6;
}

.invite {
  margin-top: 12px;
  font-size: 11px;
  word-break: break-all;
}

.submit {
  width: 100%;
  margin-top: 14px;
  padding: 9px;
  border-radius: 9px;
  background: var(--accent);
  color: #fff;
  font-weight: 600;
}

.submit:disabled {
  opacity: 0.6;
}

.submit.secondary {
  background: var(--bg-soft);
  color: var(--text);
}

.submit.danger-ghost {
  background: transparent;
  color: var(--danger);
  border: 1px solid var(--border);
}

.tip {
  font-size: 12px;
  color: var(--text-faint);
  line-height: 1.6;
  margin: 10px 0 0;
}

.error {
  color: var(--danger);
  font-size: 12.5px;
  margin: 10px 0 0;
}

.row-2 {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 10px;
}

.divider {
  height: 1px;
  background: var(--border);
  margin: 18px 0 4px;
}

.members {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.members li {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 8px;
  border-radius: 8px;
}

.members li:hover {
  background: var(--bg-soft);
}

.member-main {
  display: flex;
  flex-direction: column;
  gap: 2px;
  flex: 1;
  min-width: 0;
}

.role-pill {
  font-size: 11px;
  color: var(--text-faint);
  background: var(--bg-soft);
  padding: 2px 8px;
  border-radius: 999px;
}

.toast {
  position: fixed;
  bottom: 24px;
  left: 50%;
  transform: translateX(-50%);
  background: var(--text);
  color: var(--bg);
  padding: 8px 16px;
  border-radius: 999px;
  font-size: 12.5px;
  box-shadow: var(--shadow);
  z-index: 100;
}

@media (max-width: 900px) {
  .shell {
    grid-template-columns: 1fr;
    grid-template-rows: auto 1fr;
  }

  .sidebar {
    flex-direction: row;
    align-items: center;
    gap: 8px;
    padding: 8px 10px;
    overflow-x: auto;
    border-right: none;
    border-bottom: 1px solid var(--border);
  }

  .section-label,
  .spacer,
  .account-text,
  .org-role,
  .brand span:last-child {
    display: none;
  }

  .orgs {
    flex-direction: row;
  }

  .org {
    white-space: nowrap;
  }

  .org-actions {
    flex-direction: row;
  }

  .list {
    border-right: none;
  }

  .editor {
    display: none;
  }

  .shell.mobile-editor .list {
    display: none;
  }

  .shell.mobile-editor .editor {
    display: block;
  }

  .back {
    display: block;
    padding: 12px 16px 0;
    color: var(--accent);
    font-size: 13px;
  }
}
</style>
