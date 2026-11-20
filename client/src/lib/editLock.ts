import { computed, ref } from 'vue'

/**
 * 「锁定编辑」：防止误改的软锁。
 * 锁状态写入 payload（随内容同步）；解锁只是当前编辑会话临时生效，离开条目后自动恢复只读。
 */
export function useEditLock(payload: { editingLocked?: boolean }, persist: () => Promise<void> | void) {
  const temporaryUnlock = ref(false)
  const confirming = ref(false)

  const locked = computed(() => payload.editingLocked === true)
  const readOnly = computed(() => locked.value && !temporaryUnlock.value)

  function lock() {
    payload.editingLocked = true
    temporaryUnlock.value = false
    void persist()
  }

  function removeLock() {
    payload.editingLocked = false
    temporaryUnlock.value = false
    void persist()
  }

  function requestUnlock() {
    if (readOnly.value) confirming.value = true
  }

  function confirmUnlock() {
    temporaryUnlock.value = true
    confirming.value = false
  }

  function cancelUnlock() {
    confirming.value = false
  }

  function relock() {
    temporaryUnlock.value = false
  }

  return {
    locked,
    readOnly,
    temporaryUnlock,
    confirming,
    lock,
    removeLock,
    requestUnlock,
    confirmUnlock,
    cancelUnlock,
    relock,
  }
}
