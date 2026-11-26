<script setup lang="ts">
import { formatDateTime } from '~/utils/dateFormat'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { Button } from '@/components/ui/button'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import { useLuaSchedules } from '~/composables/useLuaSchedules'
import type { LuaScriptRun, LuaScriptRunStatus } from '~/types/lua'
import { isRunRefused, outputLines, refusedWrites, runRefusalReason } from '~/utils/lua/access'
import { HistoryIcon, RefreshCwIcon, ShieldAlertIcon } from 'lucide-vue-next'

/**
 * Run history of one script (scheduled, catch-up and run-now runs), newest first, paged. Finished runs arrive live
 * through the hub's `LuaScriptRunFinished`; `add(run)` lets the parent insert a run-now result at once.
 * A run refused before it started ("Run refused: ...") and a run with refused writes (`[access] ...` lines) are
 * marked on their row and explained at the top of the expanded run.
 */
const props = defineProps<{ scriptId: string | null }>()

const PAGE_SIZE = 10
const api = useLuaSchedules()
const runs = ref<LuaScriptRun[]>([])
const total = ref(0)
const page = ref(1)
const loading = ref(false)
const expanded = ref<string | null>(null)

const STATUS_CLASSES: Record<LuaScriptRunStatus, string> = {
  Running: 'bg-blue-500/15 text-blue-500',
  Succeeded: 'bg-emerald-500/15 text-emerald-500',
  Failed: 'bg-red-500/15 text-red-500',
  TimedOut: 'bg-amber-500/15 text-amber-600',
  Skipped: 'bg-muted text-muted-foreground'
}
const TRIGGER_LABELS = { Schedule: 'Scheduled', CatchUp: 'Catch-up', RunNow: 'Run now' } as const

async function load(reset = true) {
  if (!props.scriptId) {
    runs.value = []
    total.value = 0
    return
  }
  loading.value = true
  try {
    const next = reset ? 1 : page.value + 1
    const result = await api.listRuns(props.scriptId, next, PAGE_SIZE)
    runs.value = reset ? result.items : [...runs.value, ...result.items.filter(r => !runs.value.some(x => x.id === r.id))]
    total.value = result.total
    page.value = next
  } catch {
    // api.error carries the message
  } finally {
    loading.value = false
  }
}
watch(() => props.scriptId, () => load(true), { immediate: true })

/** Inserts or updates a run (live event or run-now result). */
function add(run: LuaScriptRun) {
  if (run.scriptId !== props.scriptId) return
  const index = runs.value.findIndex(r => r.id === run.id)
  if (index >= 0) {
    runs.value.splice(index, 1, run)
  } else {
    runs.value = [run, ...runs.value]
    total.value++
  }
}

let unsubscribe: (() => void) | null = null
onMounted(() => { unsubscribe = api.onRunFinished(add) })
onBeforeUnmount(() => unsubscribe?.())

const hasMore = computed(() => runs.value.length < total.value)

defineExpose({ add, reload: () => load(true) })

function formatDuration(ms: number) {
  if (ms < 1000) return `${ms} ms`
  if (ms < 60_000) return `${(ms / 1000).toFixed(1)} s`
  return `${Math.floor(ms / 60_000)} min ${Math.round((ms % 60_000) / 1000)} s`
}
const formatTime = (iso: string) => formatDateTime(iso, true)
</script>

<template>
  <div class="space-y-2 p-4" data-testid="lua-run-history">
    <div class="flex items-center justify-between">
      <div class="flex items-center gap-2 text-sm font-semibold">
        <HistoryIcon class="h-4 w-4 text-primary" />
        Run history
        <span class="text-xs font-normal text-muted-foreground">({{ total }})</span>
      </div>
      <Button size="sm" variant="ghost" class="h-7 px-2" :disabled="loading || !scriptId" aria-label="Refresh run history" @click="load(true)">
        <RefreshCwIcon class="h-3.5 w-3.5" :class="loading ? 'animate-spin' : ''" />
      </Button>
    </div>

    <p v-if="!scriptId" class="text-xs text-muted-foreground">Runs of a saved script appear here.</p>
    <SkeletonTable v-else-if="!runs.length && loading" :rows="3" :columns="4" :toolbar="false" />
    <p v-else-if="!runs.length" class="text-xs text-muted-foreground" data-testid="run-history-empty">No runs yet.</p>

    <ul v-else class="divide-y divide-border/60 rounded-md border border-border/60">
      <li v-for="run in runs" :key="run.id" class="text-xs" data-testid="run-history-row">
        <button
          type="button"
          class="flex w-full items-center gap-3 px-3 py-2 text-left hover:bg-muted/40"
          :data-refused="isRunRefused(run.error) || undefined"
          :aria-expanded="expanded === run.id"
          @click="expanded = expanded === run.id ? null : run.id"
        >
          <span class="w-20 shrink-0 rounded px-1.5 py-0.5 text-center text-2xs font-semibold" :class="STATUS_CLASSES[run.status]" data-testid="run-status">
            {{ run.status === 'TimedOut' ? 'Timed out' : run.status }}
          </span>
          <span class="min-w-0 flex-1">
            <span class="block truncate text-[13px]">{{ formatTime(run.startedAt) }}</span>
            <span v-if="isRunRefused(run.error)" class="flex items-center gap-1 text-xs text-rose-700 dark:text-rose-300" data-testid="run-refused-mark">
              <ShieldAlertIcon class="size-3.5 shrink-0" aria-hidden="true" /><span class="truncate">Run refused: {{ runRefusalReason(run.error) }}</span>
            </span>
            <span v-else-if="refusedWrites(run.output).length" class="flex items-center gap-1 text-xs text-amber-800 dark:text-amber-300" data-testid="run-access-mark">
              <ShieldAlertIcon class="size-3.5 shrink-0" aria-hidden="true" />{{ refusedWrites(run.output).length }} {{ refusedWrites(run.output).length === 1 ? 'write' : 'writes' }} refused
            </span>
          </span>
          <span class="hidden shrink-0 text-muted-foreground sm:inline">{{ TRIGGER_LABELS[run.trigger] }}</span>
          <span class="w-16 shrink-0 text-right tabular-nums text-muted-foreground">{{ run.status === 'Skipped' ? '—' : formatDuration(run.durationMs) }}</span>
          <span class="w-16 shrink-0 text-right tabular-nums text-muted-foreground" :title="`${run.writesApplied} writes applied`">{{ run.writesApplied }} writes</span>
        </button>
        <div v-if="expanded === run.id" class="space-y-2 bg-muted/20 px-3 py-2" data-testid="run-details">
          <p class="text-muted-foreground">
            <template v-if="run.scheduledFor">Scheduled for {{ formatTime(run.scheduledFor) }}. </template>
            <template v-if="run.triggeredBy">Started by {{ run.triggeredBy }}. </template>
            <template v-if="run.runAs">Ran as {{ run.runAs }}.</template>
            <template v-else>No run-as user: restricted run.</template>
          </p>
          <div v-if="isRunRefused(run.error)" class="flex items-start gap-2 rounded-md border border-rose-600/40 bg-rose-500/10 px-3 py-2 text-[13px] text-rose-800 dark:text-rose-200" role="alert" data-testid="run-refused">
            <ShieldAlertIcon class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
            <div class="min-w-0">
              <div class="font-medium">Run refused</div>
              <div class="[overflow-wrap:anywhere]">{{ runRefusalReason(run.error) }}</div>
            </div>
          </div>
          <div v-if="refusedWrites(run.output).length" class="flex items-start gap-2 rounded-md border border-amber-600/40 bg-amber-500/10 px-3 py-2 text-[13px] text-amber-900 dark:text-amber-200" data-testid="run-access-refusals">
            <ShieldAlertIcon class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
            <div class="min-w-0">
              <div class="font-medium">{{ refusedWrites(run.output).length === 1 ? 'A write was' : `${refusedWrites(run.output).length} writes were` }} refused: the run-as user lacks the right</div>
              <ul class="mt-0.5 space-y-0.5">
                <li v-for="(line, i) in refusedWrites(run.output)" :key="i" class="[overflow-wrap:anywhere]">{{ line }}</li>
              </ul>
            </div>
          </div>
          <pre v-if="run.output" class="max-h-48 overflow-auto whitespace-pre-wrap rounded-md bg-black/40 p-2 font-mono text-xs text-emerald-300"><span v-for="(line, i) in outputLines(run.output)" :key="i" class="block" :class="line.access ? 'text-amber-300' : ''">{{ line.text }}</span></pre>
          <pre v-if="run.error && !isRunRefused(run.error)" class="max-h-32 overflow-auto whitespace-pre-wrap rounded border border-red-800/40 bg-red-950/40 p-2 font-mono text-2xs text-red-300">{{ run.error }}</pre>
          <p v-if="!run.output && !run.error" class="text-muted-foreground">No output.</p>
        </div>
      </li>
    </ul>

    <Button v-if="hasMore" size="sm" variant="outline" class="h-7 w-full text-xs" :disabled="loading" @click="load(false)">Load older runs</Button>
  </div>
</template>
