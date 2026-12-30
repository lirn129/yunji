<script setup lang="ts">
import { X } from 'lucide-vue-next'
import { computed, onMounted, reactive, ref } from 'vue'
import { api, errorMessage } from '../lib/api'
import type { AclRule, ItemRow, OrgDetail } from '../lib/types'
import { useSession } from '../stores/session'
import { sortMembers } from '../lib/members'

const props = defineProps<{ item: ItemRow }>()
const emit = defineEmits<{ close: []; saved: [] }>()
const session = useSession()

const loading = ref(true)
const saving = ref(false)
const error = ref('')
const canManage = ref(false)
const createdBy = ref('')
const members = ref<OrgDetail['members']>([])

const mode = ref<'everyone' | 'custom'>('everyone')
const everyoneRead = ref(true)
const everyoneEdit = ref(true)
const everyoneDelete = ref(false)
const everyoneAdd = ref(true)

interface CustomBits {
  canRead: boolean
  canEdit: boolean
  canDelete: boolean
  canAdd: boolean
}

const custom = reactive<Record<string, CustomBits>>({})

const manageableMembers = computed(() =>
  sortMembers(members.value.filter((m) => m.role !== 'owner' && m.accountId !== createdBy.value)),
)

function setBits(target: CustomBits, bits: Partial<CustomBits>) {
  Object.assign(target, bits)
}

onMounted(async () => {
  const org = session.currentOrg
  if (!org) return
  try {
    const [detail, acl] = await Promise.all([api.orgDetail(org.org_id), api.getAcl(org.org_id, props.item.item_id)])
    members.value = detail.data.members
    canManage.value = acl.data.canManage
    createdBy.value = acl.data.createdBy

    const everyoneRule = acl.data.rules.find((r) => r.principalType === 'everyone')
    const userRules = acl.data.rules.filter((r) => r.principalType === 'user')

    if (acl.data.rules.length === 0) {
      mode.value = 'everyone'
      everyoneRead.value = true
      everyoneEdit.value = true
      everyoneDelete.value = false
      everyoneAdd.value = true
    } else if (everyoneRule && userRules.length === 0) {
      mode.value = 'everyone'
      everyoneRead.value = everyoneRule.canRead
      everyoneEdit.value = everyoneRule.canEdit
      everyoneDelete.value = everyoneRule.canDelete
      everyoneAdd.value = everyoneRule.canAdd
    } else {
      mode.value = 'custom'
      for (const rule of userRules) {
        custom[rule.principalId] = {
          canRead: rule.canRead,
          canEdit: rule.canEdit,
          canDelete: rule.canDelete,
          canAdd: rule.canAdd,
        }
      }
    }
    for (const member of manageableMembers.value) {
      if (!custom[member.accountId]) {
        custom[member.accountId] = { canRead: true, canEdit: false, canDelete: false, canAdd: false }
      }
    }
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    loading.value = false
  }
})

async function save() {
  const org = session.currentOrg
  if (!org) return
  saving.value = true
  error.value = ''
  try {
    let rules: AclRule[]
    if (mode.value === 'everyone') {
      rules = [
        {
          principalType: 'everyone',
          principalId: '',
          canRead: everyoneRead.value,
          canEdit: everyoneEdit.value,
          canDelete: everyoneDelete.value,
          canAdd: everyoneAdd.value,
        },
      ]
    } else {
      rules = Object.entries(custom)
        .filter(([, bits]) => bits.canRead || bits.canEdit || bits.canDelete || bits.canAdd)
        .map(([accountId, bits]) => ({
          principalType: 'user' as const,
          principalId: accountId,
          ...bits,
        }))
      if (rules.length === 0) {
        rules = [{ principalType: 'everyone', principalId: '', canRead: false, canEdit: false, canDelete: false, canAdd: false }]
      }
    }
    await api.putAcl(org.org_id, props.item.item_id, rules)
    emit('saved')
    emit('close')
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <div class="dlg-overlay" @click.self="emit('close')">
    <div class="dlg dlg-md">
      <div class="dlg-head">
        <h3 class="dlg-title">条目权限</h3>
        <button class="dlg-close" title="关闭" @click="emit('close')"><X :size="16" /></button>
      </div>

      <p v-if="loading" class="hint">加载中…</p>

      <template v-else-if="!canManage">
        <p class="hint">只有条目创建者或组织管理员可以修改权限。</p>
        <div class="readonly">
          <div v-if="mode === 'everyone'">
            所有人：{{ everyoneRead ? '可查看' : '不可查看' }} ·
            {{ everyoneEdit ? '可编辑' : '不可编辑' }} ·
            {{ everyoneDelete ? '可删除' : '不可删除' }} ·
            {{ everyoneAdd ? '可加项' : '不可加项' }}
          </div>
          <div v-else>指定成员：{{ Object.keys(custom).filter((id) => custom[id].canEdit).length }} 人可编辑</div>
        </div>
      </template>

      <template v-else>
        <p class="tip">
          创建者与组织管理员始终拥有全部权限；这里的设置影响其他成员。
          服务端会强制执行「查看 / 编辑 / 删除」，被禁止查看的成员不会同步到该条目密文。
        </p>

        <div class="modes">
          <label :class="{ active: mode === 'everyone' }">
            <input v-model="mode" type="radio" value="everyone" />
            所有人
          </label>
          <label :class="{ active: mode === 'custom' }">
            <input v-model="mode" type="radio" value="custom" />
            指定成员
          </label>
        </div>

        <div v-if="mode === 'everyone'" class="bits">
          <label><input v-model="everyoneRead" type="checkbox" /> 可以查看</label>
          <label><input v-model="everyoneEdit" type="checkbox" /> 可以修改</label>
          <label><input v-model="everyoneDelete" type="checkbox" /> 可以删除</label>
          <label><input v-model="everyoneAdd" type="checkbox" /> 可以新增待办项</label>
        </div>

        <div v-else class="member-list">
          <p v-if="manageableMembers.length === 0" class="hint">组织里暂时没有其他成员。</p>
          <div v-for="member in manageableMembers" :key="member.accountId" class="member-row">
            <span class="member-name">
              {{ member.displayName || member.accountId.slice(0, 8) }}
              <span class="mono">{{ member.role === 'admin' ? '管理员' : '成员' }}</span>
            </span>
            <div class="member-bits">
              <label>
                <input
                  type="checkbox"
                  :checked="custom[member.accountId]?.canRead"
                  @change="setBits(custom[member.accountId], { canRead: ($event.target as HTMLInputElement).checked })"
                />
                看
              </label>
              <label>
                <input
                  type="checkbox"
                  :checked="custom[member.accountId]?.canEdit"
                  @change="setBits(custom[member.accountId], { canEdit: ($event.target as HTMLInputElement).checked })"
                />
                改
              </label>
              <label>
                <input
                  type="checkbox"
                  :checked="custom[member.accountId]?.canDelete"
                  @change="setBits(custom[member.accountId], { canDelete: ($event.target as HTMLInputElement).checked })"
                />
                删
              </label>
              <label>
                <input
                  type="checkbox"
                  :checked="custom[member.accountId]?.canAdd"
                  @change="setBits(custom[member.accountId], { canAdd: ($event.target as HTMLInputElement).checked })"
                />
                加
              </label>
            </div>
          </div>
          <p class="hint">未勾选的成员将无法修改/删除该条目；管理员不受限制。</p>
        </div>

        <p v-if="error" class="error">{{ error }}</p>
        <button class="submit" :disabled="saving" @click="save">
          {{ saving ? '保存中…' : '保存权限' }}
        </button>
      </template>
    </div>
  </div>
</template>

<style scoped>






.tip {
  font-size: 12px;
  color: var(--text-faint);
  line-height: 1.7;
  margin: 0 0 12px;
}

.modes {
  display: flex;
  gap: 6px;
  margin-bottom: 12px;
}

.modes label {
  flex: 1;
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  padding: 8px;
  border: 1px solid var(--border);
  border-radius: 9px;
  font-size: 13px;
  cursor: pointer;
}

.modes label.active {
  border-color: var(--accent);
  background: var(--accent-soft);
  color: var(--accent);
}

.bits {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 10px 12px;
  background: var(--bg-soft);
  border-radius: 9px;
  font-size: 13px;
}

.bits label,
.member-bits label {
  display: flex;
  align-items: center;
  gap: 6px;
  cursor: pointer;
}

.member-list {
  display: flex;
  flex-direction: column;
  gap: 4px;
  max-height: 240px;
  overflow: auto;
  border: 1px solid var(--border);
  border-radius: 9px;
  padding: 8px;
}

.member-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 4px 2px;
}

.member-name {
  display: flex;
  flex-direction: column;
  font-size: 13px;
}

.member-name .mono {
  font-size: 10px;
}

.member-bits {
  display: flex;
  gap: 10px;
  font-size: 12px;
  color: var(--text-soft);
}

.hint {
  color: var(--text-faint);
  font-size: 12px;
  margin: 8px 0 0;
}

.readonly {
  padding: 10px 12px;
  background: var(--bg-soft);
  border-radius: 9px;
  font-size: 13px;
}

.error {
  color: var(--danger);
  font-size: 12.5px;
  margin: 10px 0 0;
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
</style>
