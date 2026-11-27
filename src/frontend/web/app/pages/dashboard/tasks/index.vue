<script setup lang="ts">
import { onReconnectRefresh } from '~/composables/useConnectivity'
import { formatDate } from '~/utils/dateFormat'
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import {
  SquareKanban, Plus, RefreshCw, Trash2, CalendarClock, User, Link2, X, Search, Flag, Activity,
  ArrowDownWideNarrow, ArrowUpNarrowWide, FilterX, AlertTriangle, Lock, MessageSquare
} from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import DatePicker from '~/components/base/DatePicker.vue'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { Chip, ChipGroup } from '~/components/ui/chip'
import { NativeSelect } from '~/components/ui/native-select'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { priorityOptions, severityOptions } from '~/utils/levelOptions'
import SkeletonPageHeader from '~/components/skeletons/SkeletonPageHeader.vue'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { useAuthSession } from '~/composables/useAuthSession'
import { hasPlantWideAccess } from '~/utils/roles'
import { useTaskAssignees } from '~/composables/useTaskAssignees'
import { useTaskBoardLive } from '~/composables/useTaskBoardLive'
import { LIVE_RELOAD_THRESHOLD, type TaskBoardChangeBatch } from '~/utils/taskBoardLive'
import TaskBoardNav from '~/components/tasks/TaskBoardNav.vue'
import TaskAssigneeSelect from '~/components/tasks/TaskAssigneeSelect.vue'
import TaskAssigneeAvatar from '~/components/tasks/TaskAssigneeAvatar.vue'
import { assigneeChange, assigneeValue } from '~/utils/taskAssignee'
import MentionChip from '~/components/tasks/MentionChip.vue'
import TaskLinksEditor from '~/components/tasks/TaskLinksEditor.vue'
import SearchableTargetCombobox from '~/components/common/SearchableTargetCombobox.vue'
import MentionTextarea from '~/components/tasks/MentionTextarea.vue'
import { mentionKindLabel, parseMentionFilter } from '~/utils/taskMentions'
import { fetchErrorMessage, fetchErrorStatus } from '~/utils/fetchError'
import {
  TASK_BOARD_COLUMNS, blockerList, doneRefusalReason, statusCategoryLabel, openBlockers, taskBoardApi, taskMoveErrorMessage, taskReadOnlyReason,
  type TaskBoardStatus, type TaskBoardTask, type TaskBoardTaskInput, type TaskPriority, type TaskSeverity
} from '~/utils/taskTracking'
import {
  TASK_PRIORITIES, TASK_SEVERITIES, TASK_SORT_OPTIONS, UNASSIGNED,
  activeFilterCount, assigneesOf, emptyFilters, isOverdue, isTaskBlocked, loadViewPrefs, matchesFilters, naturalDir, parseViewPrefs,
  priorityBadge, saveViewPrefs, severityBadge, sortTasks,
  type TaskBoardViewPrefs, type TaskSortKey
} from '~/utils/taskBoardView'
import { useAppI18n } from '~/composables/useAppI18n'

/**
 * Heimdall task board: native tasks in To do / In progress / Done, as a kanban board or one sortable list.
 * Tasks carry a priority (urgency, the ticket vocabulary) and a severity (impact). Sorting (priority, severity,
 * state, due date, created, key, title or the manual drag order) and the view are kept in the URL and per
 * browser. Tasks can be linked to maintenance tickets (ticket detail, "Linked tasks"); moving a task to Done
 * updates its tickets at once and closes a Resolved ticket whose last blocking task it was.
 */
definePageMeta({
  layout: 'shadcn-dashboard'
})

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

const route = useRoute()
const router = useRouter()
const tasks = ref<TaskBoardTask[]>([])
const loading = ref(false)
const loadError = ref<string | null>(null)
const filters = ref(emptyFilters())
const dragging = ref<string | null>(null)
const dropTarget = ref<TaskBoardStatus | null>(null)
const selectedId = ref<string | null>(null)
const showCreate = ref(false)
const emptyDraft = () => ({
  title: '', description: '', assignee: '', dueAt: '', priority: 'Medium' as TaskPriority, severity: 'Moderate' as TaskSeverity,
  // Optional links applied right after the task is created.
  blockedBy: null as string | null, ticket: null as { id: string, label: string } | null, ticketQuery: ''
})
const draft = ref(emptyDraft())
const edit = ref({ title: '', description: '', assignee: '', dueAt: '', priority: 'Medium' as TaskPriority, severity: 'Moderate' as TaskSeverity })
const saving = ref(false)
// Assignee pickers: the user directory; "My tasks": the signed-in user.
const { userIds } = useTaskAssignees()
const { user: viewer, activeOrg, userRole } = useAuthSession()
/** Why the viewer may not edit, move or delete a task (a shared task for an organisation user), or null. */
const readOnlyReason = (task: TaskBoardTask | null | undefined) => taskReadOnlyReason(task, hasPlantWideAccess(userRole.value))

// The URL wins (shared links); otherwise the browser's last choice (applied on mount, the server cannot read it).
const queryPrefs = () => ({ view: route.query.view, sort: route.query.sort, dir: route.query.dir })
const prefs = ref<TaskBoardViewPrefs>(parseViewPrefs(queryPrefs()))

const { showSkeleton, track: trackInitialLoad } = useInitialLoad(() => tasks.value.length > 0)

const now = ref(Date.now())
const visible = computed(() => tasks.value.filter(t => matchesFilters(t, filters.value, now.value, viewer.value)))
const filterCount = computed(() => activeFilterCount(filters.value))
const assignees = computed(() => assigneesOf(tasks.value))
const sorted = computed(() => sortTasks(visible.value, prefs.value.sort, prefs.value.dir))

const columns = computed(() => TASK_BOARD_COLUMNS.map((c) => {
  const shown = sorted.value.filter(t => t.status === c.id)
  const total = tasks.value.filter(t => t.status === c.id).length
  return { ...c, tasks: shown, total, overdue: shown.filter(t => isOverdue(t, now.value)).length }
}))

const selected = computed(() => tasks.value.find(t => t.id === selectedId.value) ?? null)
const selectedReadOnly = computed(() => readOnlyReason(selected.value))
const sortLabel = computed(() => tEnum('tasks.sort', prefs.value.sort))

const PRIORITY_OPTIONS = computed(() => priorityOptions<TaskPriority>(undefined, v => tEnum('tickets.priority', v)))
const SEVERITY_OPTIONS = computed(() => severityOptions<TaskSeverity>()
  .map(o => ({ ...o, label: tEnum('tickets.taskSeverity', o.value), title: tEnum('tickets.taskSeverityHint', o.value) })))
const LINK_FILTER_OPTIONS = computed(() => [{ value: 'linked', label: t('tasks.board.linked') }, { value: 'unlinked', label: t('tasks.board.notLinked') }])
const BLOCKED_FILTER_OPTIONS = computed(() => [{ value: 'blocked', label: t('tasks.words.blocked') }, { value: 'unblocked', label: t('tasks.board.notBlocked') }])
/** Tooltip of a card's "Blocked" badge: the blockers that are not done. */
const blockedTitle = (task: TaskBoardTask) => t('tasks.board.blockedTitle', { blockers: blockerList(openBlockers(task)) })
/** "Severity Major: A station or quality is significantly affected." under the pickers. */
const severityHint = (severity: TaskSeverity) => t('tasks.words.severityHint', { severity: tEnum('tickets.taskSeverity', severity), hint: tEnum('tickets.taskSeverityHint', severity) })
const assigneeOptions = computed(() => [
  { id: UNASSIGNED, label: t('tasks.words.unassigned') },
  ...assignees.value.map(a => ({ id: a, label: a }))
])
/** Sortable list columns; the header is the sort key's label (`tasks.sort`). */
const LIST_SORT_COLUMNS = [{ id: 'key' }, { id: 'title' }, { id: 'status' }, { id: 'priority' }, { id: 'severity' }] as const

/** `?mentions=kind:id` ("show tasks mentioning this"): the server filters, description and comments alike. */
const mentionFilter = computed(() => {
  const raw = typeof route.query.mentions === 'string' ? route.query.mentions : ''
  return raw ? { raw, target: parseMentionFilter(raw) } : null
})
/** The mentioned object's name as the loaded tasks know it, else its kind and id. */
const mentionFilterLabel = computed(() => {
  const target = mentionFilter.value?.target
  if (!target) return ''
  const hit = tasks.value.flatMap(t => t.mentions).find(m => m.kind === target.kind && m.id.toLowerCase() === target.id.toLowerCase())
  return `${mentionKindLabel(target.kind)} ${hit?.label ?? target.id}`
})
function clearMentionFilter() {
  router.replace({ query: { ...route.query, mentions: undefined } })
}

async function load() {
  loading.value = true
  loadError.value = null
  try {
    const filter = mentionFilter.value
    if (filter && !filter.target) throw new Error(t('tasks.board.badMentionFilter', { raw: filter.raw }))
    tasks.value = await taskBoardApi.list(filter?.target ? { mentions: `${filter.target.kind}:${filter.target.id}` } : undefined)
    now.value = Date.now()
    selectFromQuery()
  } catch (err) {
    loadError.value = fetchErrorMessage(err, t('tasks.board.loadFailed'))
  } finally {
    loading.value = false
  }
}

function selectFromQuery() {
  const wanted = typeof route.query.task === 'string' ? route.query.task : null
  if (!wanted) return
  const task = tasks.value.find(t => t.taskKey === wanted || t.id === wanted)
  if (task) select(task)
}

onMounted(() => {
  if (!route.query.view && !route.query.sort) prefs.value = loadViewPrefs()
  trackInitialLoad(load())
})
onReconnectRefresh(() => load())
watch(() => route.query.task, selectFromQuery)
watch(() => route.query.mentions, () => { void load() })

/**
 * Live updates (hub `TaskBoardChanged`, coalesced): the named tasks are re-read one by one (a deleted or no longer
 * visible one leaves the board, a new one joins it); a large burst, or a board filtered by the server (mentions),
 * reloads the list once instead.
 */
async function applyLive(batch: TaskBoardChangeBatch) {
  if (mentionFilter.value || batch.ids.size > LIVE_RELOAD_THRESHOLD) {
    await load()
    return
  }
  if (batch.deleted.size) tasks.value = tasks.value.filter(t => !batch.deleted.has(t.id))
  await Promise.all([...batch.ids].filter(id => !batch.deleted.has(id)).map(async (id) => {
    try {
      const fresh = await taskBoardApi.get(id)
      tasks.value = tasks.value.some(t => t.id === fresh.id) ? tasks.value.map(t => (t.id === fresh.id ? fresh : t)) : [...tasks.value, fresh]
    } catch (err) {
      if (fetchErrorStatus(err) === 404) tasks.value = tasks.value.filter(t => t.id !== id)
    }
  }))
  if (selectedId.value && !tasks.value.some(t => t.id === selectedId.value)) closeDetail()
}
const live = useTaskBoardLive((batch) => { void applyLive(batch) })
onBeforeUnmount(() => live.stop())

function setPrefs(next: Partial<TaskBoardViewPrefs>) {
  prefs.value = { ...prefs.value, ...next }
  saveViewPrefs(prefs.value)
  const { view, sort, dir } = prefs.value
  router.replace({
    query: {
      ...route.query,
      view: view === 'board' ? undefined : view,
      sort: sort === 'manual' ? undefined : sort,
      dir: dir === naturalDir(sort) ? undefined : dir
    }
  })
}

function setSort(sort: TaskSortKey) {
  setPrefs({ sort, dir: naturalDir(sort) })
}

/** List header click: a new key starts in its natural direction, the same key flips it. */
function sortBy(sort: TaskSortKey) {
  if (prefs.value.sort === sort) setPrefs({ dir: prefs.value.dir === 'asc' ? 'desc' : 'asc' })
  else setSort(sort)
}

function ariaSort(sort: TaskSortKey) {
  if (prefs.value.sort !== sort) return 'none'
  return prefs.value.dir === 'asc' ? 'ascending' : 'descending'
}

function select(task: TaskBoardTask) {
  selectedId.value = task.id
  edit.value = {
    title: task.title,
    description: task.description ?? '',
    assignee: assigneeValue(task),
    dueAt: task.dueAt ? task.dueAt.slice(0, 10) : '',
    priority: task.priority ?? 'Medium',
    severity: task.severity ?? 'Moderate'
  }
}

function closeDetail() {
  selectedId.value = null
  if (route.query.task) router.replace({ query: { ...route.query, task: undefined } })
}

function replace(updated: TaskBoardTask) {
  tasks.value = tasks.value.map(t => (t.id === updated.id ? updated : t))
}

/** A link of `updated` changed in the side panel: the tasks on the other end of a changed dependency are re-read. */
async function onLinksChanged(updated: TaskBoardTask) {
  const before = tasks.value.find(t => t.id === updated.id)
  replace(updated)
  const ends = (t?: TaskBoardTask) => new Set([...(t?.blockedBy ?? []), ...(t?.blocks ?? [])].map(r => r.id))
  const was = ends(before)
  const now = ends(updated)
  const changed = [...new Set([...was, ...now])].filter(id => was.has(id) !== now.has(id))
  for (const id of changed) {
    try {
      replace(await taskBoardApi.get(id))
    } catch {
      // The live update (TaskBoardChanged) or the next load brings it; the edited task itself is already current.
    }
  }
}

/**
 * A task that changed status may block or unblock the tasks waiting for it: they are re-read at once, so their
 * Blocked badge follows without a refresh (the hub's TaskBoardChanged names them too, for other boards).
 */
async function refreshDependants(task: TaskBoardTask) {
  await Promise.all((task.blocks ?? []).filter(r => tasks.value.some(t => t.id === r.id)).map(async (r) => {
    try {
      replace(await taskBoardApi.get(r.id))
    } catch {
      // The live update or the next load brings it.
    }
  }))
}

/** Opens the side panel on the task's links (the card's link button). */
const linksPanel = ref<HTMLElement | null>(null)
async function openLinks(task: TaskBoardTask) {
  select(task)
  await nextTick()
  // Scrolled to, not focused: focusing the ticket search opens its list over the pickers below it.
  linksPanel.value?.scrollIntoView({ block: 'nearest', behavior: 'smooth' })
}

function closedTicketsNote(before: TaskBoardTask, after: TaskBoardTask) {
  const closed = after.linkedTickets.filter(l => l.status === 'Closed' && before.linkedTickets.find(b => b.ticketId === l.ticketId)?.status !== 'Closed')
  if (closed.length) toast.success(t('tasks.toast.closedTickets', { tickets: closed.map(c => c.ticketNumber ?? c.title).join(', ') }))
}

/** Bumped when a move is refused: the state selects re-render with the task's real state (a native select keeps the picked one). */
const resetStateSelects = ref(0)

async function move(task: TaskBoardTask, status: TaskBoardStatus) {
  if (task.status === status) return
  // A shared task cannot be dragged or re-stated by an organisation user; refuse here rather than with a 403.
  const readOnly = readOnlyReason(task)
  if (readOnly) {
    toast.error(readOnly)
    resetStateSelects.value++
    return
  }
  // A blocked task cannot be done: say why before asking (the server's 409 TaskBlocked stays the authority).
  const refusal = status === 'Done' ? doneRefusalReason(task) : null
  if (refusal) {
    toast.error(refusal)
    resetStateSelects.value++
    return
  }
  const before = { ...task, linkedTickets: [...task.linkedTickets] }
  replace({ ...task, status })
  try {
    const updated = await taskBoardApi.move(task.id, status)
    replace(updated)
    closedTicketsNote(before, updated)
    await refreshDependants(updated)
  } catch (err) {
    replace(before)
    resetStateSelects.value++
    toast.error(taskMoveErrorMessage(err, t('tasks.toast.moveFailed')))
  }
}

/**
 * Quick edit of one field (list view): priority and severity optimistic, rolled back when the backend refuses; the
 * assignee shows once the server has resolved it (a typed e-mail can become a person).
 */
async function patch(task: TaskBoardTask, body: Pick<TaskBoardTaskInput, 'priority' | 'severity' | 'assignee' | 'assigneeUserId'>) {
  if (readOnlyReason(task)) return
  const before = task
  if (body.priority || body.severity) replace({ ...task, ...(body.priority ? { priority: body.priority } : {}), ...(body.severity ? { severity: body.severity } : {}) })
  try {
    const updated = await taskBoardApi.update(task.id, body)
    replace(updated)
    if (selectedId.value === task.id) {
      if (body.priority) edit.value.priority = body.priority
      if (body.severity) edit.value.severity = body.severity
      if (body.assignee !== undefined || body.assigneeUserId !== undefined) edit.value.assignee = assigneeValue(updated)
    }
  } catch (err) {
    replace(before)
    toast.error(fetchErrorMessage(err, t('tasks.toast.changeFailed')))
  }
}

function onDragStart(task: TaskBoardTask, event: DragEvent) {
  dragging.value = task.id
  event.dataTransfer?.setData('text/plain', task.id)
}

function onDrop(status: TaskBoardStatus, event: DragEvent) {
  const id = event.dataTransfer?.getData('text/plain') || dragging.value
  dragging.value = null
  dropTarget.value = null
  const task = tasks.value.find(t => t.id === id)
  if (task) move(task, status)
}

function dueText(task: TaskBoardTask) {
  if (!task.dueAt) return null
  return { text: formatDate(task.dueAt), overdue: isOverdue(task, now.value) }
}

function patchAssignee(task: TaskBoardTask, value: string) {
  const change = assigneeChange(value, task, userIds.value)
  if (change) void patch(task, change)
}

/** Tasks the new task can wait for: the active organisation's, as the new task will belong to it. */
const createBlockerOptions = computed(() => tasks.value
  .filter(t => (t.organizationId ?? null) === (activeOrg.value?.id ?? null))
  .map(c => ({ id: c.id, label: `${c.taskKey ?? t('tasks.words.task')} · ${c.title}`, sublabel: statusLabel(c.status) })))

async function searchTicketsForDraft(query: string) {
  const q = query.trim()
  if (q.length < 2) return []
  return (await taskBoardApi.mentionTargets(q, ['ticket'], 10)).map(c => ({ id: c.id, label: c.label, sublabel: c.detail ?? undefined }))
}

function onDraftTicketPicked(item: { id: string, label: string, isCustom?: boolean }) {
  draft.value.ticket = item.isCustom ? null : { id: item.id, label: item.label }
}

function onDraftTicketTyped(value: string) {
  draft.value.ticketQuery = value
  if (draft.value.ticket && draft.value.ticket.label !== value) draft.value.ticket = null
}

/**
 * Applies the links chosen in the create form. The task exists already: a refused link is reported and the task
 * stays, to be linked from its side panel.
 */
async function linkCreated(created: TaskBoardTask, blockedBy: string | null, ticket: { id: string, label: string } | null) {
  if (!blockedBy && !ticket) return
  try {
    if (blockedBy) await taskBoardApi.addBlocker(created.id, blockedBy)
    if (ticket) await taskLinksApi.add(ticket.id, { keyOrUrl: created.taskKey ?? created.id, provider: 'heimdall', blocksClosure: true })
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tasks.toast.createdLinkFailed', { key: created.taskKey ?? t('tasks.words.theTask') })))
  }
  try {
    await onLinksChanged(await taskBoardApi.get(created.id))
  } catch {
    // The task is on the board; its links appear with the next live update or load.
  }
}

/**
 * The create form takes the focus when it opens (its title was 11 Tab stops away behind the filter chips); Escape
 * or Cancel closes it, and the focus returns to "New task", also after a task was created (r9 F1).
 */
function focusById(id: string) {
  void nextTick(() => {
    if (typeof document !== 'undefined') document.getElementById(id)?.focus()
  })
}
function toggleCreate() {
  showCreate.value = !showCreate.value
  if (showCreate.value) focusById('task-create-title')
}
function closeCreate() {
  showCreate.value = false
  focusById('task-board-new')
}
function onCreateKeydown(event: KeyboardEvent) {
  // A picker inside the form (mention, assignee) closes itself first and marks the key as handled.
  if (event.key !== 'Escape' || event.defaultPrevented) return
  event.preventDefault()
  closeCreate()
}

async function createTask() {
  if (!draft.value.title.trim()) return
  saving.value = true
  try {
    const created = await taskBoardApi.create({
      title: draft.value.title.trim(),
      description: draft.value.description.trim() || undefined,
      ...(assigneeChange(draft.value.assignee, null, userIds.value) ?? {}),
      dueAt: draft.value.dueAt ? new Date(`${draft.value.dueAt}T12:00:00Z`).toISOString() : null,
      priority: draft.value.priority,
      severity: draft.value.severity
    })
    tasks.value = [...tasks.value, created]
    const { blockedBy, ticket } = draft.value
    draft.value = emptyDraft()
    closeCreate()
    toast.success(t('tasks.toast.created', { key: created.taskKey ?? t('tasks.words.task') }))
    await linkCreated(created, blockedBy, ticket)
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tasks.toast.createFailed')))
  } finally {
    saving.value = false
  }
}

async function saveEdit() {
  const task = selected.value
  if (!task || selectedReadOnly.value || !edit.value.title.trim()) return
  saving.value = true
  try {
    const updated = await taskBoardApi.update(task.id, {
      title: edit.value.title.trim(),
      description: edit.value.description,
      ...(assigneeChange(edit.value.assignee, task, userIds.value) ?? {}),
      dueAt: edit.value.dueAt ? new Date(`${edit.value.dueAt}T12:00:00Z`).toISOString() : undefined,
      clearDueAt: !edit.value.dueAt,
      priority: edit.value.priority,
      severity: edit.value.severity
    })
    replace(updated)
    toast.success(t('tasks.toast.saved'))
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tasks.toast.saveFailed')))
  } finally {
    saving.value = false
  }
}

async function removeTask(task: TaskBoardTask) {
  try {
    await taskBoardApi.remove(task.id)
    tasks.value = tasks.value.filter(t => t.id !== task.id)
    if (selectedId.value === task.id) closeDetail()
    toast.success(t('tasks.toast.deleted', { key: task.taskKey ?? t('tasks.words.task') }))
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tasks.toast.deleteFailed')))
  }
}

const statusLabel = (status: TaskBoardStatus) => statusCategoryLabel(status)
</script>

<template>
  <div class="space-y-6 pb-12">
    <template v-if="showSkeleton">
      <SkeletonPageHeader :actions="2" />
      <SkeletonCardGrid :count="3" grid-class="grid-cols-1 md:grid-cols-3 gap-4" card-class="h-96" />
    </template>
    <template v-else>
      <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 border-b border-border pb-5">
        <div>
          <h1 class="text-2xl font-semibold tracking-tight text-foreground flex items-center gap-3">
            <SquareKanban class="h-6 w-6 shrink-0 text-muted-foreground" />
            <span>{{ t('nav.items.taskBoard') }}</span>
          </h1>
          <p class="text-sm text-muted-foreground mt-1">
            {{ t('tasks.board.subtitle') }}
          </p>
        </div>
        <div class="flex flex-wrap items-center gap-2">
          <TaskBoardNav :current="prefs.view" in-place @update:view="setPrefs({ view: $event })" />
          <div class="relative">
            <Search class="absolute left-2 top-1/2 -translate-y-1/2 size-3.5 text-muted-foreground" />
            <Input v-model="filters.text" :placeholder="t('tasks.board.search')" :aria-label="t('tasks.board.search')" class="h-8 pl-7 text-xs w-48" data-testid="task-board-search" />
          </div>
          <Button variant="outline" size="sm" class="h-8 gap-1.5 text-xs" :disabled="loading" @click="load">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': loading }" /> {{ t('common.actions.refresh') }}
          </Button>
          <Button id="task-board-new" size="sm" class="h-8 gap-1.5 text-xs" data-testid="task-board-new" :aria-expanded="showCreate" @click="toggleCreate">
            <Plus class="size-3.5" /> {{ t('tasks.board.newTask') }}
          </Button>
        </div>
      </div>

      <!-- View, sort and filters -->
      <div class="flex flex-wrap items-center gap-2" data-testid="task-board-toolbar">
        <label class="flex items-center gap-1 text-xs text-muted-foreground">
          {{ t('tasks.board.sort') }}
          <NativeSelect :model-value="prefs.sort" size="sm" :aria-label="t('tasks.board.sortBy')" data-testid="task-sort" @update:model-value="setSort($event as TaskSortKey)">
            <option v-for="o in TASK_SORT_OPTIONS" :key="o.id" :value="o.id">{{ tEnum('tasks.sort', o.id) }}</option>
          </NativeSelect>
        </label>
        <Button
          variant="outline" size="sm" class="h-8 gap-1 text-xs"
          :aria-label="t('tasks.board.sortDirection', { direction: prefs.dir === 'asc' ? t('tasks.board.ascending') : t('tasks.board.descending') })"
          data-testid="task-sort-dir"
          @click="setPrefs({ dir: prefs.dir === 'asc' ? 'desc' : 'asc' })"
        >
          <ArrowUpNarrowWide v-if="prefs.dir === 'asc'" class="size-3.5" />
          <ArrowDownWideNarrow v-else class="size-3.5" />
          {{ prefs.dir === 'asc' ? t('tasks.board.asc') : t('tasks.board.desc') }}
        </Button>
        <span class="ml-auto text-xs text-muted-foreground" data-testid="task-board-summary">
          {{ t('tasks.board.summary', { shown: visible.length, total: tasks.length, sort: sortLabel }) }}
        </span>
      </div>

      <!-- Filters -->
      <div class="flex flex-wrap items-center gap-x-4 gap-y-2" data-testid="task-board-filters">
        <div class="w-44">
          <SearchableSelect
            v-model="filters.assignee"
            :options="assigneeOptions"
            size="sm"
            clearable
            empty-value=""
            :placeholder="t('tasks.board.anyAssignee')"
            :aria-label="t('tasks.board.filterAssignee')"
            data-testid="task-filter-assignee"
          />
        </div>
        <div class="flex items-center gap-1.5">
          <span class="text-xs text-muted-foreground">{{ t('tasks.words.priority') }}</span>
          <ChipGroup v-model="filters.priority" :options="PRIORITY_OPTIONS" deselectable empty-value="" size="sm" :aria-label="t('tasks.board.filterPriority')" data-testid="task-filter-priority" />
        </div>
        <div class="flex items-center gap-1.5">
          <span class="text-xs text-muted-foreground">{{ t('tasks.words.severity') }}</span>
          <ChipGroup v-model="filters.severity" :options="SEVERITY_OPTIONS" deselectable empty-value="" size="sm" :aria-label="t('tasks.board.filterSeverity')" data-testid="task-filter-severity" />
        </div>
        <ChipGroup v-model="filters.linked" :options="LINK_FILTER_OPTIONS" deselectable empty-value="" size="sm" :aria-label="t('tasks.board.filterLinked')" data-testid="task-filter-linked" />
        <ChipGroup v-model="filters.blocked" :options="BLOCKED_FILTER_OPTIONS" deselectable empty-value="" size="sm" :aria-label="t('tasks.board.filterBlocked')" data-testid="task-filter-blocked" />
        <Chip v-model="filters.overdueOnly" size="sm" data-testid="task-filter-overdue">{{ t('tasks.board.overdueOnly') }}</Chip>
        <Chip
          v-model="filters.mine" size="sm" :disabled="!viewer?.id" data-testid="task-filter-mine"
          :title="t('tasks.board.myTasksTitle')"
        >{{ t('tasks.board.myTasks') }}</Chip>
        <Button v-if="filterCount" variant="ghost" size="sm" class="h-8 gap-1 text-xs" data-testid="task-filter-clear" @click="filters = emptyFilters()">
          <FilterX class="size-3.5" /> {{ t('tasks.board.clearFilters', { count: filterCount }) }}
        </Button>
      </div>

      <div v-if="mentionFilter" class="flex flex-wrap items-center gap-2 rounded-md border border-primary/30 bg-primary/5 px-3 py-2 text-xs" data-testid="task-filter-mentions">
        <span>{{ t('tasks.board.mentionFilter') }} <strong>{{ mentionFilterLabel || mentionFilter.raw }}</strong></span>
        <Button variant="ghost" size="sm" class="h-6 gap-1 text-xs" data-testid="task-filter-mentions-clear" @click="clearMentionFilter"><X class="size-3" />{{ t('tasks.board.showAll') }}</Button>
      </div>

      <p v-if="loadError" class="text-sm text-rose-600 dark:text-rose-400">{{ loadError }}</p>

      <div v-if="showCreate" role="group" :aria-label="t('tasks.board.newTask')" class="rounded-lg border border-border bg-card p-4 space-y-3 max-w-3xl" data-testid="task-board-create" @keydown="onCreateKeydown">
        <div class="grid grid-cols-1 md:grid-cols-4 gap-2">
          <Input id="task-create-title" v-model="draft.title" :placeholder="t('tasks.words.title')" :aria-label="t('tasks.words.title')" class="h-8 text-xs md:col-span-4" data-testid="task-create-title" @keydown.enter="createTask" />
          <TaskAssigneeSelect v-model="draft.assignee" :organization-id="activeOrg?.id ?? null" size="sm" class="md:col-span-2" data-testid="task-create-assignee" />
          <DatePicker v-model="draft.dueAt" class="md:col-span-2" :aria-label="t('tasks.words.dueDate')" :placeholder="t('tasks.words.dueDate')" />
          <div class="md:col-span-2 flex items-center gap-2">
            <span class="text-xs text-muted-foreground w-20 shrink-0 truncate">{{ t('tasks.words.priority') }}</span>
            <SegmentedControl v-model="draft.priority" :options="PRIORITY_OPTIONS" block :aria-label="t('tasks.words.priority')" data-testid="task-create-priority" />
          </div>
          <div class="md:col-span-2 flex items-center gap-2">
            <span class="text-xs text-muted-foreground w-20 shrink-0 truncate">{{ t('tasks.words.severity') }}</span>
            <SegmentedControl v-model="draft.severity" :options="SEVERITY_OPTIONS" block :aria-label="t('tasks.words.severity')" data-testid="task-create-severity" />
          </div>
        </div>
        <div class="grid grid-cols-1 md:grid-cols-2 gap-2" data-testid="task-create-links">
          <SearchableSelect
            v-model="draft.blockedBy" :options="createBlockerOptions" size="sm" clearable
            :placeholder="t('tasks.create.blockedBy')" :search-placeholder="t('tasks.words.keyOrTitle')" :empty-message="t('tasks.create.noOrgTask')"
            :aria-label="t('tasks.create.blockerLabel')" data-testid="task-create-blocker"
          />
          <SearchableTargetCombobox
            :model-value="draft.ticketQuery"
            :placeholder="t('tasks.create.forTicket')"
            :category-label="t('tasks.words.tickets')"
            :allow-custom="false"
            :query-fn="searchTicketsForDraft"
            data-testid="task-create-ticket"
            @update:model-value="onDraftTicketTyped"
            @select="onDraftTicketPicked"
            @clear="draft.ticket = null"
          />
        </div>
        <MentionTextarea
          v-model="draft.description"
          :rows="2"
          :placeholder="t('tasks.create.description')"
          :aria-label="t('tasks.words.description')"
          data-testid="task-create-description"
          @submit="createTask"
        />
        <div class="flex items-center justify-between gap-2">
          <span class="text-2xs text-muted-foreground min-w-0">{{ severityHint(draft.severity) }}</span>
          <div class="flex shrink-0 gap-2">
            <Button variant="ghost" size="sm" class="h-7 text-xs" @click="closeCreate">{{ t('common.actions.cancel') }}</Button>
            <Button size="sm" class="h-7 text-xs" :disabled="saving || !draft.title.trim()" @click="createTask">{{ t('common.actions.create') }}</Button>
          </div>
        </div>
      </div>

      <div class="grid grid-cols-1 gap-4" :class="selected ? 'xl:grid-cols-[1fr_22rem]' : ''">
        <!-- Board: the sort orders the cards within each column -->
        <div v-if="prefs.view === 'board'" class="grid grid-cols-1 md:grid-cols-3 gap-4 items-start">
          <section
            v-for="column in columns"
            :key="column.id"
            class="rounded-lg border bg-muted/20 p-3 min-h-64 transition-colors flex flex-col md:max-h-[calc(100dvh-13rem)]"
            :class="dropTarget === column.id ? 'border-primary bg-primary/5' : 'border-border'"
            :data-testid="`task-column-${column.id}`"
            @dragover.prevent="dropTarget = column.id"
            @dragleave="dropTarget = null"
            @drop.prevent="onDrop(column.id, $event)"
          >
            <header class="flex items-center justify-between mb-3 gap-2 shrink-0">
              <h2 class="text-xs font-bold text-muted-foreground">{{ statusLabel(column.id) }}</h2>
              <span class="flex items-center gap-2 text-2xs font-mono text-muted-foreground" :data-testid="`task-column-count-${column.id}`">
                <span v-if="column.overdue" class="text-rose-600 dark:text-rose-400 font-semibold">{{ t('tasks.board.overdueCount', { count: column.overdue }) }}</span>
                <span :title="column.tasks.length === column.total ? t('tasks.board.columnTotal', { count: column.total }) : t('tasks.board.columnShown', { shown: column.tasks.length, total: column.total })">
                  {{ column.tasks.length === column.total ? column.total : `${column.tasks.length}/${column.total}` }}
                </span>
              </span>
            </header>
            <p v-if="column.tasks.length === 0" class="text-xs text-muted-foreground/70 text-center py-6">
              {{ column.total ? t('tasks.board.noMatch') : t('tasks.board.noTasks') }}
            </p>
            <!-- Each column scrolls inside itself (UI review r10: 100 cards made a 15,000 px page and the headers
                 scrolled away); the column header stays in view. -->
            <ul class="space-y-2 md:overflow-y-auto md:min-h-0 md:flex-1 md:-mr-1 md:pr-1" :data-testid="`task-column-list-${column.id}`">
              <li
                v-for="task in column.tasks"
                :key="task.id"
                :draggable="!readOnlyReason(task)"
                class="rounded-lg border bg-card p-2.5 space-y-1.5"
                :class="[selectedId === task.id ? 'border-primary ring-1 ring-primary' : 'border-border', readOnlyReason(task) ? 'cursor-pointer' : 'cursor-grab active:cursor-grabbing']"
                :data-testid="`task-card-${task.taskKey}`"
                @dragstart="onDragStart(task, $event)"
                @click="select(task)"
              >
                <div class="flex items-center justify-between gap-2">
                  <NuxtLink :to="`/dashboard/tasks/${encodeURIComponent(task.taskKey || task.id)}`" class="font-mono text-xs font-semibold text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground" :title="t('tasks.board.openTaskPage')" @click.stop>{{ task.taskKey }}</NuxtLink>
                  <NativeSelect
                    :key="`${task.id}-${resetStateSelects}`"
                    :model-value="task.status"
                    size="xs"
                    :aria-label="t('tasks.board.moveTask')"
                    :disabled="!!readOnlyReason(task)"
                    :title="readOnlyReason(task) ?? undefined"
                    @click.stop
                    @update:model-value="move(task, $event as TaskBoardStatus)"
                  >
                    <option v-for="c in TASK_BOARD_COLUMNS" :key="c.id" :value="c.id">{{ statusLabel(c.id) }}</option>
                  </NativeSelect>
                </div>
                <p class="text-sm font-medium text-foreground leading-snug">{{ task.title }}</p>
                <div class="flex items-center gap-1 flex-wrap">
                  <span
                    class="inline-flex items-center gap-0.5 rounded px-1.5 py-0.5 text-2xs"
                    :class="priorityBadge(task.priority).className"
                    :title="priorityBadge(task.priority).title"
                    data-testid="task-priority"
                  ><Flag class="size-2.5" aria-hidden="true" /><span class="sr-only">{{ t('tasks.words.priority') }}:</span> {{ priorityBadge(task.priority).label }}</span>
                  <span
                    class="inline-flex items-center gap-0.5 rounded px-1.5 py-0.5 text-2xs"
                    :class="severityBadge(task.severity).className"
                    :title="severityBadge(task.severity).title"
                    data-testid="task-severity"
                  ><Activity class="size-2.5" aria-hidden="true" /><span class="sr-only">{{ t('tasks.words.severity') }}:</span> {{ severityBadge(task.severity).label }}</span>
                  <span
                    v-if="isTaskBlocked(task)"
                    class="inline-flex items-center gap-0.5 rounded px-1.5 py-0.5 text-2xs font-semibold bg-amber-500/15 text-amber-900 dark:text-amber-300 border border-amber-500/40"
                    :title="blockedTitle(task)"
                    data-testid="task-blocked"
                  ><Lock class="size-2.5" aria-hidden="true" /> {{ t('tasks.words.blocked') }}<span class="sr-only">: {{ blockedTitle(task) }}</span></span>
                </div>
                <div class="flex items-center gap-3 flex-wrap text-2xs text-muted-foreground">
                  <span v-if="task.assignee" class="flex items-center gap-1" data-testid="task-assignee">
                    <TaskAssigneeAvatar v-if="task.assigneeUserId" :name="task.assignee" />
                    <User v-else class="size-3" aria-hidden="true" />
                    {{ task.assignee }}
                  </span>
                  <span
                    v-if="dueText(task)"
                    class="flex items-center gap-1"
                    :class="dueText(task)!.overdue ? 'text-rose-600 dark:text-rose-400 font-semibold' : ''"
                    :data-testid="dueText(task)!.overdue ? 'task-overdue' : undefined"
                  >
                    <AlertTriangle v-if="dueText(task)!.overdue" class="size-3" />
                    <CalendarClock v-else class="size-3" />
                    {{ dueText(task)!.overdue ? t('tasks.board.overdue', { date: dueText(task)!.text }) : dueText(task)!.text }}
                  </span>
                  <span
                    v-if="task.commentCount"
                    class="flex items-center gap-1"
                    :title="t('tasks.board.comments', { count: task.commentCount })"
                    data-testid="task-comment-count"
                  ><MessageSquare class="size-3" aria-hidden="true" />{{ task.commentCount }}<span class="sr-only"> {{ t('tasks.board.comments', { count: task.commentCount }) }}</span></span>
                </div>
                <button
                  type="button"
                  class="self-start inline-flex items-center gap-1 rounded border border-dashed border-border px-1.5 py-0.5 text-2xs text-muted-foreground hover:border-primary hover:text-foreground"
                  :title="t('tasks.board.linkTitle')"
                  :data-testid="`task-card-link-${task.taskKey}`"
                  @click.stop="openLinks(task)"
                ><Link2 class="size-3" aria-hidden="true" />{{ t('tasks.board.link') }}</button>
                <div v-if="task.linkedTickets.length" class="flex items-center gap-1 flex-wrap">
                  <Link2 class="size-3 text-muted-foreground" />
                  <NuxtLink
                    v-for="ticket in task.linkedTickets"
                    :key="ticket.ticketId"
                    :to="`/dashboard/tickets/${ticket.ticketId}`"
                    class="text-2xs font-mono px-1.5 py-0.5 rounded border border-border hover:border-primary"
                    :title="t(ticket.blocksClosure ? 'tasks.board.ticketTitleBlocking' : 'tasks.board.ticketTitle', { title: ticket.title, status: tEnum('tickets.status', ticket.status) })"
                    @click.stop
                  >{{ ticket.ticketNumber ?? t('tasks.words.ticket') }} · {{ tEnum('tickets.status', ticket.status) }}</NuxtLink>
                </div>
              </li>
            </ul>
          </section>
        </div>

        <!-- List: every task in one table, so sorting by state is meaningful -->
        <div v-else class="rounded-lg border border-border bg-card overflow-x-auto" data-testid="task-list">
          <table class="w-full text-xs">
            <thead class="bg-muted/40 text-2xs text-muted-foreground">
              <tr>
                <th v-for="h in LIST_SORT_COLUMNS" :key="h.id" scope="col" class="text-left font-bold px-2 py-2" :aria-sort="ariaSort(h.id)">
                  <button type="button" class="inline-flex items-center gap-1 hover:text-foreground" :data-testid="`task-list-sort-${h.id}`" @click="sortBy(h.id)">
                    {{ tEnum('tasks.sort', h.id) }}
                    <template v-if="prefs.sort === h.id">
                      <ArrowUpNarrowWide v-if="prefs.dir === 'asc'" class="size-3" />
                      <ArrowDownWideNarrow v-else class="size-3" />
                    </template>
                  </button>
                </th>
                <th scope="col" class="text-left font-bold px-2 py-2">{{ t('tasks.words.assignee') }}</th>
                <th scope="col" class="text-left font-bold px-2 py-2" :aria-sort="ariaSort('due')">
                  <button type="button" class="inline-flex items-center gap-1 hover:text-foreground" data-testid="task-list-sort-due" @click="sortBy('due')">
                    {{ t('tasks.board.due') }}
                    <template v-if="prefs.sort === 'due'">
                      <ArrowUpNarrowWide v-if="prefs.dir === 'asc'" class="size-3" />
                      <ArrowDownWideNarrow v-else class="size-3" />
                    </template>
                  </button>
                </th>
                <th scope="col" class="text-left font-bold px-2 py-2">{{ t('tasks.words.tickets') }}</th>
              </tr>
            </thead>
            <tbody>
              <tr v-if="sorted.length === 0">
                <td colspan="8" class="px-2 py-6 text-center text-muted-foreground">{{ tasks.length ? t('tasks.board.noMatch') : t('tasks.board.noTasks') }}</td>
              </tr>
              <tr
                v-for="task in sorted"
                :key="task.id"
                class="border-t border-border hover:bg-muted/30 cursor-pointer"
                :class="selectedId === task.id ? 'bg-primary/5' : ''"
                :data-testid="`task-row-${task.taskKey}`"
                @click="select(task)"
              >
                <td class="px-2 py-1.5 font-mono font-semibold whitespace-nowrap"><NuxtLink :to="`/dashboard/tasks/${encodeURIComponent(task.taskKey || task.id)}`" class="text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground" :title="t('tasks.board.openTaskPage')" @click.stop>{{ task.taskKey }}</NuxtLink></td>
                <td class="px-2 py-1.5 font-medium text-foreground min-w-48">
                  {{ task.title }}
                  <span
                    v-if="isTaskBlocked(task)"
                    class="ml-1 inline-flex items-center gap-0.5 rounded px-1.5 py-0.5 text-2xs font-semibold bg-amber-500/15 text-amber-900 dark:text-amber-300 border border-amber-500/40 align-middle"
                    :title="blockedTitle(task)"
                    data-testid="task-blocked"
                  ><Lock class="size-2.5" aria-hidden="true" /> {{ t('tasks.words.blocked') }}<span class="sr-only">: {{ blockedTitle(task) }}</span></span>
                  <span
                    v-if="task.commentCount"
                    class="ml-1 inline-flex items-center gap-0.5 text-2xs text-muted-foreground align-middle"
                    :title="t('tasks.board.comments', { count: task.commentCount })"
                    data-testid="task-comment-count"
                  ><MessageSquare class="size-3" aria-hidden="true" />{{ task.commentCount }}</span>
                </td>
                <td class="px-2 py-1.5" @click.stop>
                  <NativeSelect
                    :key="`${task.id}-${resetStateSelects}`"
                    :model-value="task.status"
                    size="xs"
                    :aria-label="t('tasks.board.stateOf', { key: task.taskKey })"
                    :disabled="!!readOnlyReason(task)"
                    :title="readOnlyReason(task) ?? undefined"
                    data-testid="task-row-status"
                    @update:model-value="move(task, $event as TaskBoardStatus)"
                  >
                    <option v-for="c in TASK_BOARD_COLUMNS" :key="c.id" :value="c.id">{{ statusLabel(c.id) }}</option>
                  </NativeSelect>
                </td>
                <td class="px-2 py-1.5" @click.stop>
                  <NativeSelect
                    :model-value="task.priority"
                    size="xs"
                    :class="priorityBadge(task.priority).className"
                    :aria-label="t('tasks.board.priorityOf', { key: task.taskKey })"
                    :disabled="!!readOnlyReason(task)"
                    :title="readOnlyReason(task) ?? undefined"
                    data-testid="task-row-priority"
                    @update:model-value="patch(task, { priority: $event as TaskPriority })"
                  >
                    <option v-for="p in TASK_PRIORITIES" :key="p" :value="p">{{ tEnum('tickets.priority', p) }}</option>
                  </NativeSelect>
                </td>
                <td class="px-2 py-1.5" @click.stop>
                  <NativeSelect
                    :model-value="task.severity"
                    size="xs"
                    :class="severityBadge(task.severity).className"
                    :aria-label="t('tasks.board.severityOf', { key: task.taskKey })"
                    :title="readOnlyReason(task) ?? severityBadge(task.severity).title"
                    :disabled="!!readOnlyReason(task)"
                    data-testid="task-row-severity"
                    @update:model-value="patch(task, { severity: $event as TaskSeverity })"
                  >
                    <option v-for="s in TASK_SEVERITIES" :key="s" :value="s">{{ tEnum('tickets.taskSeverity', s) }}</option>
                  </NativeSelect>
                </td>
                <td class="px-2 py-1.5" @click.stop>
                  <TaskAssigneeSelect
                    :model-value="assigneeValue(task)"
                    :organization-id="task.organizationId"
                    :current="task"
                    size="sm"
                    class="w-40"
                    :aria-label="t('tasks.board.assigneeOf', { key: task.taskKey })"
                    :disabled="!!readOnlyReason(task)"
                    :title="readOnlyReason(task) ?? undefined"
                    data-testid="task-row-assignee"
                    @update:model-value="patchAssignee(task, $event)"
                  />
                </td>
                <td class="px-2 py-1.5 whitespace-nowrap" :class="dueText(task)?.overdue ? 'text-rose-600 dark:text-rose-400 font-semibold' : 'text-muted-foreground'">
                  <template v-if="dueText(task)">{{ dueText(task)!.overdue ? t('tasks.board.overdue', { date: dueText(task)!.text }) : dueText(task)!.text }}</template>
                  <span v-else>—</span>
                </td>
                <td class="px-2 py-1.5" @click.stop>
                  <div class="flex flex-wrap gap-1">
                    <NuxtLink
                      v-for="ticket in task.linkedTickets"
                      :key="ticket.ticketId"
                      :to="`/dashboard/tickets/${ticket.ticketId}`"
                      class="text-2xs font-mono px-1.5 py-0.5 rounded border border-border hover:border-primary whitespace-nowrap"
                      :title="ticket.blocksClosure ? t('tasks.board.ticketTitleListBlocking', { title: ticket.title }) : ticket.title"
                    >{{ ticket.ticketNumber ?? t('tasks.words.ticket') }} · {{ tEnum('tickets.status', ticket.status) }}</NuxtLink>
                  </div>
                </td>
              </tr>
            </tbody>
          </table>
        </div>

        <aside v-if="selected" class="rounded-lg border border-border bg-card p-4 space-y-3 h-fit" data-testid="task-detail">
          <div class="flex items-center justify-between">
            <span class="font-mono text-xs font-semibold text-primary">
              {{ selected.taskKey }} <span class="text-muted-foreground font-sans font-normal">· {{ statusLabel(selected.status) }}</span>
            </span>
            <span class="flex items-center gap-1">
              <NuxtLink
                :to="`/dashboard/tasks/${encodeURIComponent(selected.taskKey || selected.id)}`"
                class="inline-flex items-center h-7 px-2 rounded-md border border-border text-xs font-medium hover:bg-muted"
                data-testid="task-open-page"
              >{{ t('tasks.board.openPage') }}</NuxtLink>
              <Button variant="ghost" size="sm" class="h-6 w-6 p-0" :aria-label="t('common.actions.close')" @click="closeDetail"><X class="size-3.5" /></Button>
            </span>
          </div>
          <p v-if="selectedReadOnly" class="flex items-start gap-1.5 rounded-md border border-border bg-muted/40 px-2 py-1.5 text-xs text-muted-foreground" data-testid="task-detail-read-only">
            <Lock class="size-3.5 mt-0.5 shrink-0" aria-hidden="true" /><span>{{ selectedReadOnly }}</span>
          </p>
          <Input v-model="edit.title" class="h-8 text-sm font-medium" :aria-label="t('tasks.words.title')" :disabled="!!selectedReadOnly" />
          <MentionTextarea
            v-model="edit.description"
            :disabled="!!selectedReadOnly"
            :rows="5"
            :placeholder="t('tasks.board.descriptionShort')"
            :aria-label="t('tasks.words.description')"
            data-testid="task-detail-description"
            @submit="saveEdit"
          />
          <div v-if="selected.mentions.length" class="flex flex-wrap items-center gap-1 text-xs" data-testid="task-detail-mentions">
            <span class="text-muted-foreground">{{ t('tasks.board.mentions') }}</span>
            <MentionChip v-for="m in selected.mentions" :key="`${m.kind}:${m.id}`" :kind="m.kind" :id="m.id" :label="m.label" />
          </div>
          <div class="grid grid-cols-2 gap-2">
            <div class="col-span-2 space-y-1">
              <span class="text-xs text-muted-foreground">{{ t('tasks.words.priority') }}</span>
              <SegmentedControl v-model="edit.priority" :options="PRIORITY_OPTIONS" block :disabled="!!selectedReadOnly" :aria-label="t('tasks.words.priority')" data-testid="task-detail-priority" />
            </div>
            <div class="col-span-2 space-y-1">
              <span class="text-xs text-muted-foreground">{{ t('tasks.words.severity') }}</span>
              <SegmentedControl v-model="edit.severity" :options="SEVERITY_OPTIONS" block :disabled="!!selectedReadOnly" :aria-label="t('tasks.words.severity')" data-testid="task-detail-severity" />
            </div>
            <TaskAssigneeSelect v-model="edit.assignee" :organization-id="selected.organizationId" :current="selected" size="sm" :disabled="!!selectedReadOnly" data-testid="task-detail-assignee" />
            <DatePicker v-model="edit.dueAt" :aria-label="t('tasks.words.dueDate')" :placeholder="t('tasks.words.dueDate')" :disabled="!!selectedReadOnly" />
          </div>
          <p class="text-2xs text-muted-foreground">{{ severityHint(edit.severity) }}</p>
          <!-- Links are edited here directly: tickets, the tasks this one waits for and the tasks waiting for it. -->
          <div ref="linksPanel" class="border-t border-border pt-3" data-testid="task-detail-blockers">
            <TaskLinksEditor :task="selected" :tasks="tasks" :read-only-reason="selectedReadOnly" @updated="onLinksChanged" />
          </div>
          <div v-if="!selectedReadOnly" class="flex items-center justify-between pt-1">
            <Button
              variant="ghost" size="sm" class="h-7 text-xs text-rose-600 gap-1"
              :disabled="selected.linkedTickets.length > 0"
              :title="selected.linkedTickets.length ? t('tasks.board.unlinkFirst') : undefined"
              @click="removeTask(selected)"
            >
              <Trash2 class="size-3.5" /> {{ t('common.actions.delete') }}
            </Button>
            <Button size="sm" class="h-7 text-xs" :disabled="saving || !edit.title.trim()" @click="saveEdit">{{ t('common.actions.save') }}</Button>
          </div>
        </aside>
      </div>
    </template>
  </div>
</template>
