<script setup lang="ts">
import { formatDateTime } from '~/utils/dateFormat'
import { computed, onBeforeUnmount, onMounted } from 'vue'
import { Button } from '@/components/ui/button'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { useLuaSchedules } from '~/composables/useLuaSchedules'
import type { LuaSchedule } from '~/types/lua'
import { describeCron, describeInterval, formatInZone } from '~/utils/lua/cronSchedule'
import { RefreshCwIcon } from 'lucide-vue-next'

/** Every scheduled script with its schedule, state, next run and last outcome; refreshed when a run finishes. */
const emit = defineEmits<{ (e: 'select', scriptId: string): void }>()

const api = useLuaSchedules()
const { showSkeleton, track } = useInitialLoad()

const rows = computed(() => api.schedules.value)

function stateOf(s: LuaSchedule): { label: string; classes: string } {
  if (!s.configured) return { label: 'No schedule', classes: 'bg-muted text-muted-foreground' }
  if (!s.scriptActive) return { label: 'Script disabled', classes: 'bg-muted text-muted-foreground' }
  if (!s.scriptScheduled) return { label: 'Trigger not Scheduled', classes: 'bg-amber-500/15 text-amber-600' }
  if (!s.enabled) return { label: 'Paused', classes: 'bg-amber-500/15 text-amber-600' }
  if (s.running) return { label: 'Running', classes: 'bg-blue-500/15 text-blue-500' }
  if (!s.nextRunAt) return { label: 'Finished', classes: 'bg-muted text-muted-foreground' }
  return { label: 'Active', classes: 'bg-emerald-500/15 text-emerald-500' }
}

const describe = (s: LuaSchedule) =>
  !s.configured ? '—' : s.kind === 'Interval' ? describeInterval(s.intervalSeconds) : describeCron(s.cronExpression) ?? s.cronExpression

const LAST_CLASSES: Record<string, string> = {
  Succeeded: 'text-emerald-500', Failed: 'text-red-500', TimedOut: 'text-amber-600', Skipped: 'text-muted-foreground', Running: 'text-blue-500'
}

const refresh = () => api.fetchSchedules().catch(() => {})

let unsubscribe: (() => void) | null = null
let refreshTimer: ReturnType<typeof setTimeout> | null = null
onMounted(() => {
  void track(refresh())
  // A finished run changes last status and next run: refetch once per burst of events.
  unsubscribe = api.onRunFinished(() => {
    if (refreshTimer) clearTimeout(refreshTimer)
    refreshTimer = setTimeout(refresh, 500)
  })
})
onBeforeUnmount(() => {
  unsubscribe?.()
  if (refreshTimer) clearTimeout(refreshTimer)
})

defineExpose({ refresh })
</script>

<template>
  <div class="space-y-3" data-testid="lua-schedule-overview">
    <div class="flex items-center justify-between">
      <p class="text-sm text-muted-foreground">Scripts with the trigger <strong>Scheduled</strong>, soonest next run first.</p>
      <Button size="sm" variant="outline" class="h-8 gap-1.5 text-xs" :disabled="api.loading.value" @click="refresh">
        <RefreshCwIcon class="h-3.5 w-3.5" :class="api.loading.value ? 'animate-spin' : ''" />
        Refresh
      </Button>
    </div>
    <p v-if="api.error.value" class="text-xs text-red-500">{{ api.error.value }}</p>

    <SkeletonTable v-if="showSkeleton" :rows="4" :columns="5" :toolbar="false" />
    <p v-else-if="!rows.length" class="rounded-lg border border-dashed p-6 text-center text-sm text-muted-foreground" data-testid="schedule-overview-empty">
      No scheduled scripts yet. Create a script with the trigger "Scheduled" and give it a schedule.
    </p>
    <div v-else class="overflow-x-auto rounded-lg border border-border">
      <table class="w-full text-left text-xs">
        <thead class="bg-muted/40 text-muted-foreground">
          <tr>
            <th class="px-3 py-2 font-medium">Script</th>
            <th class="px-3 py-2 font-medium">Schedule</th>
            <th class="px-3 py-2 font-medium">State</th>
            <th class="px-3 py-2 font-medium">Next run</th>
            <th class="px-3 py-2 font-medium">Last run</th>
          </tr>
        </thead>
        <tbody>
          <tr
            v-for="s in rows"
            :key="s.scriptId"
            class="cursor-pointer border-t border-border/60 hover:bg-muted/30"
            data-testid="schedule-overview-row"
            @click="emit('select', s.scriptId)"
          >
            <td class="px-3 py-2 font-medium text-foreground">{{ s.scriptName }}</td>
            <td class="px-3 py-2">
              <div>{{ describe(s) }}</div>
              <div class="text-2xs text-muted-foreground">{{ s.timeZone }}</div>
            </td>
            <td class="px-3 py-2">
              <span class="rounded px-1.5 py-0.5 text-2xs font-semibold" :class="stateOf(s).classes">{{ stateOf(s).label }}</span>
            </td>
            <td class="px-3 py-2 tabular-nums">{{ s.nextRunAt ? formatInZone(s.nextRunAt, s.timeZone) : '—' }}</td>
            <td class="px-3 py-2">
              <span v-if="s.lastRunAt" :class="LAST_CLASSES[s.lastRunStatus ?? ''] ?? ''">{{ s.lastRunStatus }}</span>
              <span v-if="s.lastRunAt" class="ml-1 text-muted-foreground">{{ formatDateTime(s.lastRunAt) }}</span>
              <span v-else class="text-muted-foreground">never</span>
            </td>
          </tr>
        </tbody>
      </table>
    </div>
  </div>
</template>
