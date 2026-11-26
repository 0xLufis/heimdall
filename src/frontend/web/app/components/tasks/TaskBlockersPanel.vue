<script setup lang="ts">
/**
 * Dependencies of one board task: "Blocked by" (tasks that have to be done first) and "Blocks" (tasks waiting for
 * this one); in both lists a dependency is removed, or added through a searchable picker of the board's tasks.
 * A change on the "Blocks" side is a change of the other task, so this task is re-read afterwards. Refusals of the server
 * (loop, duplicate, another organisation's task, unknown task) are shown with its message. With `readOnlyReason`
 * (a shared task the viewer may not change, `taskReadOnlyReason`) the lists show without add and remove actions.
 */
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import { Lock, Plus, X } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { SearchableSelect } from '~/components/ui/searchable-select'
import PageSection from '~/components/common/PageSection.vue'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import StatusBadge, { type StatusTone } from '~/components/common/StatusBadge.vue'
import { taskPath } from '~/utils/entityLinks'
import { fetchErrorMessage } from '~/utils/fetchError'
import { blockerCandidates } from '~/utils/taskBoardView'
import { blockerList, openBlockers, statusCategoryLabel, taskBoardApi, type TaskBoardTask, type TaskRef } from '~/utils/taskTracking'

const props = defineProps<{
  task: TaskBoardTask
  /** The board's tasks: the picker offers those of the same organisation. */
  tasks: readonly TaskBoardTask[]
  /** Why the dependencies cannot be changed here, or null. */
  readOnlyReason?: string | null
}>()
const emit = defineEmits<{ updated: [task: TaskBoardTask] }>()

const STATUS_TONE: Record<string, StatusTone> = { ToDo: 'neutral', InProgress: 'info', Done: 'ok' }
const columns: DataTableColumn<TaskRef>[] = [
  { key: 'key', label: 'Key', class: 'whitespace-nowrap' },
  { key: 'title', label: 'Title', primary: true },
  { key: 'status', label: 'Status' },
  { key: 'assignee', label: 'Assignee', hideBelow: 'md' }
]
const blockerColumns: DataTableColumn<TaskRef>[] = [...columns, { key: 'actions', label: '', align: 'right' }]
const shownColumns = computed(() => (props.readOnlyReason ? columns : blockerColumns))
const refTo = (r: TaskRef) => taskPath(r.key || r.id)

const open = computed(() => openBlockers(props.task))
const options = computed(() => blockerCandidates(props.task, props.tasks)
  .map(t => ({ id: t.id, label: `${t.taskKey ?? 'Task'} · ${t.title}`, sublabel: `${statusCategoryLabel(t.status)}${t.assignee ? ` · ${t.assignee}` : ''}` })))

const picked = ref<string | null>(null)
const busy = ref(false)

async function add() {
  if (!picked.value) return
  busy.value = true
  try {
    emit('updated', await taskBoardApi.addBlocker(props.task.id, picked.value))
    picked.value = null
  } catch (err) {
    toast.error(fetchErrorMessage(err, 'The blocker could not be added.'))
  } finally {
    busy.value = false
  }
}

/** The picked task now waits for this one. */
const pickedBlocked = ref<string | null>(null)
async function addBlocked() {
  if (!pickedBlocked.value) return
  busy.value = true
  try {
    await taskBoardApi.addBlocker(pickedBlocked.value, props.task.id)
    emit('updated', await taskBoardApi.get(props.task.id))
    pickedBlocked.value = null
  } catch (err) {
    toast.error(fetchErrorMessage(err, 'The dependency could not be added.'))
  } finally {
    busy.value = false
  }
}

async function removeBlocked(blocked: TaskRef) {
  busy.value = true
  try {
    await taskBoardApi.removeBlocker(blocked.id, props.task.id)
    emit('updated', await taskBoardApi.get(props.task.id))
  } catch (err) {
    toast.error(fetchErrorMessage(err, 'The dependency could not be removed.'))
  } finally {
    busy.value = false
  }
}

async function remove(blocker: TaskRef) {
  busy.value = true
  try {
    emit('updated', await taskBoardApi.removeBlocker(props.task.id, blocker.id))
  } catch (err) {
    toast.error(fetchErrorMessage(err, 'The blocker could not be removed.'))
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <PageSection
    title="Blockers"
    :count="task.blockedBy.length + task.blocks.length"
    description="A task waits for its blockers: it can only be moved to Done once every blocker is done."
    data-testid="task-blockers"
  >
    <div class="space-y-4 p-4">
      <p v-if="open.length" class="flex items-start gap-1.5 text-xs text-amber-800 dark:text-amber-300" data-testid="task-blocked-reason">
        <Lock class="size-3.5 mt-0.5 shrink-0" aria-hidden="true" />
        <span>Blocked: waiting for {{ blockerList(open) }}.</span>
      </p>
      <p v-if="readOnlyReason" class="flex items-start gap-1.5 text-xs text-muted-foreground" data-testid="task-blockers-read-only">
        <Lock class="size-3.5 mt-0.5 shrink-0" aria-hidden="true" />
        <span>{{ readOnlyReason }}</span>
      </p>

      <div class="space-y-2">
        <h3 class="text-xs font-semibold text-muted-foreground">Blocked by</h3>
        <DataTable :columns="shownColumns" :rows="task.blockedBy" row-key="id" :row-to="refTo" caption="Blocked by" empty="Nothing blocks this task." dense data-testid="task-blocked-by">
          <template #cell-key="{ row }"><span class="font-mono text-xs text-muted-foreground">{{ row.key ?? '—' }}</span></template>
          <template #cell-title="{ row }"><NuxtLink :to="refTo(row)" class="font-medium hover:underline">{{ row.title }}</NuxtLink></template>
          <template #cell-status="{ row }"><StatusBadge plain :tone="STATUS_TONE[row.status] ?? 'neutral'" :label="statusCategoryLabel(row.status)" /></template>
          <template #cell-assignee="{ row }">{{ row.assignee || 'Unassigned' }}</template>
          <template #cell-actions="{ row }">
            <Button
              variant="ghost" size="sm" class="h-7 w-7 p-0" :disabled="busy"
              :aria-label="`Remove blocker ${row.key ?? row.title}`" :title="`Remove blocker ${row.key ?? row.title}`"
              :data-testid="`task-blocker-remove-${row.key}`"
              @click.stop.prevent="remove(row)"
            ><X class="size-3.5" /></Button>
          </template>
        </DataTable>
        <div v-if="!readOnlyReason" class="flex flex-wrap items-center gap-2" data-testid="task-blocker-add">
          <div class="w-80 max-w-full">
            <SearchableSelect
              v-model="picked"
              :options="options"
              size="sm"
              clearable
              placeholder="Add a blocker…"
              search-placeholder="Key or title"
              empty-message="No other task of this organisation"
              aria-label="Task that has to be done first"
              data-testid="task-blocker-picker"
            />
          </div>
          <Button size="sm" class="h-8 gap-1 text-xs" :disabled="!picked || busy" data-testid="task-blocker-submit" @click="add"><Plus class="size-3.5" />Add blocker</Button>
        </div>
      </div>

      <div class="space-y-2">
        <h3 class="text-xs font-semibold text-muted-foreground">Blocks</h3>
        <DataTable :columns="shownColumns" :rows="task.blocks" row-key="id" :row-to="refTo" caption="Blocks" empty="No task waits for this one." dense data-testid="task-blocks">
          <template #cell-key="{ row }"><span class="font-mono text-xs text-muted-foreground">{{ row.key ?? '—' }}</span></template>
          <template #cell-title="{ row }"><NuxtLink :to="refTo(row)" class="font-medium hover:underline">{{ row.title }}</NuxtLink></template>
          <template #cell-status="{ row }"><StatusBadge plain :tone="STATUS_TONE[row.status] ?? 'neutral'" :label="statusCategoryLabel(row.status)" /></template>
          <template #cell-assignee="{ row }">{{ row.assignee || 'Unassigned' }}</template>
          <template #cell-actions="{ row }">
            <Button
              variant="ghost" size="sm" class="h-7 w-7 p-0" :disabled="busy"
              :aria-label="`${row.key ?? row.title} no longer waits for this task`" :title="`${row.key ?? row.title} no longer waits for this task`"
              :data-testid="`task-blocked-remove-${row.key}`"
              @click.stop.prevent="removeBlocked(row)"
            ><X class="size-3.5" /></Button>
          </template>
        </DataTable>
        <div v-if="!readOnlyReason" class="flex flex-wrap items-center gap-2" data-testid="task-blocked-add">
          <div class="w-80 max-w-full">
            <SearchableSelect
              v-model="pickedBlocked"
              :options="options"
              size="sm"
              clearable
              placeholder="Add a task that waits for this one…"
              search-placeholder="Key or title"
              empty-message="No other task of this organisation"
              aria-label="Task that waits for this one"
              data-testid="task-blocked-picker"
            />
          </div>
          <Button size="sm" class="h-8 gap-1 text-xs" :disabled="!pickedBlocked || busy" data-testid="task-blocked-submit" @click="addBlocked"><Plus class="size-3.5" />Add</Button>
        </div>
      </div>
    </div>
  </PageSection>
</template>
