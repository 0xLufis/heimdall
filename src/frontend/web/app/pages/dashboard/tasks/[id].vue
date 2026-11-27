<script setup lang="ts">
/**
 * One task of the built-in task board on its own page: /dashboard/tasks/<id | task key>.
 * The task's fields are edited here (title, description, priority, severity, assignee, due date,
 * status); the tickets it is linked to are listed with whether it blocks their closure.
 *
 * Data: the task board list (`/api/tasks`, which resolves a task key as well as an id); writes go
 * through `taskBoardApi` like the board's.
 */
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { ListTodo, Lock, Pencil, RefreshCw, Trash2 } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import DatePicker from '~/components/base/DatePicker.vue'
import { Label } from '~/components/ui/label'
import { SegmentedControl } from '~/components/ui/segmented-control'
import PageHeader from '~/components/common/PageHeader.vue'
import PageSection from '~/components/common/PageSection.vue'
import PageState from '~/components/common/PageState.vue'
import DetailLayout from '~/components/common/DetailLayout.vue'
import PropertyList, { type PropertyItem } from '~/components/common/PropertyList.vue'
import StatusBadge, { type StatusTone } from '~/components/common/StatusBadge.vue'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import SkeletonPage from '~/components/skeletons/SkeletonPage.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { priorityOptions, severityOptions } from '~/utils/levelOptions'
import { isOverdue } from '~/utils/taskBoardView'
import TaskLinksEditor from '~/components/tasks/TaskLinksEditor.vue'
import TaskBlockersPanel from '~/components/tasks/TaskBlockersPanel.vue'
import MentionText from '~/components/tasks/MentionText.vue'
import TaskComments from '~/components/tasks/TaskComments.vue'
import MentionTextarea from '~/components/tasks/MentionTextarea.vue'
import { unresolvedSummary } from '~/utils/taskMentions'
import TaskAssigneeSelect from '~/components/tasks/TaskAssigneeSelect.vue'
import TaskAssigneeAvatar from '~/components/tasks/TaskAssigneeAvatar.vue'
import { useTaskAssignees } from '~/composables/useTaskAssignees'
import { useTaskBoardLive } from '~/composables/useTaskBoardLive'
import { useAuthSession } from '~/composables/useAuthSession'
import { hasPlantWideAccess } from '~/utils/roles'
import { LIVE_RELOAD_THRESHOLD, type TaskBoardChangeBatch } from '~/utils/taskBoardLive'
import { assigneeChange, assigneeValue } from '~/utils/taskAssignee'
import { TASK_BOARD_COLUMNS, blockerList, statusCategoryLabel, doneRefusalReason, openBlockers, taskBoardApi, taskMoveErrorMessage, taskReadOnlyReason, type TaskBoardStatus, type TaskBoardTask, type TaskPriority, type TaskSeverity } from '~/utils/taskTracking'
import { formatDateTime } from '~/utils/dateFormat'
import { useOrganizationNames } from '~/composables/useOrganizationNames'
import { asFetchError, fetchErrorMessage, fetchErrorStatus } from '~/utils/fetchError'
import { useAppI18n } from '~/composables/useAppI18n'

definePageMeta({ layout: 'shadcn-dashboard' })

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

const route = useRoute()
const router = useRouter()
const taskRef = computed(() => {
  const raw = route.params?.id
  return String(Array.isArray(raw) ? raw[0] : raw ?? '')
})

const tasks = ref<TaskBoardTask[]>([])
const loadError = ref<{ kind: 'forbidden' | 'error'; message: string } | null>(null)
const task = computed(() => {
  const wanted = taskRef.value.toLowerCase()
  return tasks.value.find(t => t.id.toLowerCase() === wanted) ?? tasks.value.find(t => (t.taskKey ?? '').toLowerCase() === wanted) ?? null
})
const { showSkeleton, track } = useInitialLoad(() => !!task.value)
const { userRole } = useAuthSession()
/** Why the viewer may not edit, move or delete this task (a shared task for an organisation user), or null. */
const readOnly = computed(() => taskReadOnlyReason(task.value, hasPlantWideAccess(userRole.value)))

usePageBreadcrumb(() => task.value?.taskKey ?? (task.value ? t('tasks.words.task') : ''), {
  title: () => (task.value ? `${task.value.taskKey ?? t('tasks.words.task')} ${task.value.title} · ${t('nav.items.taskBoard')}` : t('nav.items.taskBoard'))
})

async function load() {
  try {
    tasks.value = await taskBoardApi.list()
    loadError.value = null
  } catch (caught) {
    const status = asFetchError(caught)?.statusCode
    loadError.value = status === 401 || status === 403
      ? { kind: 'forbidden', message: '' }
      : { kind: 'error', message: fetchErrorMessage(caught, t('tasks.board.loadFailed')) }
  }
}

const PRIORITY_OPTIONS = computed(() => priorityOptions<TaskPriority>(undefined, v => tEnum('tickets.priority', v)))
const SEVERITY_OPTIONS = computed(() => severityOptions<TaskSeverity>()
  .map(o => ({ ...o, label: tEnum('tickets.taskSeverity', o.value), title: tEnum('tickets.taskSeverityHint', o.value) })))
const STATUS_OPTIONS = computed(() => TASK_BOARD_COLUMNS.map(c => ({ value: c.id, label: statusCategoryLabel(c.id) })))
const STATUS_TONE: Record<TaskBoardStatus, StatusTone> = { ToDo: 'neutral', InProgress: 'info', Done: 'ok' }
const statusLabel = (status: TaskBoardStatus) => statusCategoryLabel(status)

const edit = ref({ title: '', description: '', assignee: '', dueAt: '', priority: 'Medium' as TaskPriority, severity: 'Moderate' as TaskSeverity })
/** The description shows with its mentions as links until "Edit" turns it into the editor. */
const editingDescription = ref(false)
const fill = (t: TaskBoardTask) => {
  editingDescription.value = false
  edit.value = {
    title: t.title,
    description: t.description ?? '',
    assignee: assigneeValue(t),
    dueAt: t.dueAt ? t.dueAt.slice(0, 10) : '',
    priority: t.priority ?? 'Medium',
    severity: t.severity ?? 'Moderate'
  }
}
// The form follows the task it shows (not every reload of the same task: that would drop typing).
watch(() => task.value?.id, () => { if (task.value) fill(task.value) }, { immediate: true })

const { userIds } = useTaskAssignees()
const dirty = computed(() => {
  const t = task.value
  if (!t) return false
  const e = edit.value
  return e.title.trim() !== t.title || e.description !== (t.description ?? '') || assigneeChange(e.assignee, t, userIds.value) !== null
    || e.dueAt !== (t.dueAt ? t.dueAt.slice(0, 10) : '') || e.priority !== t.priority || e.severity !== t.severity
})

const replace = (updated: TaskBoardTask) => { tasks.value = tasks.value.map(t => (t.id === updated.id ? updated : t)) }

/** Re-reads some tasks (the other side of a dependency); one that is gone or unreadable leaves the list. */
async function refreshTasks(ids: Iterable<string>) {
  await Promise.all([...new Set(ids)].map(async (id) => {
    try {
      const fresh = await taskBoardApi.get(id)
      tasks.value = tasks.value.some(t => t.id === id) ? tasks.value.map(t => (t.id === id ? fresh : t)) : [...tasks.value, fresh]
    } catch (err) {
      if (fetchErrorStatus(err) === 404) tasks.value = tasks.value.filter(t => t.id !== id)
    }
  }))
}

const commentsPanel = ref<InstanceType<typeof TaskComments> | null>(null)
function onCommentCount(count: number) {
  const t = task.value
  if (t && t.commentCount !== count) replace({ ...t, commentCount: count })
}

/** A blocker was added or removed: the task, and the blocker whose "Blocks" list changed with it. */
function onBlockersChanged(updated: TaskBoardTask) {
  // Both ends: a dependency added or removed on the "Blocks" side changed the other task.
  const ends = (t?: TaskBoardTask | null) => new Set([...(t?.blockedBy ?? []), ...(t?.blocks ?? [])].map(r => r.id))
  const before = ends(task.value)
  const after = ends(updated)
  replace(updated)
  void refreshTasks([...before, ...after].filter(id => before.has(id) !== after.has(id)))
}

const saving = ref(false)
async function save() {
  const current = task.value
  if (!current || readOnly.value || !edit.value.title.trim()) return
  saving.value = true
  try {
    const updated = await taskBoardApi.update(current.id, {
      title: edit.value.title.trim(),
      description: edit.value.description,
      ...(assigneeChange(edit.value.assignee, current, userIds.value) ?? {}),
      dueAt: edit.value.dueAt ? new Date(`${edit.value.dueAt}T12:00:00Z`).toISOString() : undefined,
      clearDueAt: !edit.value.dueAt,
      priority: edit.value.priority,
      severity: edit.value.severity
    })
    replace(updated)
    fill(updated)
    toast.success(t('tasks.toast.saved'))
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tasks.toast.saveFailed')))
  } finally {
    saving.value = false
  }
}

async function move(status: TaskBoardStatus) {
  const current = task.value
  if (!current || current.status === status || readOnly.value) return
  // A blocked task cannot be done: say why before asking (the server's 409 stays the authority).
  const refusal = status === 'Done' ? doneRefusalReason(current) : null
  if (refusal) {
    toast.error(refusal)
    return
  }
  const before = current
  replace({ ...current, status })
  try {
    const updated = await taskBoardApi.move(current.id, status)
    replace(updated)
    const closed = updated.linkedTickets.filter(l => l.status === 'Closed' && before.linkedTickets.find(b => b.ticketId === l.ticketId)?.status !== 'Closed')
    if (closed.length) toast.success(t('tasks.toast.closedTickets', { tickets: closed.map(c => c.ticketNumber ?? c.title).join(', ') }))
  } catch (err) {
    replace(before)
    toast.error(taskMoveErrorMessage(err, t('tasks.toast.moveFailed')))
  }
}

const confirmDelete = ref(false)
async function remove() {
  const current = task.value
  if (!current) return
  try {
    await taskBoardApi.remove(current.id)
    toast.success(t('tasks.toast.deleted', { key: current.taskKey ?? t('tasks.words.task') }))
    router.push('/dashboard/tasks')
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tasks.toast.deleteFailed')))
  } finally {
    confirmDelete.value = false
  }
}

// The organisation by name (the id only when the caller cannot see the organisation's record).
const { organizationLabel } = useOrganizationNames()
const overdue = computed(() => (task.value ? isOverdue(task.value) : false))
const facts = computed<PropertyItem[]>(() => {
  const current = task.value
  if (!current) return []
  return [
    { key: 'key', label: t('tasks.words.key'), value: current.taskKey, mono: true },
    { key: 'created', label: t('tasks.page.created'), value: formatDateTime(current.createdAt), hint: current.createdBy },
    { key: 'updated', label: t('tasks.page.updated'), value: formatDateTime(current.updatedAt) },
    { key: 'completed', label: t('tasks.page.completed'), value: current.completedAt ? formatDateTime(current.completedAt) : '', hidden: !current.completedAt },
    { key: 'organisation', label: t('tasks.page.organisation'), value: organizationLabel(current.organizationId) },
    { key: 'id', label: t('tasks.page.recordId'), value: current.id, mono: true }
  ]
})

const refreshing = ref(false)
async function refresh() {
  refreshing.value = true
  try {
    await load()
    if (task.value && !dirty.value) fill(task.value)
  } finally {
    refreshing.value = false
  }
}

/**
 * Live updates (hub `TaskBoardChanged`, coalesced): the tasks the page holds that changed are re-read (the task, its
 * blockers and dependents, the picker's list), the thread when its comments changed. The form follows a remote
 * change only while nothing is being edited here.
 */
async function applyLive(batch: TaskBoardChangeBatch) {
  const current = task.value
  const clean = !dirty.value && !editingDescription.value
  if (batch.ids.size > LIVE_RELOAD_THRESHOLD) await load()
  else {
    if (batch.deleted.size) tasks.value = tasks.value.filter(t => !batch.deleted.has(t.id))
    const held = new Set(tasks.value.map(t => t.id))
    await refreshTasks([...batch.ids].filter(id => !batch.deleted.has(id) && (held.has(id) || batch.created.has(id))))
  }
  if (current && batch.comments.has(current.id)) void commentsPanel.value?.reload()
  if (current && clean && task.value?.id === current.id && batch.ids.has(current.id)) fill(task.value)
}
const live = useTaskBoardLive((batch) => { void applyLive(batch) })
onBeforeUnmount(() => live.stop())

onMounted(() => { void track(load()) })
</script>

<template>
  <div class="pb-12" data-testid="task-page">
    <SkeletonPage v-if="showSkeleton" variant="detail" :label="t('tasks.page.loading')" />
    <PageState v-else-if="loadError && !task" :kind="loadError.kind" :entity="t('tasks.page.entity')" :message="loadError.message" back-to="/dashboard/tasks" :back-label="t('nav.items.taskBoard')" @retry="refresh" />
    <PageState v-else-if="!task" kind="not-found" :entity="t('tasks.page.entity')" :reference="taskRef" back-to="/dashboard/tasks" :back-label="t('nav.items.taskBoard')" />

    <div v-else class="space-y-6">
      <PageHeader :title="task.title" :icon="ListTodo" back-to="/dashboard/tasks" :back-label="t('nav.items.taskBoard')" test-id="task-title">
        <template #status>
          <StatusBadge :tone="STATUS_TONE[task.status]" :label="statusLabel(task.status)" data-testid="task-status" />
          <StatusBadge v-if="overdue" tone="bad" :label="t('tasks.page.overdue')" />
          <StatusBadge v-if="task.isBlocked" tone="warn" :label="t('tasks.words.blocked')" :title="t('tasks.page.waitingFor', { blockers: blockerList(openBlockers(task)) })" data-testid="task-blocked" />
        </template>
        <template #meta>
          <span class="font-mono text-[13px]">{{ task.taskKey }}</span>
          <span class="inline-flex items-center gap-1" data-testid="task-assignee">
            <TaskAssigneeAvatar v-if="task.assigneeUserId && task.assignee" :name="task.assignee" />
            {{ task.assignee || t('tasks.words.unassigned') }}
          </span>
          <span v-if="task.linkedTickets.length">{{ t('tasks.page.linkedTickets', { count: task.linkedTickets.length }) }}</span>
        </template>
        <template #actions>
          <SegmentedControl
            :model-value="task.status"
            :options="STATUS_OPTIONS"
            size="sm"
            :disabled="!!readOnly"
            :title="readOnly ?? undefined"
            :aria-label="t('tasks.words.status')"
            data-testid="task-move"
            @update:model-value="move($event as TaskBoardStatus)"
          />
          <Button
            v-if="!readOnly"
            size="sm" variant="outline" class="h-8 gap-1.5 text-rose-700 dark:text-rose-300 cursor-pointer"
            :disabled="task.linkedTickets.length > 0"
            :title="task.linkedTickets.length ? t('tasks.board.unlinkFirst') : undefined"
            data-testid="task-delete"
            @click="confirmDelete = true"
          ><Trash2 class="size-3.5" />{{ t('common.actions.delete') }}</Button>
          <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" :aria-label="t('common.actions.refresh')" @click="refresh">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" />
          </Button>
        </template>
      </PageHeader>

      <DetailLayout>
        <PageSection :title="t('tasks.words.task')">
          <form data-testid="task-form" @submit.prevent="save">
            <!-- A shared task the viewer may not change: every control below is disabled at once. -->
            <fieldset :disabled="!!readOnly" class="min-w-0 space-y-4">
              <p v-if="readOnly" class="flex items-start gap-1.5 text-xs text-muted-foreground" data-testid="task-read-only">
                <Lock class="size-3.5 mt-0.5 shrink-0" aria-hidden="true" /><span>{{ readOnly }}</span>
              </p>
              <div class="space-y-1.5">
                <Label for="task-title" class="text-xs text-muted-foreground">{{ t('tasks.words.title') }}</Label>
                <Input id="task-title" v-model="edit.title" class="h-9 text-sm bg-background" />
              </div>
              <div class="space-y-1.5">
                <div class="flex items-center justify-between gap-2">
                  <Label for="task-description" class="text-xs text-muted-foreground">{{ t('tasks.words.description') }}</Label>
                  <Button v-if="!editingDescription && !readOnly" type="button" size="sm" variant="ghost" class="h-7 gap-1 text-xs" data-testid="task-description-edit" @click="editingDescription = true">
                    <Pencil class="size-3" />{{ t('common.actions.edit') }}
                  </Button>
                </div>
                <MentionTextarea
                  v-if="editingDescription"
                  id="task-description"
                  v-model="edit.description"
                  :rows="7"
                  :placeholder="t('tasks.page.descriptionPlaceholder')"
                  data-testid="task-description-input"
                  @submit="save"
                />
                <div v-else class="rounded-md border border-border bg-background px-3 py-2 text-sm min-h-16" data-testid="task-description">
                  <MentionText :text="edit.description" :mentions="task.mentions" :empty="t('tasks.page.noDescription')" />
                </div>
                <p v-if="!editingDescription && unresolvedSummary(task.unresolvedMentions)" class="text-xs text-muted-foreground" data-testid="task-unresolved-mentions">{{ unresolvedSummary(task.unresolvedMentions) }}</p>
              </div>
              <div class="grid grid-cols-1 lg:grid-cols-2 gap-4">
                <div class="space-y-1.5 min-w-0">
                  <Label class="text-xs text-muted-foreground">{{ t('tasks.words.priority') }}</Label>
                  <div class="overflow-x-auto"><SegmentedControl v-model="edit.priority" :options="PRIORITY_OPTIONS" :aria-label="t('tasks.words.priority')" data-testid="task-priority" /></div>
                </div>
                <div class="space-y-1.5 min-w-0">
                  <Label class="text-xs text-muted-foreground">{{ t('tasks.words.severity') }}</Label>
                  <div class="overflow-x-auto"><SegmentedControl v-model="edit.severity" :options="SEVERITY_OPTIONS" :aria-label="t('tasks.words.severity')" data-testid="task-severity" /></div>
                  <p class="text-xs text-muted-foreground">{{ tEnum('tickets.taskSeverityHint', edit.severity) }}.</p>
                </div>
                <div class="space-y-1.5">
                  <Label for="task-assignee" class="text-xs text-muted-foreground">{{ t('tasks.words.assignee') }}</Label>
                  <TaskAssigneeSelect id="task-assignee" v-model="edit.assignee" :organization-id="task.organizationId" :current="task" data-testid="task-assignee-select" />
                </div>
                <div class="space-y-1.5">
                  <Label for="task-due" class="text-xs text-muted-foreground">{{ t('tasks.words.dueDate') }}</Label>
                  <DatePicker id="task-due" v-model="edit.dueAt" :placeholder="t('tasks.page.noDueDate')" />
                </div>
              </div>
              <div class="flex flex-wrap items-center gap-2">
                <Button type="submit" size="sm" class="h-9" :disabled="saving || !dirty || !edit.title.trim()" data-testid="task-save">{{ saving ? t('common.state.saving') : t('tasks.page.saveChanges') }}</Button>
                <Button v-if="dirty" type="button" size="sm" variant="ghost" class="h-9" @click="fill(task)">{{ t('tasks.page.discard') }}</Button>
              </div>
            </fieldset>
          </form>
        </PageSection>

        <PageSection :title="t('tasks.page.linkedTicketsTitle')" :count="task.linkedTickets.length" :description="t('tasks.page.linkedTicketsHint')">
          <div class="p-4" data-testid="task-tickets">
            <TaskLinksEditor :task="task" :tasks="tasks" :sections="['tickets']" @updated="replace" />
          </div>
        </PageSection>

        <TaskBlockersPanel :task="task" :tasks="tasks" :read-only-reason="readOnly" @updated="onBlockersChanged" />

        <TaskComments ref="commentsPanel" :task-id="task.id" @count="onCommentCount" />

        <template #rail>
          <PageSection :title="t('common.words.details')" plain :level="3">
            <PropertyList :items="facts" hide-empty dense data-testid="task-facts" />
          </PageSection>
        </template>
      </DetailLayout>

      <ConfirmActionDialog
        :open="confirmDelete"
        :title="t('tasks.page.deleteTitle')"
        :description="t('tasks.page.deleteText', { name: task.taskKey ?? t('tasks.words.thisTask') })"
        :confirm-label="t('common.actions.delete')"
        @update:open="confirmDelete = $event"
        @confirm="remove"
      />
    </div>
  </div>
</template>
