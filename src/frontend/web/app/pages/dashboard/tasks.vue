<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { SquareKanban, Plus, RefreshCw, Trash2, CalendarClock, User, Link2, X, Search } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import SkeletonPageHeader from '~/components/skeletons/SkeletonPageHeader.vue'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { fetchErrorMessage } from '~/utils/fetchError'
import { TASK_BOARD_COLUMNS, taskBoardApi, type TaskBoardStatus, type TaskBoardTask } from '~/utils/taskTracking'

/**
 * Heimdall task board: native tasks in To do / In progress / Done. Tasks can be linked to maintenance
 * tickets (ticket detail, "Linked tasks"); moving a task to Done updates its tickets at once and
 * closes a Resolved ticket whose last blocking task it was.
 */
definePageMeta({
  layout: 'shadcn-dashboard'
})

const route = useRoute()
const router = useRouter()
const tasks = ref<TaskBoardTask[]>([])
const loading = ref(false)
const loadError = ref<string | null>(null)
const search = ref('')
const dragging = ref<string | null>(null)
const dropTarget = ref<TaskBoardStatus | null>(null)
const selectedId = ref<string | null>(null)
const showCreate = ref(false)
const draft = ref({ title: '', description: '', assignee: '', dueAt: '' })
const edit = ref({ title: '', description: '', assignee: '', dueAt: '' })
const saving = ref(false)

const { showSkeleton, track: trackInitialLoad } = useInitialLoad(() => tasks.value.length > 0)

const filtered = computed(() => {
  const q = search.value.trim().toLowerCase()
  if (!q) return tasks.value
  return tasks.value.filter(t =>
    t.title.toLowerCase().includes(q)
    || (t.taskKey ?? '').toLowerCase().includes(q)
    || (t.assignee ?? '').toLowerCase().includes(q)
    || t.linkedTickets.some(l => (l.ticketNumber ?? '').toLowerCase().includes(q)))
})

const columns = computed(() => TASK_BOARD_COLUMNS.map(c => ({
  ...c,
  tasks: filtered.value.filter(t => t.status === c.id).sort((a, b) => a.sortOrder - b.sortOrder)
})))

const selected = computed(() => tasks.value.find(t => t.id === selectedId.value) ?? null)

async function load() {
  loading.value = true
  loadError.value = null
  try {
    tasks.value = await taskBoardApi.list()
    selectFromQuery()
  } catch (err) {
    loadError.value = fetchErrorMessage(err, 'The task board could not be loaded.')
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

onMounted(() => trackInitialLoad(load()))
watch(() => route.query.task, selectFromQuery)

function select(task: TaskBoardTask) {
  selectedId.value = task.id
  edit.value = {
    title: task.title,
    description: task.description ?? '',
    assignee: task.assignee ?? '',
    dueAt: task.dueAt ? task.dueAt.slice(0, 10) : ''
  }
}

function closeDetail() {
  selectedId.value = null
  if (route.query.task) router.replace({ query: { ...route.query, task: undefined } })
}

function replace(updated: TaskBoardTask) {
  tasks.value = tasks.value.map(t => (t.id === updated.id ? updated : t))
}

function closedTicketsNote(before: TaskBoardTask, after: TaskBoardTask) {
  const closed = after.linkedTickets.filter(l => l.status === 'Closed' && before.linkedTickets.find(b => b.ticketId === l.ticketId)?.status !== 'Closed')
  if (closed.length) toast.success(`Closed ${closed.map(c => c.ticketNumber ?? c.title).join(', ')}: all blocking tasks done.`)
}

async function move(task: TaskBoardTask, status: TaskBoardStatus) {
  if (task.status === status) return
  const before = { ...task, linkedTickets: [...task.linkedTickets] }
  replace({ ...task, status })
  try {
    const updated = await taskBoardApi.move(task.id, status)
    replace(updated)
    closedTicketsNote(before, updated)
  } catch (err) {
    replace(before)
    toast.error(fetchErrorMessage(err, 'The task could not be moved.'))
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
  const due = new Date(task.dueAt)
  const overdue = task.status !== 'Done' && due.getTime() < Date.now()
  return { text: due.toLocaleDateString(), overdue }
}

async function createTask() {
  if (!draft.value.title.trim()) return
  saving.value = true
  try {
    const created = await taskBoardApi.create({
      title: draft.value.title.trim(),
      description: draft.value.description.trim() || undefined,
      assignee: draft.value.assignee.trim() || undefined,
      dueAt: draft.value.dueAt ? new Date(`${draft.value.dueAt}T12:00:00Z`).toISOString() : null
    })
    tasks.value = [...tasks.value, created]
    draft.value = { title: '', description: '', assignee: '', dueAt: '' }
    showCreate.value = false
    toast.success(`${created.taskKey ?? 'Task'} created.`)
  } catch (err) {
    toast.error(fetchErrorMessage(err, 'The task could not be created.'))
  } finally {
    saving.value = false
  }
}

async function saveEdit() {
  const task = selected.value
  if (!task || !edit.value.title.trim()) return
  saving.value = true
  try {
    const updated = await taskBoardApi.update(task.id, {
      title: edit.value.title.trim(),
      description: edit.value.description,
      assignee: edit.value.assignee,
      dueAt: edit.value.dueAt ? new Date(`${edit.value.dueAt}T12:00:00Z`).toISOString() : undefined,
      clearDueAt: !edit.value.dueAt
    })
    replace(updated)
    toast.success('Task saved.')
  } catch (err) {
    toast.error(fetchErrorMessage(err, 'The task could not be saved.'))
  } finally {
    saving.value = false
  }
}

async function removeTask(task: TaskBoardTask) {
  try {
    await taskBoardApi.remove(task.id)
    tasks.value = tasks.value.filter(t => t.id !== task.id)
    if (selectedId.value === task.id) closeDetail()
    toast.success(`${task.taskKey ?? 'Task'} deleted.`)
  } catch (err) {
    toast.error(fetchErrorMessage(err, 'The task could not be deleted.'))
  }
}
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
          <div class="flex items-center gap-2 text-xs font-bold uppercase tracking-wider text-primary mb-1">
            <NuxtLink to="/dashboard" class="hover:underline">Dashboard</NuxtLink>
            <span class="text-muted-foreground/50">/</span>
            <span class="text-muted-foreground">Task Board</span>
          </div>
          <h1 class="text-2xl font-black tracking-tight text-foreground flex items-center gap-3">
            <div class="p-2 rounded-xl bg-primary/10 text-primary border border-primary/20">
              <SquareKanban class="h-6 w-6" />
            </div>
            <span>Task Board</span>
          </h1>
          <p class="text-sm text-muted-foreground mt-1">
            Follow-up work outside the SLA ticket. A ticket linked to a task closes only once its blocking tasks are done.
          </p>
        </div>
        <div class="flex items-center gap-2">
          <div class="relative">
            <Search class="absolute left-2 top-1/2 -translate-y-1/2 size-3.5 text-muted-foreground" />
            <Input v-model="search" placeholder="Filter tasks" class="h-8 pl-7 text-xs w-48" />
          </div>
          <Button variant="outline" size="sm" class="h-8 gap-1.5 text-xs" :disabled="loading" @click="load">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': loading }" /> Refresh
          </Button>
          <Button size="sm" class="h-8 gap-1.5 text-xs" data-testid="task-board-new" @click="showCreate = !showCreate">
            <Plus class="size-3.5" /> New task
          </Button>
        </div>
      </div>

      <p v-if="loadError" class="text-sm text-rose-600 dark:text-rose-400">{{ loadError }}</p>

      <div v-if="showCreate" class="rounded-xl border border-border bg-card p-4 space-y-3 max-w-3xl" data-testid="task-board-create">
        <div class="grid grid-cols-1 md:grid-cols-3 gap-2">
          <Input v-model="draft.title" placeholder="Title" class="h-8 text-xs md:col-span-3" @keydown.enter="createTask" />
          <Input v-model="draft.assignee" placeholder="Assignee" class="h-8 text-xs" />
          <Input v-model="draft.dueAt" type="date" class="h-8 text-xs" aria-label="Due date" />
        </div>
        <textarea
          v-model="draft.description"
          rows="2"
          placeholder="Description"
          class="w-full rounded-lg border border-border bg-background px-2.5 py-1.5 text-xs"
        />
        <div class="flex justify-end gap-2">
          <Button variant="ghost" size="sm" class="h-7 text-xs" @click="showCreate = false">Cancel</Button>
          <Button size="sm" class="h-7 text-xs" :disabled="saving || !draft.title.trim()" @click="createTask">Create</Button>
        </div>
      </div>

      <div class="grid grid-cols-1 gap-4" :class="selected ? 'xl:grid-cols-[1fr_22rem]' : ''">
        <div class="grid grid-cols-1 md:grid-cols-3 gap-4 items-start">
          <section
            v-for="column in columns"
            :key="column.id"
            class="rounded-xl border bg-muted/20 p-3 min-h-64 transition-colors"
            :class="dropTarget === column.id ? 'border-primary bg-primary/5' : 'border-border'"
            :data-testid="`task-column-${column.id}`"
            @dragover.prevent="dropTarget = column.id"
            @dragleave="dropTarget = null"
            @drop.prevent="onDrop(column.id, $event)"
          >
            <header class="flex items-center justify-between mb-3">
              <h2 class="text-xs font-bold uppercase tracking-wider text-muted-foreground">{{ column.label }}</h2>
              <span class="text-[10px] font-mono text-muted-foreground">{{ column.tasks.length }}</span>
            </header>
            <p v-if="column.tasks.length === 0" class="text-xs text-muted-foreground/70 text-center py-6">No tasks</p>
            <ul class="space-y-2">
              <li
                v-for="task in column.tasks"
                :key="task.id"
                draggable="true"
                class="rounded-lg border bg-card p-2.5 space-y-1.5 cursor-grab active:cursor-grabbing shadow-xs"
                :class="selectedId === task.id ? 'border-primary ring-1 ring-primary' : 'border-border'"
                :data-testid="`task-card-${task.taskKey}`"
                @dragstart="onDragStart(task, $event)"
                @click="select(task)"
              >
                <div class="flex items-center justify-between gap-2">
                  <span class="font-mono text-[11px] font-semibold text-primary">{{ task.taskKey }}</span>
                  <select
                    :value="task.status"
                    class="h-6 rounded-md border border-border bg-background px-1 text-[10px]"
                    aria-label="Move task"
                    @click.stop
                    @change="move(task, ($event.target as HTMLSelectElement).value as TaskBoardStatus)"
                  >
                    <option v-for="c in TASK_BOARD_COLUMNS" :key="c.id" :value="c.id">{{ c.label }}</option>
                  </select>
                </div>
                <p class="text-sm font-medium text-foreground leading-snug">{{ task.title }}</p>
                <div class="flex items-center gap-3 flex-wrap text-[11px] text-muted-foreground">
                  <span v-if="task.assignee" class="flex items-center gap-1"><User class="size-3" />{{ task.assignee }}</span>
                  <span
                    v-if="dueText(task)"
                    class="flex items-center gap-1"
                    :class="dueText(task)!.overdue ? 'text-rose-600 dark:text-rose-400 font-semibold' : ''"
                  ><CalendarClock class="size-3" />{{ dueText(task)!.text }}</span>
                </div>
                <div v-if="task.linkedTickets.length" class="flex items-center gap-1 flex-wrap">
                  <Link2 class="size-3 text-muted-foreground" />
                  <NuxtLink
                    v-for="ticket in task.linkedTickets"
                    :key="ticket.ticketId"
                    :to="`/dashboard/tickets/${ticket.ticketId}`"
                    class="text-[10px] font-mono px-1.5 py-0.5 rounded border border-border hover:border-primary"
                    :title="`${ticket.title} (${ticket.status})${ticket.blocksClosure ? ', blocks closure' : ''}`"
                    @click.stop
                  >{{ ticket.ticketNumber ?? 'Ticket' }} · {{ ticket.status }}</NuxtLink>
                </div>
              </li>
            </ul>
          </section>
        </div>

        <aside v-if="selected" class="rounded-xl border border-border bg-card p-4 space-y-3 h-fit" data-testid="task-detail">
          <div class="flex items-center justify-between">
            <span class="font-mono text-xs font-semibold text-primary">{{ selected.taskKey }}</span>
            <Button variant="ghost" size="sm" class="h-6 w-6 p-0" aria-label="Close" @click="closeDetail"><X class="size-3.5" /></Button>
          </div>
          <Input v-model="edit.title" class="h-8 text-sm font-medium" aria-label="Title" />
          <textarea
            v-model="edit.description"
            rows="5"
            placeholder="Description"
            class="w-full rounded-lg border border-border bg-background px-2.5 py-1.5 text-xs"
          />
          <div class="grid grid-cols-2 gap-2">
            <Input v-model="edit.assignee" placeholder="Assignee" class="h-8 text-xs" />
            <Input v-model="edit.dueAt" type="date" class="h-8 text-xs" aria-label="Due date" />
          </div>
          <div v-if="selected.linkedTickets.length" class="space-y-1">
            <span class="text-[10px] font-bold uppercase tracking-wider text-muted-foreground">Linked tickets</span>
            <NuxtLink
              v-for="ticket in selected.linkedTickets"
              :key="ticket.ticketId"
              :to="`/dashboard/tickets/${ticket.ticketId}`"
              class="block text-xs hover:underline"
            >
              <span class="font-mono">{{ ticket.ticketNumber }}</span> {{ ticket.title }}
              <span class="text-muted-foreground">({{ ticket.status }}{{ ticket.blocksClosure ? ', blocking' : '' }})</span>
            </NuxtLink>
          </div>
          <div class="flex items-center justify-between pt-1">
            <Button
              variant="ghost" size="sm" class="h-7 text-xs text-rose-600 gap-1"
              :disabled="selected.linkedTickets.length > 0"
              :title="selected.linkedTickets.length ? 'Unlink the task from its tickets first' : undefined"
              @click="removeTask(selected)"
            >
              <Trash2 class="size-3.5" /> Delete
            </Button>
            <Button size="sm" class="h-7 text-xs" :disabled="saving || !edit.title.trim()" @click="saveEdit">Save</Button>
          </div>
        </aside>
      </div>
    </template>
  </div>
</template>
