<script setup lang="ts">
/**
 * The machine directory as a table: stations grouped by line, with their status, live state and key
 * figures; every row links to the station's own page. The default view of /dashboard/machines.
 *
 * Props: machines (directory records), groupBy ('line' | 'type' | 'none').
 * Emits: quick-view (machine) for the triage drawer, context-menu (machine, event).
 * Live cells are separate components (`MachineLiveValue`), so telemetry updates do not re-render
 * the table; sorting by a live column uses the values at the moment the sort is chosen.
 */
import { enumLabel } from '~/utils/enumLabels'
import { computed, ref, toRaw } from 'vue'
import { useIntervalFn } from '@vueuse/core'
import { PanelRightOpen } from 'lucide-vue-next'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import MachineLiveValue from '~/components/machines/MachineLiveValue.vue'
import { useStationTelemetry } from '~/composables/useStationTelemetry'
import { controllerPath, machinePath } from '~/utils/entityLinks'
import { stationStatus } from '~/utils/stationStatus'
import type { TableSort } from '~/utils/dataTable'
import { useAppI18n } from '~/composables/useAppI18n'

const props = withDefaults(defineProps<{
  machines: any[]
  groupBy?: 'line' | 'type' | 'none'
}>(), { groupBy: 'line' })

defineEmits<{
  'quick-view': [machine: any]
  'context-menu': [machine: any, event: MouseEvent]
}>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const { stationKpis } = useStationTelemetry()
const now = ref(Date.now())
useIntervalFn(() => { now.value = Date.now() }, 15_000)

const sort = ref<TableSort | null>({ key: 'name', dir: 'asc' })

/** The station's KPI as it is right now, read without subscribing (see the header comment). */
const snapshot = (m: any) => {
  const map = toRaw(toRaw(stationKpis).value) as Record<string, any>
  const key = (v: unknown) => String(v || '').trim().toUpperCase()
  return map[key(m.id)] || map[key(m.pinnedObjectHandle)] || map[key(m.customIdentifier)] || null
}
const STATE_ORDER: Record<string, number> = { FAULTED: 0, WARNING: 1, MAINTENANCE: 2, IDLE: 3, RUNNING: 4 }
const words = (value: unknown) => enumLabel(value, '')

const columns = computed<DataTableColumn[]>(() => [
  { key: 'name', label: t('machines.table.station'), sortable: true, sortValue: m => m.name || m.customIdentifier || m.displayName, class: 'min-w-48' },
  { key: 'machineType', label: t('machines.table.type'), sortable: true, hideBelow: 'lg', class: 'whitespace-nowrap' },
  { key: 'status', label: t('machines.table.status'), sortable: true },
  { key: 'state', label: t('machines.table.liveState'), sortable: true, sortValue: m => STATE_ORDER[snapshot(m)?.operationalStatus] ?? null },
  { key: 'oee', label: 'OEE', sortable: true, sortValue: m => snapshot(m)?.oee, align: 'right' },
  { key: 'partsPerHour', label: t('machines.table.partsPerHour'), sortable: true, sortValue: m => snapshot(m)?.partsPerHour, align: 'right', hideBelow: 'md' },
  { key: 'tickets', label: t('machines.table.openTickets'), sortable: true, sortValue: m => snapshot(m)?.activeTicketCount, align: 'right' },
  { key: 'controllers', label: t('machines.table.controllers'), hideBelow: '2xl' },
  { key: 'lastSample', label: t('machines.table.lastSample'), hideBelow: '2xl' },
  { key: 'actions', label: '', align: 'right', class: 'w-10 max-sm:hidden' }
])

const groupOf = (m: any) => props.groupBy === 'type' ? words(m.machineType) : (m.lineGroupName || m.groupId)
</script>

<template>
  <div class="rounded-lg border border-border bg-card overflow-hidden" data-testid="machine-table">
    <DataTable
      v-model:sort="sort"
      :columns="columns"
      :rows="machines"
      :row-to="(m: any) => machinePath(m.id)"
      :group-by="groupBy === 'none' ? null : groupOf"
      :caption="t('machines.table.caption')"
      :empty="t('machines.table.empty')"
      dense
    >
      <template #head-actions><span class="sr-only">{{ t('common.words.actions') }}</span></template>
      <template #cell-name="{ row }">
        <div class="min-w-0" :data-machine="row.id" @contextmenu="$emit('context-menu', row, $event)">
          <NuxtLink :to="machinePath(row.id)" class="font-medium text-foreground hover:underline rounded-sm focus-visible:outline-2 focus-visible:outline-ring">
            {{ row.name || row.customIdentifier }}
          </NuxtLink>
          <span v-if="row.displayName && row.displayName !== row.name" class="block text-xs text-muted-foreground truncate max-w-[28rem]">
            {{ String(row.displayName).replace(`${row.name} – `, '').replace(`${row.name} - `, '') }}
          </span>
        </div>
      </template>
      <template #cell-machineType="{ row }">{{ words(row.machineType) || '—' }}</template>
      <template #cell-status="{ row }"><StatusBadge plain :tone="stationStatus(row.status).tone" :label="stationStatus(row.status).label" /></template>
      <template #cell-state="{ row }"><MachineLiveValue :machine="row" field="state" /></template>
      <template #cell-oee="{ row }"><MachineLiveValue :machine="row" field="oee" /></template>
      <template #cell-partsPerHour="{ row }"><MachineLiveValue :machine="row" field="partsPerHour" /></template>
      <template #cell-tickets="{ row }"><MachineLiveValue :machine="row" field="tickets" /></template>
      <template #cell-controllers="{ row }">
        <span v-if="!row.controllers?.length" class="text-muted-foreground">—</span>
        <span class="whitespace-nowrap">
          <NuxtLink v-if="row.controllers?.[0]" :to="controllerPath(row.controllers[0].id)" class="font-mono text-xs hover:underline">{{ row.controllers[0].hostname || row.controllers[0].name }}</NuxtLink>
          <span v-if="row.controllers?.length > 1" class="text-xs text-muted-foreground" :title="row.controllers.slice(1).map((c: any) => c.hostname || c.name).join(', ')"> +{{ row.controllers.length - 1 }}</span>
        </span>
      </template>
      <template #cell-lastSample="{ row }"><MachineLiveValue :machine="row" field="lastSample" :now="now" /></template>
      <template #cell-actions="{ row }">
        <button
          type="button"
          class="p-1.5 rounded-md text-muted-foreground hover:text-foreground hover:bg-muted cursor-pointer focus-visible:outline-2 focus-visible:outline-ring"
          :aria-label="t('machines.table.quickViewOf', { name: row.name || row.customIdentifier })"
          :title="t('machines.table.quickView')"
          data-testid="machine-quick-view"
          @click="$emit('quick-view', row)"
        >
          <PanelRightOpen class="size-4" />
        </button>
      </template>
    </DataTable>
  </div>
</template>
