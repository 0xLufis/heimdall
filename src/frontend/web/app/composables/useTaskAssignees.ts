import { computed, ref } from 'vue'
import type { DirectoryUser } from '~/utils/taskAssignee'

/**
 * The user directory (`GET /api/users`) for the task assignee picker, read once per page load and shared by every
 * picker on the page. A failed read leaves the list empty (the picker still keeps and accepts free text) and says so.
 */
const users = ref<DirectoryUser[]>([])
const error = ref<string | null>(null)
let pending: Promise<void> | null = null

export function useTaskAssignees() {
  if (!pending && typeof $fetch !== 'undefined') {
    pending = $fetch<{ success?: boolean; users?: DirectoryUser[] }>('/api/users')
      .then((res) => {
        users.value = (res?.users ?? []).map(u => ({ id: u.id, name: u.name, email: u.email, banned: u.banned, organizations: u.organizations }))
        error.value = null
      })
      .catch(() => {
        error.value = 'The user directory could not be read: only free-text assignees can be entered.'
        pending = null
      })
  }
  const userIds = computed(() => new Set(users.value.map(u => u.id)))
  return { users, userIds, error, ready: () => pending ?? Promise.resolve() }
}

/** Forgets the cached directory (tests). */
export function resetTaskAssignees() {
  users.value = []
  error.value = null
  pending = null
}
