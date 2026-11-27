<script setup lang="ts">
/**
 * The controller fleet as a table: one row per client PC with its state, addresses, the stations it
 * controls and its last reported load; every row links to the controller's own page. The default
 * view of /dashboard/clients.
 *
 * Props: controllers, canManageEndpoints, canExecuteRemote.
 * Emits: quick-view (remote view), queue-command, context-menu.
 */
import { computed, ref } from 'vue'
import { useIntervalFn } from '@vueuse/core'
import { Eye, Send } from 'lucide-vue-next'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import AgentClockWarning from '~/components/controllers/AgentClockWarning.vue'
import ClientPcOrganizationClaim from '~/components/controllers/ClientPcOrganizationClaim.vue'
import type { IndustrialController } from '~/types/domain'
import { controllerPath, machinePath } from '~/utils/entityLinks'
import { controllerOnline, controllerState } from '~/utils/stationStatus'
import { relativeTimeLabel } from '~/utils/dateFormat'
import type { TableSort } from '~/utils/dataTable'
import { useAppI18n } from '~/composables/useAppI18n'

withDefaults(defineProps<{
  controllers: IndustrialController[]
  canManageEndpoints?: boolean
  canExecuteRemote?: boolean
}>(), { canManageEndpoints: false, canExecuteRemote: false })

defineEmits<{
  'quick-view': [controller: IndustrialController]
  'queue-command': [controller: IndustrialController]
  'context-menu': [controller: IndustrialController, event: MouseEvent]
}>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const now = ref(Date.now())
useIntervalFn(() => { now.value = Date.now() }, 15_000)
const sort = ref<TableSort | null>({ key: 'hostname', dir: 'asc' })

const osFree = (c: IndustrialController) => {
  const d = c.freeDiskSpace as any
  const v = d?.osDriveFreeGB ?? d?.OsDriveFreeGB ?? d?.totalFreeGB ?? d?.TotalFreeGB
  return typeof v === 'number' ? v : null
}
const percent = (v: number | null | undefined) => (typeof v === 'number' && Number.isFinite(v) ? `${Math.round(v)} %` : '—')
const loadClass = (v: number | null | undefined, warn: number, bad: number) =>
  typeof v !== 'number' ? 'text-muted-foreground' : v > bad ? 'text-rose-700 dark:text-rose-300 font-medium' : v > warn ? 'text-amber-800 dark:text-amber-300 font-medium' : ''

/** The controller's state word in the current language (the tone comes from controllerState). */
const stateLabel = (lastOnline: string | null | undefined) =>
  !lastOnline ? t('clients.table.neverReported') : controllerOnline(lastOnline, now.value) ? t('clients.page.online') : t('clients.page.offline')

const columns = computed<DataTableColumn<IndustrialController>[]>(() => [
  { key: 'hostname', label: t('clients.table.hostname'), sortable: true, class: 'min-w-44' },
  { key: 'state', label: t('clients.table.state'), sortable: true, sortValue: c => (c.lastOnline ? Date.parse(c.lastOnline) : null) },
  { key: 'lastOnline', label: t('clients.table.lastSeen'), sortable: true, sortValue: c => (c.lastOnline ? Date.parse(c.lastOnline) : null), class: 'whitespace-nowrap' },
  { key: 'ipAddress', label: t('clients.table.ipAddress'), sortable: true, class: 'font-mono text-xs' },
  { key: 'macAddress', label: 'MAC', sortable: true, class: 'font-mono text-xs', hideBelow: '2xl' },
  { key: 'stations', label: t('clients.table.stations'), sortable: true, sortValue: c => c.controlledMachines?.length ?? 0 },
  { key: 'cpu', label: 'CPU', sortable: true, sortValue: c => c.telemetry?.cpuUsagePercent, align: 'right' },
  { key: 'ram', label: t('clients.table.memory'), sortable: true, sortValue: c => c.telemetry?.ramUsagePercent, align: 'right' },
  { key: 'disk', label: t('clients.table.osDiskFree'), sortable: true, sortValue: osFree, align: 'right', hideBelow: 'lg' },
  { key: 'actions', label: '', align: 'right', class: 'whitespace-nowrap' }
])
</script>

<template>
  <div class="rounded-lg border border-border bg-card overflow-hidden" data-testid="controller-table">
    <DataTable
      v-model:sort="sort"
      :columns="columns"
      :rows="controllers"
      :row-to="(c: IndustrialController) => controllerPath(c.id)"
      :caption="t('clients.table.caption')"
      :empty="t('clients.table.empty')"
      dense
    >
      <template #head-actions><span class="sr-only">{{ t('clients.table.actions') }}</span></template>
      <template #cell-hostname="{ row }">
        <span :data-controller="row.id" @contextmenu="$emit('context-menu', row, $event)">
          <NuxtLink :to="controllerPath(row.id)" class="font-mono text-[13px] font-medium text-foreground hover:underline rounded-sm focus-visible:outline-2 focus-visible:outline-ring">
            {{ row.hostname || row.name }}
          </NuxtLink>
          <ClientPcOrganizationClaim compact :controller="row" class="ml-1.5" />
        </span>
      </template>
      <template #cell-state="{ row }">
        <StatusBadge plain :tone="controllerState(row.lastOnline, now).tone" :label="stateLabel(row.lastOnline)" />
        <div class="whitespace-nowrap"><AgentClockWarning compact :offset-seconds="row.agentClockOffsetSeconds" /></div>
      </template>
      <template #cell-lastOnline="{ row }"><span class="text-muted-foreground">{{ relativeTimeLabel(row.lastOnline, now) }}</span></template>
      <template #cell-ipAddress="{ row }">{{ row.ipAddress || '—' }}</template>
      <template #cell-macAddress="{ row }">{{ row.macAddress || '—' }}</template>
      <template #cell-stations="{ row }">
        <span v-if="!row.controlledMachines?.length" class="text-muted-foreground">—</span>
        <template v-else>
          <template v-for="(m, i) in row.controlledMachines.slice(0, 3)" :key="m.id">
            <span v-if="i">, </span>
            <NuxtLink :to="machinePath(m.id)" class="hover:underline">{{ m.name || m.customIdentifier }}</NuxtLink>
          </template>
          <span v-if="row.controlledMachines.length > 3" class="text-muted-foreground"> +{{ row.controlledMachines.length - 3 }}</span>
        </template>
      </template>
      <template #cell-cpu="{ row }"><span class="tabular-nums" :class="loadClass(row.telemetry?.cpuUsagePercent, 65, 85)">{{ percent(row.telemetry?.cpuUsagePercent) }}</span></template>
      <template #cell-ram="{ row }"><span class="tabular-nums" :class="loadClass(row.telemetry?.ramUsagePercent, 75, 90)">{{ percent(row.telemetry?.ramUsagePercent) }}</span></template>
      <template #cell-disk="{ row }">
        <span class="tabular-nums" :class="osFree(row) === null ? 'text-muted-foreground' : osFree(row)! < 10 ? 'text-amber-800 dark:text-amber-300 font-medium' : ''">
          {{ osFree(row) === null ? '—' : `${osFree(row)!.toFixed(1)} GB` }}
        </span>
      </template>
      <template #cell-actions="{ row }">
        <span class="inline-flex items-center gap-0.5">
          <button
            type="button"
            class="p-1.5 rounded-md text-muted-foreground hover:text-foreground hover:bg-muted cursor-pointer disabled:opacity-40 disabled:cursor-not-allowed focus-visible:outline-2 focus-visible:outline-ring"
            :disabled="!canExecuteRemote"
            :aria-label="t('clients.table.remoteViewOf', { hostname: row.hostname })"
            :title="t('clients.table.remoteView')"
            @click="$emit('quick-view', row)"
          ><Eye class="size-4" /></button>
          <button
            type="button"
            class="p-1.5 rounded-md text-muted-foreground hover:text-foreground hover:bg-muted cursor-pointer disabled:opacity-40 disabled:cursor-not-allowed focus-visible:outline-2 focus-visible:outline-ring"
            :disabled="!canManageEndpoints"
            :aria-label="t('clients.table.sendCommandTo', { hostname: row.hostname })"
            :title="t('clients.table.sendCommand')"
            @click="$emit('queue-command', row)"
          ><Send class="size-4" /></button>
        </span>
      </template>
    </DataTable>
  </div>
</template>
