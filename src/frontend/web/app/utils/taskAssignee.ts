import type { SearchableSelectOption } from '~/lib/choice'
import type { TaskBoardTask, TaskBoardTaskInput } from './taskTracking'
import { currentAppLocale, translate } from '~/composables/useAppI18n'

/**
 * The assignee of a board task as a picker value: a person of the user directory (`auth.user.id`, sent as
 * `assigneeUserId`) or free text (a name from before people could be assigned, an external contractor; sent as
 * `assignee`). The picker (`SearchableSelect`) holds one string: '' unassigned, a user id, or `text:<name>` for the
 * task's current free text; text the user types that matches no option arrives as itself and is free text too.
 * Vue-free and unit-tested (tests/frontend/unit/TaskBoardPeopleAndComments.test.ts).
 */

export const FREE_TEXT_PREFIX = 'text:'

/** A user of the directory (`GET /api/users`) as far as the picker needs it. */
export interface DirectoryUser {
  id: string
  name?: string | null
  email?: string | null
  banned?: boolean
  organizations?: Array<{ id: string; name?: string | null }>
}

type AssigneeOf = Pick<TaskBoardTask, 'assignee' | 'assigneeUserId'>

/** The picker value of a task's assignee. */
export function assigneeValue(task: AssigneeOf): string {
  if (task.assigneeUserId) return task.assigneeUserId
  return task.assignee ? `${FREE_TEXT_PREFIX}${task.assignee}` : ''
}

/**
 * People the task can be assigned to: members of its organisation who are not suspended (a task without an
 * organisation: anyone), alphabetical; the current assignee is kept as an option even when the directory no longer
 * offers them, and a free-text assignee is offered as itself, so saving does not drop it.
 */
export function assigneeOptions(users: readonly DirectoryUser[], organizationId: string | null | undefined, current?: AssigneeOf | null): SearchableSelectOption<string>[] {
  const people = users
    .filter(u => !u.banned && (!organizationId || (u.organizations ?? []).some(o => o.id === organizationId)))
    .map(u => ({ id: u.id, label: u.name?.trim() || u.email || u.id, sublabel: u.email ?? undefined }))
    .sort((a, b) => a.label.localeCompare(b.label))
  if (current?.assigneeUserId && !people.some(p => p.id === current.assigneeUserId)) {
    people.unshift({ id: current.assigneeUserId, label: current.assignee || current.assigneeUserId, sublabel: translate(currentAppLocale(), 'tasks.assignee.current') })
  }
  if (!current?.assigneeUserId && current?.assignee) {
    people.unshift({ id: `${FREE_TEXT_PREFIX}${current.assignee}`, label: current.assignee, sublabel: translate(currentAppLocale(), 'tasks.assignee.freeText') })
  }
  return people
}

/**
 * The write that sets the picked assignee, or null when it is the current one: `{ assigneeUserId }` for a person,
 * `{ assignee }` for free text (kept or typed), `{ assignee: '' }` to unassign. A typed text the server recognises as a
 * member's id or e-mail is stored as that person.
 */
export function assigneeChange(value: string | null | undefined, current: AssigneeOf | null | undefined, userIds: ReadonlySet<string>): Pick<TaskBoardTaskInput, 'assignee' | 'assigneeUserId'> | null {
  const picked = (value ?? '').trim()
  const now = current ? assigneeValue(current) : ''
  if (picked === now) return null
  if (!picked) return now ? { assignee: '' } : null
  if (picked.startsWith(FREE_TEXT_PREFIX)) {
    const text = picked.slice(FREE_TEXT_PREFIX.length).trim()
    return text ? { assignee: text } : (now ? { assignee: '' } : null)
  }
  if (userIds.has(picked) || picked === current?.assigneeUserId) return { assigneeUserId: picked }
  if (!current?.assigneeUserId && picked === current?.assignee) return null
  return { assignee: picked }
}

/** The name the picker shows for a value (the person's name, the free text, or the typed text). */
export function assigneeLabel(value: string, users: readonly DirectoryUser[]): string {
  if (!value) return ''
  if (value.startsWith(FREE_TEXT_PREFIX)) return value.slice(FREE_TEXT_PREFIX.length)
  const user = users.find(u => u.id === value)
  return user ? (user.name?.trim() || user.email || user.id) : value
}

/** Up to two initials of a name ("Ada Lovelace" -> "AL"), for the avatar. */
export function initialsOf(name: string | null | undefined): string {
  // Words that do not start with a letter or digit ("(Demo)") give no initial (r9 B6: "A(").
  const words = (name ?? '').trim().split(/[\s.@_-]+/).filter(w => /^[\p{L}\p{N}]/u.test(w))
  if (words.length === 0) return '?'
  const letters = words.length === 1 ? words[0]!.slice(0, 2) : `${words[0]![0]}${words[words.length - 1]![0]}`
  return letters.toUpperCase()
}
