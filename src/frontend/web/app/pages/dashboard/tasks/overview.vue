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
import { useAppI18n } from '~/composables/useAppI18n'

definePageMeta({ layout: 'shadcn-dashboard' })

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

const route = useRoute()
const router = useRouter()
const choice = computed(() => parseOverviewQuery(route.query))
const overview = ref<TaskBoardOverview | null>(null)
const loading = ref(false)
const loadError = ref<{ kind: 'forbidden' | 'error'; message: string } | null>(null)
const { showSkeleton, track } = useInitialLoad(() => !!overview.value)

const SCOPE_OPTIONS = computed(() => OVERVIEW_SCOPES.map(s => ({
  value: s.value, label: tEnum('tasks.overview.scopes', s.value), title: tEnum('tasks.overview.scopeHints', s.value), testId: `task-overview-scope-${s.value}`
})))
const GROUP_OPTIONS = computed(() => OVERVIEW_GROUPINGS.map(g => ({ value: g.value, label: tEnum('tasks.overview.groupings', g.value), testId: `task-overview-group-${g.value}` })))
const scopeHint = computed(() => tEnum('tasks.overview.scopeHints', choice.value.scope, ''))
/** The counts with their labels and hints in the current language. */
const COUNTS = computed(() => OVERVIEW_COUNTS.map(c => ({ ...c, label: tEnum('tasks.overview.counts', c.key), title: tEnum('tasks.overview.countHints', c.key) })))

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
      : { kind: 'error', message: fetchErrorMessage(err, t('tasks.overview.loadFailed')) }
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
const metaLine = computed(() => tEnum('tasks.overview.meta', choice.value.groupBy, ''))
</script>

<template>
  <div class="space-y-6 pb-12" data-testid="task-overview">
    <SkeletonPage v-if="showSkeleton" variant="overview" :label="t('tasks.overview.loading')" />
    <template v-else>
      <PageHeader :title="t('tasks.overview.title')" :icon="BarChart3" test-id="task-overview-title">
        <template #meta>
          <span>{{ metaLine }}</span>
        </template>
        <template #actions>
          <TaskBoardNav current="overview" />
          <Button size="sm" variant="ghost" class="h-8 gap-1.5" :disabled="loading" :aria-label="t('common.actions.refresh')" @click="load">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': loading }" />
          </Button>
        </template>
      </PageHeader>

      <div class="flex flex-wrap items-center gap-x-6 gap-y-2" data-testid="task-overview-toolbar">
        <div class="flex items-center gap-2">
          <span class="text-xs text-muted-foreground">{{ t('tasks.overview.scope') }}</span>
          <SegmentedControl :model-value="choice.scope" :options="SCOPE_OPTIONS" size="sm" :aria-label="t('tasks.overview.scope')" data-testid="task-overview-scope" @update:model-value="set({ scope: $event as TaskOverviewScope })" />
        </div>
        <div class="flex items-center gap-2">
          <span class="text-xs text-muted-foreground">{{ t('tasks.overview.groupBy') }}</span>
          <SegmentedControl :model-value="choice.groupBy" :options="GROUP_OPTIONS" size="sm" :aria-label="t('tasks.overview.groupBy')" data-testid="task-overview-group" @update:model-value="set({ groupBy: $event as TaskOverviewGroupBy })" />
        </div>
      </div>
      <p class="text-xs text-muted-foreground max-w-3xl" data-testid="task-overview-scope-hint">{{ scopeHint }} {{ t('tasks.overview.visibleOnly') }}</p>

      <PageState v-if="loadError && !overview" :kind="loadError.kind" :entity="t('tasks.overview.entity')" :message="loadError.message" back-to="/dashboard/tasks" :back-label="t('nav.items.taskBoard')" @retry="load" />
      <template v-else-if="overview">
        <p v-if="loadError" class="text-sm text-rose-600 dark:text-rose-400">{{ loadError.message }}</p>
        <p v-if="overview.people.length" class="text-xs text-muted-foreground" data-testid="task-overview-people">
          {{ t('tasks.overview.people', { names: overview.people.map(p => p.name).join(', ') }) }}
        </p>
        <p v-if="overview.truncated" class="flex items-center gap-1.5 text-xs text-amber-800 dark:text-amber-300" data-testid="task-overview-truncated">
          <AlertTriangle class="size-3.5" />{{ t('tasks.overview.truncated') }}
        </p>

        <!-- Totals: every task of the scope once -->
        <dl class="grid grid-cols-2 sm:grid-cols-4 xl:grid-cols-8 gap-2" data-testid="task-overview-totals">
          <div v-for="c in COUNTS" :key="c.key" class="rounded-lg border border-border bg-card px-3 py-2" :title="c.title">
            <dt class="text-2xs font-medium text-muted-foreground">{{ c.label }}</dt>
            <dd
              class="text-xl font-semibold tabular-nums"
              :class="c.warn && overview.totals[c.key] > 0 ? 'text-amber-700 dark:text-amber-300' : 'text-foreground'"
              :data-testid="`task-overview-total-${c.key}`"
            >{{ overview.totals[c.key] }}</dd>
          </div>
        </dl>
        <p class="text-2xs text-muted-foreground">{{ t('tasks.overview.dueSoonNote', { count: overview.dueSoonDays, time: formatDateTime(overview.generatedAt) }) }}</p>

        <p v-if="overview.totals.total === 0" class="rounded-lg border border-dashed border-border p-8 text-center text-sm text-muted-foreground" data-testid="task-overview-empty">
          {{ choice.scope === 'mine' ? t('tasks.overview.emptyMine') : choice.scope === 'team' ? t('tasks.overview.emptyTeam') : t('tasks.overview.emptyAll') }}
          <NuxtLink to="/dashboard/tasks" class="underline">{{ t('tasks.overview.openBoard') }}</NuxtLink>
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
              <span class="shrink-0 text-xs tabular-nums text-muted-foreground">{{ t('tasks.overview.groupCounts', { open: group.counts.open, total: group.counts.total }) }}</span>
            </header>
            <dl class="flex flex-wrap gap-x-4 gap-y-1 px-4 py-2 text-xs" :data-testid="`task-overview-counts-${group.key ?? 'none'}`">
              <div v-for="c in COUNTS.filter(x => x.key !== 'open')" :key="c.key" class="flex items-baseline gap-1" :title="c.title">
                <dt class="text-muted-foreground">{{ c.label }}</dt>
                <dd class="font-semibold tabular-nums" :class="c.warn && group.counts[c.key] > 0 ? 'text-amber-700 dark:text-amber-300' : ''">{{ group.counts[c.key] }}</dd>
              </div>
            </dl>
            <ul v-if="group.openTasks.length" class="divide-y divide-border border-t border-border">
              <li v-for="task in group.openTasks" :key="task.id" class="flex flex-wrap items-center gap-x-2 gap-y-1 px-4 py-1.5 text-xs">
                <NuxtLink :to="taskPath(task.key || task.id)" class="font-mono font-semibold hover:underline">{{ task.key ?? t('tasks.words.task') }}</NuxtLink>
                <NuxtLink :to="taskPath(task.key || task.id)" class="min-w-0 flex-1 truncate hover:underline">{{ task.title }}</NuxtLink>
                <span class="text-muted-foreground">{{ statusCategoryLabel(task.status) }}</span>
                <span class="rounded px-1 py-px text-2xs" :class="priorityBadge(task.priority).className" :title="priorityBadge(task.priority).title">{{ tEnum('tickets.priority', task.priority) }}</span>
                <span v-if="overview.groupBy !== 'assignee' && task.assignee" class="text-muted-foreground">{{ task.assignee }}</span>
                <span v-if="task.isBlocked" class="inline-flex items-center gap-0.5 text-amber-800 dark:text-amber-300" :title="t('tasks.overview.waitingTitle')"><Lock class="size-3" />{{ t('tasks.words.blocked') }}</span>
                <span
                  v-if="task.dueAt"
                  class="inline-flex items-center gap-0.5"
                  :class="task.isOverdue ? 'font-semibold text-rose-600 dark:text-rose-400' : task.isDueSoon ? 'text-amber-800 dark:text-amber-300' : 'text-muted-foreground'"
                ><CalendarClock class="size-3" />{{ task.isOverdue ? t('tasks.board.overdue', { date: due(task.dueAt) ?? '' }) : due(task.dueAt) }}</span>
              </li>
            </ul>
            <p v-else class="border-t border-border px-4 py-2 text-xs text-muted-foreground">{{ t('tasks.overview.noOpen') }}</p>
            <p v-if="group.openTasksTruncated" class="border-t border-border px-4 py-1.5 text-2xs text-muted-foreground">
              {{ t('tasks.overview.mostPressing', { shown: group.openTasks.length, open: group.counts.open }) }}
            </p>
          </section>
        </div>
      </template>
    </template>
  </div>
</template>
