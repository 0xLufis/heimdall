<script setup lang="ts">
/**
 * Who the backend's rate limits are turning away right now: callers and reporters (agents on MQTT,
 * crash reports, kiosk and machine tickets) with rejections in the last 15 minutes, so an operator
 * sees a flooding agent. Read-only; the limits themselves are configuration (`RateLimiting`,
 * docs/guide/CONFIGURATION_REFERENCE.md).
 *
 * Data: `GET /api/v1/admin/rate-limits` on the web origin (SystemAdministration).
 */
import { apiV1 } from '~/utils/apiV1'
import { computed, onMounted, ref } from 'vue'
import { RefreshCw } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import PageSection from '~/components/common/PageSection.vue'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { fetchErrorMessage } from '~/utils/fetchError'
import { formatDateTime } from '~/utils/dateFormat'
import type { TableSort } from '~/utils/dataTable'

interface ThrottledReporter { scope: string; reporter: string; rejected: number; firstRejectedAt: string; lastRejectedAt: string }
interface RateLimitStatus {
  enabled: boolean
  limits: Record<string, { permitLimit: number; windowSeconds: number }>
  throttled: ThrottledReporter[]
}

const SCOPE_LABELS: Record<string, string> = {
  anonymous: 'Anonymous endpoints', auth: 'Sign-in and credential endpoints', reports: 'Report endpoints',
  mqtt: 'MQTT messages', 'crash-report': 'Crash reports', 'recipe-change': 'Recipe changes', 'kiosk-ticket': 'Kiosk tickets', 'kiosk-station-miss': 'Refused kiosk station lookups', 'machine-ticket': 'Machine-raised tickets'
}
const scopeLabel = (scope: string) => SCOPE_LABELS[scope] ?? SCOPE_LABELS[scope.toLowerCase()] ?? scope

const status = ref<RateLimitStatus | null>(null)
const error = ref('')
const refreshing = ref(false)
const { showSkeleton, track } = useInitialLoad()

async function load() {
  try {
    status.value = await apiV1<RateLimitStatus>('admin/rate-limits')
    error.value = ''
  } catch (caught) {
    error.value = fetchErrorMessage(caught, 'The rate limit status could not be loaded.')
  }
}
async function refresh() {
  refreshing.value = true
  try { await load() } finally { refreshing.value = false }
}
onMounted(() => { void track(load()) })

const rows = computed(() => (status.value?.throttled ?? []).map(r => ({ ...r, id: `${r.scope}|${r.reporter}` })))
const sort = ref<TableSort | null>({ key: 'lastRejectedAt', dir: 'desc' })
const columns: DataTableColumn<ThrottledReporter & { id: string }>[] = [
  { key: 'reporter', label: 'Caller or reporter', sortable: true, class: 'min-w-48' },
  { key: 'scope', label: 'Limit', sortable: true, sortValue: r => scopeLabel(r.scope) },
  { key: 'rejected', label: 'Rejected', sortable: true, align: 'right' },
  { key: 'firstRejectedAt', label: 'First', sortable: true, sortValue: r => Date.parse(r.firstRejectedAt), hideBelow: 'lg', class: 'whitespace-nowrap' },
  { key: 'lastRejectedAt', label: 'Last', sortable: true, sortValue: r => Date.parse(r.lastRejectedAt), class: 'whitespace-nowrap' }
]
const limitOf = (scope: string) => {
  const limit = status.value?.limits?.[scope]
  return limit ? `${limit.permitLimit} per ${limit.windowSeconds} s` : ''
}
</script>

<template>
  <PageSection
    title="Throttled callers and reporters"
    :count="status ? rows.length : null"
    description="Who the rate limits turned away in the last 15 minutes. An agent listed here sends more than its limit allows."
    flush
    data-testid="throttled-reporters"
  >
    <template #actions>
      <StatusBadge v-if="status" :tone="status.enabled ? 'ok' : 'warn'" :label="status.enabled ? 'Rate limiting on' : 'Rate limiting off'" />
      <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" aria-label="Refresh" @click="refresh">
        <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" />
      </Button>
    </template>
    <SkeletonTable v-if="showSkeleton" :columns="4" :rows="3" :toolbar="false" />
    <p v-else-if="error && !status" class="px-4 py-6 text-sm text-muted-foreground" role="alert" data-testid="throttled-reporters-error">{{ error }}</p>
    <DataTable
      v-else
      v-model:sort="sort"
      :columns="columns"
      :rows="rows"
      caption="Callers and reporters rejected by the rate limits"
      :empty="status?.enabled === false ? 'Rate limiting is switched off, so nothing is rejected.' : 'Nobody was turned away in the last 15 minutes.'"
    >
      <template #cell-reporter="{ row }"><span class="font-mono text-xs [overflow-wrap:anywhere]">{{ row.reporter }}</span></template>
      <template #cell-scope="{ row }">
        <span>{{ scopeLabel(row.scope) }}<span v-if="limitOf(row.scope)" class="text-muted-foreground tabular-nums"> · {{ limitOf(row.scope) }}</span></span>
      </template>
      <template #cell-rejected="{ row }"><span class="tabular-nums">{{ row.rejected }}</span></template>
      <template #cell-firstRejectedAt="{ row }"><span class="text-muted-foreground tabular-nums">{{ formatDateTime(row.firstRejectedAt, true) }}</span></template>
      <template #cell-lastRejectedAt="{ row }"><span class="tabular-nums">{{ formatDateTime(row.lastRejectedAt, true) }}</span></template>
    </DataTable>
  </PageSection>
</template>
