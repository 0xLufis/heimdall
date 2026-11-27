<script setup lang="ts">
/**
 * "Mentioned in tasks" of an object page (ticket, station): the board tasks whose description or a comment mentions
 * it (`GET /api/v1/tasks?mentions=<kind>:<id>`, the server checks visibility), with their state, assignee and blocker
 * flag, linking to each task and to the board filtered the same way. Renders nothing for an id that cannot be
 * mentioned (not a GUID).
 */
import { computed, onMounted, ref, watch } from 'vue'
import { AtSign, Lock } from 'lucide-vue-next'
import PageSection from '~/components/common/PageSection.vue'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import StatusBadge, { type StatusTone } from '~/components/common/StatusBadge.vue'
import { taskPath } from '~/utils/entityLinks'
import { fetchErrorMessage } from '~/utils/fetchError'
import { normalizeMentionId, tasksMentioningPath } from '~/utils/taskMentions'
import { statusCategoryLabel, taskBoardApi, type MentionKind, type TaskBoardTask } from '~/utils/taskTracking'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const props = defineProps<{ kind: MentionKind; id: string | null | undefined }>()

const target = computed(() => (props.id ? normalizeMentionId(props.kind, props.id) : null))
const tasks = ref<TaskBoardTask[]>([])
const loaded = ref(false)
const error = ref<string | null>(null)

const STATUS_TONE: Record<string, StatusTone> = { ToDo: 'neutral', InProgress: 'info', Done: 'ok' }
const columns = computed<DataTableColumn<TaskBoardTask>[]>(() => [
  { key: 'taskKey', label: t('tickets.mentionedTasks.key'), class: 'whitespace-nowrap' },
  { key: 'title', label: t('tickets.mentionedTasks.taskTitle'), primary: true },
  { key: 'status', label: t('common.words.status') },
  { key: 'assignee', label: t('tickets.mentionedTasks.assignee'), hideBelow: 'md' }
])
/** "... mention this ticket." per kind of object; a kind without its own sentence uses the generic one. */
const description = computed(() => (props.kind === 'ticket' || props.kind === 'machine')
  ? t(props.kind === 'ticket' ? 'tickets.mentionedTasks.descriptionTicket' : 'tickets.mentionedTasks.descriptionStation')
  : t('tickets.mentionedTasks.description'))
const rowTo = (t: TaskBoardTask) => taskPath(t.taskKey || t.id)

async function load() {
  if (!target.value) return
  try {
    tasks.value = await taskBoardApi.list({ mentions: `${props.kind}:${target.value}`, sort: 'status' })
    error.value = null
  } catch (err) {
    error.value = fetchErrorMessage(err, t('tickets.mentionedTasks.loadFailed'))
  } finally {
    loaded.value = true
  }
}
onMounted(load)
watch(target, () => { loaded.value = false; void load() })
</script>

<template>
  <PageSection
    v-if="target"
    :title="t('tickets.mentionedTasks.title')"
    :count="loaded && !error ? tasks.length : null"
    :description="description"
    flush
    data-testid="mentioned-in-tasks"
  >
    <p v-if="!loaded" class="px-4 py-3 text-sm text-muted-foreground" role="status">{{ t('tickets.mentionedTasks.loading') }}</p>
    <p v-else-if="error" class="px-4 py-3 text-sm text-rose-600 dark:text-rose-400">{{ error }}</p>
    <DataTable v-else :columns="columns" :rows="tasks" :row-to="rowTo" :caption="t('tickets.mentionedTasks.caption')" :empty="t('tickets.mentionedTasks.empty')" dense>
      <template #cell-taskKey="{ row }"><span class="font-mono text-xs text-muted-foreground">{{ row.taskKey ?? '—' }}</span></template>
      <template #cell-title="{ row }">
        <NuxtLink :to="rowTo(row)" class="font-medium hover:underline">{{ row.title }}</NuxtLink>
        <span v-if="row.isBlocked" class="ml-1.5 inline-flex items-center gap-0.5 text-xs text-amber-800 dark:text-amber-300"><Lock class="size-3" />{{ t('tickets.mentionedTasks.blocked') }}</span>
      </template>
      <template #cell-status="{ row }"><StatusBadge plain :tone="STATUS_TONE[row.status] ?? 'neutral'" :label="statusCategoryLabel(row.status)" /></template>
      <template #cell-assignee="{ row }">{{ row.assignee || t('tickets.mentionedTasks.unassigned') }}</template>
    </DataTable>
    <template #footer>
      <NuxtLink :to="tasksMentioningPath(kind, target)" class="inline-flex items-center gap-1 text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">
        <AtSign class="size-3" />{{ t('tickets.mentionedTasks.showOnBoard') }}
      </NuxtLink>
    </template>
  </PageSection>
</template>
