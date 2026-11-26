<script setup lang="ts">
/**
 * Organisational overview of the task board (/dashboard/tasks/overview): how many tasks are open, in progress,
 * done, overdue, due soon, blocked and unassigned, per person, per personnel group or per column, with each group's
 * most pressing open tasks. Scope: mine, team (everyone sharing a personnel group with the viewer) or the whole
 * organisation. Only tasks the viewer can already see on the board are counted (`GET /api/tasks/overview`).
 * Scope and grouping are kept in the URL (`?scope=team&groupBy=personnelGroup`).
 */
import { formatDate, formatDateTime } from '~/utils/dateFormat'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { AlertTriangle, BarChart3, CalendarClock, Lock, RefreshCw } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { SegmentedControl } from '~/components/ui/segmented-control'
import PageHeader from '~/components/common/PageHeader.vue'
import PageState from '~/components/common/PageState.vue'
import SkeletonPage from '~/components/skeletons/SkeletonPage.vue'
import TaskBoardNav from '~/components/tasks/TaskBoardNav.vue'
import TaskAssigneeAvatar from '~/components/tasks/TaskAssigneeAvatar.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { useTaskBoardLive } from '~/composables/useTaskBoardLive'
import { taskPath } from '~/utils/entityLinks'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'
import { priorityBadge } from '~/utils/taskBoardView'
import { OVERVIEW_COUNTS, OVERVIEW_GROUPINGS, OVERVIEW_SCOPES, isPersonGroup, overviewGroupLink, parseOverviewQuery } from '~/utils/taskOverview'
import { statusCategoryLabel, taskBoardApi, type TaskBoardOverview, type TaskOverviewGroupBy, type TaskOverviewScope } from '~/utils/taskTracking'

definePageMeta({ layout: 'shadcn-dashboard' })

const route = useRoute()
const router = useRouter()
const choice = computed(() => parseOverviewQuery(route.query))
const overview = ref<TaskBoardOverview | null>(null)
const loading = ref(false)
const loadError = ref<{ kind: 'forbidden' | 'error'; message: string } | null>(null)
const { showSkeleton, track } = useInitialLoad(() => !!overview.value)

const SCOPE_OPTIONS = OVERVIEW_SCOPES.map(s => ({ value: s.value, label: s.label, title: s.hint, testId: `task-overview-scope-${s.value}` }))
const GROUP_OPTIONS = OVERVIEW_GROUPINGS.map(g => ({ value: g.value, label: g.label, testId: `task-overview-group-${g.value}` }))
const scopeHint = computed(() => OVERVIEW_SCOPES.find(s => s.value === choice.value.scope)?.hint ?? '')

let sequence = 0
async function load() {
  const mine = ++sequence
  loading.value = true
  try {
    const answer = await taskBoardApi.overview({ scope: choice.value.scope, groupBy: choice.value.groupBy })
    if (mine !== sequence) return
    overview.value = answer
    loadError.value = null
  } catch (err) {
    if (mine !== sequence) return
    const status = asFetchError(err).statusCode
    loadError.value = status === 401 || status === 403
      ? { kind: 'forbidden', message: '' }
      : { kind: 'error', message: fetchErrorMessage(err, 'The task overview could not be loaded.') }
  } finally {
    if (mine === sequence) loading.value = false
  }
}

function set(next: { scope?: TaskOverviewScope; groupBy?: TaskOverviewGroupBy }) {
  const { scope, groupBy } = { ...choice.value, ...next }
  router.replace({ query: { ...route.query, scope, groupBy } })
}

watch(() => [choice.value.scope, choice.value.groupBy], () => { void load() })

// A change anywhere on the board (hub TaskBoardChanged) re-reads the overview once the burst is over.
const live = useTaskBoardLive(() => { void load() }, { delayMs: 1500 })
onMounted(() => { void track(load()) })
onBeforeUnmount(() => live.stop())

const due = (iso: string | null) => (iso ? formatDate(iso) : null)
const groupNoun = computed(() => ({ assignee: 'person', personnelGroup: 'personnel group', status: 'column' })[choice.value.groupBy])
</script>

<template>
  <div class="space-y-6 pb-12" data-testid="task-overview">
    <SkeletonPage v-if="showSkeleton" variant="overview" label="Loading the task overview…" />
    <template v-else>
      <PageHeader title="Task Overview" :icon="BarChart3" test-id="task-overview-title">
        <template #meta>
          <span>Open, overdue, blocked and unassigned tasks per {{ groupNoun }}.</span>
        </template>
        <template #actions>
          <TaskBoardNav current="overview" />
          <Button size="sm" variant="ghost" class="h-8 gap-1.5" :disabled="loading" aria-label="Refresh" @click="load">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': loading }" />
          </Button>
        </template>
      </PageHeader>

      <div class="flex flex-wrap items-center gap-x-6 gap-y-2" data-testid="task-overview-toolbar">
        <div class="flex items-center gap-2">
          <span class="text-xs text-muted-foreground">Scope</span>
          <SegmentedControl :model-value="choice.scope" :options="SCOPE_OPTIONS" size="sm" aria-label="Scope" data-testid="task-overview-scope" @update:model-value="set({ scope: $event as TaskOverviewScope })" />
        </div>
        <div class="flex items-center gap-2">
          <span class="text-xs text-muted-foreground">Group by</span>
          <SegmentedControl :model-value="choice.groupBy" :options="GROUP_OPTIONS" size="sm" aria-label="Group by" data-testid="task-overview-group" @update:model-value="set({ groupBy: $event as TaskOverviewGroupBy })" />
        </div>
      </div>
      <p class="text-xs text-muted-foreground max-w-3xl" data-testid="task-overview-scope-hint">{{ scopeHint }} Only tasks you can see on the board are counted.</p>

      <PageState v-if="loadError && !overview" :kind="loadError.kind" entity="task overview" :message="loadError.message" back-to="/dashboard/tasks" back-label="Task Board" @retry="load" />
      <template v-else-if="overview">
        <p v-if="loadError" class="text-sm text-rose-600 dark:text-rose-400">{{ loadError.message }}</p>
        <p v-if="overview.people.length" class="text-xs text-muted-foreground" data-testid="task-overview-people">
          Counting the tasks of {{ overview.people.map(p => p.name).join(', ') }}.
        </p>
        <p v-if="overview.truncated" class="flex items-center gap-1.5 text-xs text-amber-800 dark:text-amber-300" data-testid="task-overview-truncated">
          <AlertTriangle class="size-3.5" />More tasks exist than the overview reads (the newest 10000 are counted).
        </p>

        <!-- Totals: every task of the scope once -->
        <dl class="grid grid-cols-2 sm:grid-cols-4 xl:grid-cols-8 gap-2" data-testid="task-overview-totals">
          <div v-for="c in OVERVIEW_COUNTS" :key="c.key" class="rounded-lg border border-border bg-card px-3 py-2" :title="c.title">
            <dt class="text-2xs font-medium text-muted-foreground">{{ c.label }}</dt>
            <dd
              class="text-xl font-semibold tabular-nums"
              :class="c.warn && overview.totals[c.key] > 0 ? 'text-amber-700 dark:text-amber-300' : 'text-foreground'"
              :data-testid="`task-overview-total-${c.key}`"
            >{{ overview.totals[c.key] }}</dd>
          </div>
        </dl>
        <p class="text-2xs text-muted-foreground">Due soon: within {{ overview.dueSoonDays }} day{{ overview.dueSoonDays === 1 ? '' : 's' }}. Generated {{ formatDateTime(overview.generatedAt) }}.</p>

        <p v-if="overview.totals.total === 0" class="rounded-lg border border-dashed border-border p-8 text-center text-sm text-muted-foreground" data-testid="task-overview-empty">
          {{ choice.scope === 'mine' ? 'No task is assigned to you.' : choice.scope === 'team' ? 'Neither you nor anyone sharing a personnel group with you has a task.' : 'The board has no tasks yet.' }}
          <NuxtLink to="/dashboard/tasks" class="underline">Open the task board</NuxtLink>
        </p>

        <div v-else class="grid grid-cols-1 lg:grid-cols-2 gap-4" data-testid="task-overview-groups">
          <section
            v-for="group in overview.groups"
            :key="group.key ?? `none-${group.label}`"
            class="rounded-lg border border-border bg-card"
            :data-testid="`task-overview-group-${group.key ?? 'none'}`"
          >
            <header class="flex items-center justify-between gap-2 border-b border-border px-4 py-2.5">
              <h2 class="flex min-w-0 items-center gap-2 text-sm font-semibold">
                <TaskAssigneeAvatar v-if="isPersonGroup(group, overview.groupBy)" :name="group.label" size="sm" />
                <NuxtLink v-if="overviewGroupLink(group, overview.groupBy)" :to="overviewGroupLink(group, overview.groupBy)!" class="truncate hover:underline">{{ group.label }}</NuxtLink>
                <span v-else class="truncate" :class="group.key ? '' : 'text-muted-foreground'">{{ group.label }}</span>
              </h2>
              <span class="shrink-0 text-xs tabular-nums text-muted-foreground">{{ group.counts.open }} open · {{ group.counts.total }} total</span>
            </header>
            <dl class="flex flex-wrap gap-x-4 gap-y-1 px-4 py-2 text-xs" :data-testid="`task-overview-counts-${group.key ?? 'none'}`">
              <div v-for="c in OVERVIEW_COUNTS.filter(x => x.key !== 'open')" :key="c.key" class="flex items-baseline gap-1" :title="c.title">
                <dt class="text-muted-foreground">{{ c.label }}</dt>
                <dd class="font-semibold tabular-nums" :class="c.warn && group.counts[c.key] > 0 ? 'text-amber-700 dark:text-amber-300' : ''">{{ group.counts[c.key] }}</dd>
              </div>
            </dl>
            <ul v-if="group.openTasks.length" class="divide-y divide-border border-t border-border">
              <li v-for="t in group.openTasks" :key="t.id" class="flex flex-wrap items-center gap-x-2 gap-y-1 px-4 py-1.5 text-xs">
                <NuxtLink :to="taskPath(t.key || t.id)" class="font-mono font-semibold hover:underline">{{ t.key ?? 'Task' }}</NuxtLink>
                <NuxtLink :to="taskPath(t.key || t.id)" class="min-w-0 flex-1 truncate hover:underline">{{ t.title }}</NuxtLink>
                <span class="text-muted-foreground">{{ statusCategoryLabel(t.status) }}</span>
                <span class="rounded px-1 py-px text-2xs" :class="priorityBadge(t.priority).className" :title="priorityBadge(t.priority).title">{{ t.priority }}</span>
                <span v-if="overview.groupBy !== 'assignee' && t.assignee" class="text-muted-foreground">{{ t.assignee }}</span>
                <span v-if="t.isBlocked" class="inline-flex items-center gap-0.5 text-amber-800 dark:text-amber-300" title="Waiting for a blocker"><Lock class="size-3" />Blocked</span>
                <span
                  v-if="t.dueAt"
                  class="inline-flex items-center gap-0.5"
                  :class="t.isOverdue ? 'font-semibold text-rose-600 dark:text-rose-400' : t.isDueSoon ? 'text-amber-800 dark:text-amber-300' : 'text-muted-foreground'"
                ><CalendarClock class="size-3" />{{ t.isOverdue ? 'Overdue ' : '' }}{{ due(t.dueAt) }}</span>
              </li>
            </ul>
            <p v-else class="border-t border-border px-4 py-2 text-xs text-muted-foreground">No open tasks.</p>
            <p v-if="group.openTasksTruncated" class="border-t border-border px-4 py-1.5 text-2xs text-muted-foreground">
              The {{ group.openTasks.length }} most pressing of {{ group.counts.open }} open tasks (overdue first, then priority).
            </p>
          </section>
        </div>
      </template>
    </template>
  </div>
</template>
