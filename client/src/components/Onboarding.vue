<script setup lang="ts">
import { computed, ref } from 'vue'
import { ArrowRight, Check, FileText, Sparkles, UserPlus } from 'lucide-vue-next'

const props = defineProps<{ hasOrg: boolean }>()
const emit = defineEmits<{
  close: []
  'create-org': []
  invite: []
  'new-note': []
}>()

const step = ref(0)
const steps = computed(() => [
  {
    icon: Sparkles,
    title: '创建一个组织',
    desc: '组织是协作的基本单位。创建后你会得到一把只存在于设备的组织密钥，服务端无法解密内容。',
    action: '创建组织',
    enabled: !props.hasOrg,
    emit: 'create-org' as const,
  },
  {
    icon: UserPlus,
    title: '邀请成员',
    desc: '生成一条邀请串（可附二维码）。对方输入邀请串即可加入，不需要注册，也不需要你在线批准。',
    action: '去邀请',
    enabled: props.hasOrg,
    emit: 'invite' as const,
  },
  {
    icon: FileText,
    title: '写下第一条',
    desc: '笔记支持 Markdown，输入 # 加空格就是标题。待办可以设置到期时间与重复规则。',
    action: '新建笔记',
    enabled: props.hasOrg,
    emit: 'new-note' as const,
  },
])

const current = computed(() => steps.value[step.value])
const isLast = computed(() => step.value === steps.value.length - 1)

function run() {
  const action = current.value
  if (!action.enabled) return
  if (action.emit === 'create-org') emit('create-org')
  else if (action.emit === 'invite') emit('invite')
  else emit('new-note')
  emit('close')
}

function finish() {
  localStorage.setItem('knot.onboarded', '1')
  emit('close')
}
</script>

<template>
  <div class="dlg-overlay" @click.self="finish">
    <div class="dlg dlg-md onboard">
      <button class="skip" @click="finish">跳过</button>

      <div class="art">
        <span class="art-icon"><component :is="current.icon" :size="26" /></span>
      </div>

      <h3>{{ current.title }}</h3>
      <p class="desc">{{ current.desc }}</p>

      <div class="dots">
        <span v-for="(item, index) in steps" :key="item.title" :class="{ active: index === step }" />
      </div>

      <div class="actions">
        <button class="ghost" :disabled="step === 0" @click="step -= 1">上一步</button>
        <button v-if="!isLast" class="primary" @click="step += 1">
          下一步 <ArrowRight :size="14" />
        </button>
        <button v-else class="primary" :disabled="!current.enabled" @click="run">
          <Check :size="14" /> {{ current.action }}
        </button>
      </div>
    </div>
  </div>
</template>

<style scoped>
.onboard {
  text-align: center;
  padding: 26px 28px 24px;
  position: relative;
}

.skip {
  position: absolute;
  top: 16px;
  right: 18px;
  font-size: 11.5px;
  color: var(--text-faint);
}

.skip:hover {
  color: var(--text-soft);
}

.art {
  display: grid;
  place-items: center;
  margin: 6px 0 14px;
}

.art-icon {
  width: 62px;
  height: 62px;
  border-radius: 19px;
  display: grid;
  place-items: center;
  color: var(--accent-strong);
  background: linear-gradient(145deg, var(--accent-soft), #fff6ef);
  border: 1px solid var(--border);
  box-shadow: var(--shadow-sm);
}

h3 {
  margin: 0 0 8px;
  font-size: 18px;
  letter-spacing: -0.3px;
}

.desc {
  margin: 0 auto 16px;
  max-width: 340px;
  font-size: 12.5px;
  line-height: 1.8;
  color: var(--text-soft);
}

.dots {
  display: flex;
  justify-content: center;
  gap: 6px;
  margin-bottom: 18px;
}

.dots span {
  width: 6px;
  height: 6px;
  border-radius: 999px;
  background: var(--border-strong);
  transition: width 0.18s ease, background 0.18s ease;
}

.dots span.active {
  width: 18px;
  background: var(--accent);
}

.actions {
  display: flex;
  justify-content: space-between;
  gap: 8px;
}

.ghost {
  padding: 8px 14px;
  border-radius: 9px;
  color: var(--text-soft);
  background: var(--bg-soft);
  font-size: 12.5px;
}

.ghost:disabled {
  opacity: 0.4;
}

.primary {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  padding: 8px 16px;
  border-radius: 9px;
  background: var(--accent);
  color: #fff;
  font-size: 12.5px;
  font-weight: 600;
}

.primary:disabled {
  opacity: 0.5;
}

.primary:hover:not(:disabled) {
  background: var(--accent-strong);
}
</style>
