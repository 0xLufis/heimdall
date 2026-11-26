<script setup lang="ts">
/**
 * Hardware of one station: the controllers bound to it with what each reports about itself, and the
 * serialized parts installed in the station. Shared by the station page ("Hardware" tab) and the
 * station quick view.
 *
 * Props: machine (the machine record), tree (`useStationTopology`), loading.
 */
import { enumLabel } from '~/utils/enumLabels'
import { computed, ref, watch } from 'vue'
import { ChevronDown, ChevronRight, Search } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import PageSection from '~/components/common/PageSection.vue'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import EntityLink from '~/components/common/EntityLink.vue'
import EmptyState from '~/components/common/EmptyState.vue'
import { controllerComponents, stationParts, type StationTree } from '~/composables/useStationTopology'
import type { TableSort } from '~/utils/dataTable'

const props = defineProps<{
  machine?: any | null
  tree: StationTree | null
  loading?: boolean
}>()

const search = ref('')
const expanded = ref<Record<string, boolean>>({})
const sort = ref<TableSort | null>({ key: 'name', dir: 'asc' })

const q = computed(() => search.value.toLowerCase().trim())
const has = (value: unknown) => String(value ?? '').toLowerCase().includes(q.value)

const controllers = computed(() => {
  const list = props.tree?.controllers ?? []
  if (!q.value) return list
  return list.filter(c => has(c.hostname) || has(c.ipAddress) || controllerComponents(c).some(h => has(h.name) || has(h.displayName)))
})

const parts = computed(() => {
  const list = stationParts(props.tree)
  if (!q.value) return list
  return list.filter(p => has(p.name) || has(p.displayName) || has(p.serialNumber) || has(p.manufacturerName ?? p.manufacturer) || has(p.technology))
})

const partColumns: DataTableColumn[] = [
  { key: 'name', label: 'Part', sortable: true, sortValue: p => p.displayName || p.name, class: 'sm:max-w-80' },
  { key: 'serialNumber', label: 'Serial', sortable: true, class: 'font-mono text-xs whitespace-nowrap' },
  { key: 'technology', label: 'Technology', sortable: true, hideBelow: '2xl' },
  { key: 'manufacturer', label: 'Manufacturer', sortable: true, sortValue: p => p.manufacturerName ?? p.manufacturer, hideBelow: '2xl' },
  { key: 'storageLocation', label: 'Position', sortable: true, class: 'min-w-36' },
  { key: 'equipmentStatus', label: 'State', sortable: true, class: 'whitespace-nowrap' }
]

const statusWords = (value: unknown) => enumLabel(value, '')

/** Up to four reported facts of a controller component (its metadata), as "key value" pairs. */
const componentFacts = (component: any): string => {
  const meta = component?.metadata
  if (!meta || typeof meta !== 'object') return ''
  return Object.entries(meta)
    .filter(([, value]) => value !== null && value !== '' && typeof value !== 'object')
    .slice(0, 4)
    .map(([key, value]) => `${statusWords(key)} ${value}`)
    .join(' · ')
}

const setAll = (open: boolean) => {
  expanded.value = open ? Object.fromEntries((props.tree?.controllers ?? []).map(c => [c.id, true])) : {}
}
// A newly loaded station starts with its controllers open.
watch(() => props.tree?.stationId, () => setAll(true), { immediate: true })
</script>

<template>
  <div class="space-y-4" data-testid="station-hardware">
    <div class="flex flex-wrap items-center gap-2">
      <div class="relative flex-1 min-w-48 max-w-md">
        <Search class="size-3.5 text-muted-foreground absolute left-3 top-1/2 -translate-y-1/2" aria-hidden="true" />
        <Input v-model="search" type="search" aria-label="Filter hardware" placeholder="Filter controllers, parts or serial numbers" class="pl-9 h-8 text-sm bg-background" />
      </div>
      <Button variant="outline" size="sm" class="h-8 text-xs" @click="setAll(true)">Expand all</Button>
      <Button variant="outline" size="sm" class="h-8 text-xs" @click="setAll(false)">Collapse</Button>
    </div>

    <p v-if="loading && !tree" class="py-8 text-center text-sm text-muted-foreground" role="status">Loading the station's hardware…</p>

    <template v-else>
      <PageSection title="Controllers" :count="controllers.length" flush>
        <EmptyState v-if="controllers.length === 0" compact :title="q ? 'No controller matches the filter.' : 'No controller is bound to this station.'" />
        <ul v-else class="divide-y divide-border">
          <li v-for="ctrl in controllers" :key="ctrl.id" v-ctx:controller="ctrl">
            <div class="flex flex-wrap items-center gap-x-3 gap-y-1 px-3 py-2">
              <button
                type="button"
                class="p-1 -m-1 rounded-sm text-muted-foreground hover:text-foreground cursor-pointer focus-visible:outline-2 focus-visible:outline-ring"
                :aria-expanded="!!expanded[ctrl.id]"
                :aria-label="`${expanded[ctrl.id] ? 'Collapse' : 'Expand'} ${ctrl.hostname || ctrl.name}`"
                @click="expanded[ctrl.id] = !expanded[ctrl.id]"
              >
                <ChevronDown v-if="expanded[ctrl.id]" class="size-4" />
                <ChevronRight v-else class="size-4" />
              </button>
              <EntityLink kind="controller" :id="ctrl.id" :name="ctrl.hostname || ctrl.name" mono icon />
              <span v-if="ctrl.ipAddress" class="font-mono text-xs text-muted-foreground">{{ ctrl.ipAddress }}</span>
              <span v-if="ctrl.vlanId != null" class="text-xs text-muted-foreground">VLAN {{ ctrl.vlanId }}</span>
              <span class="ml-auto text-xs text-muted-foreground tabular-nums">{{ controllerComponents(ctrl).length }} components</span>
            </div>
            <ul v-if="expanded[ctrl.id] && controllerComponents(ctrl).length" class="ml-9 mr-3 mb-2 border-l border-border">
              <li
                v-for="hw in controllerComponents(ctrl)"
                :key="hw.id || hw.name"
                class="flex flex-wrap items-baseline gap-x-3 gap-y-0.5 pl-3 py-1 text-[13px]"
              >
                <span class="text-foreground">{{ hw.displayName || hw.name }}</span>
                <span v-if="hw.technology || hw.itemType" class="text-xs text-muted-foreground">{{ hw.technology || statusWords(hw.itemType) }}</span>
                <span v-if="hw.isSigned" class="text-xs text-emerald-700 dark:text-emerald-400">Signed</span>
                <span v-if="componentFacts(hw)" class="text-xs text-muted-foreground basis-full sm:basis-auto">{{ componentFacts(hw) }}</span>
              </li>
            </ul>
          </li>
        </ul>
      </PageSection>

      <PageSection title="Installed parts" :count="parts.length" description="Serialized components mounted in this station." flush>
        <DataTable
          v-model:sort="sort"
          :columns="partColumns"
          :rows="parts"
          :row-to="(p: any) => p.id ? `/dashboard/inventory/${p.id}` : null"
          caption="Installed parts"
          :empty="q ? 'No part matches the filter.' : 'No serialized part is registered in this station.'"
          dense
        >
          <template #cell-name="{ row }">
            <span v-ctx:inventory="row" class="block min-w-0">
              <EntityLink kind="inventory" :id="row.id" :label="row.displayName || row.name" plain class="font-medium" :title="row.displayName || row.name" />
              <span v-if="row.displayName && row.name && row.displayName !== row.name" class="block text-xs text-muted-foreground font-mono truncate">{{ row.name }}</span>
            </span>
          </template>
          <template #cell-manufacturer="{ row }">{{ row.manufacturerName ?? row.manufacturer ?? '—' }}</template>
          <template #cell-equipmentStatus="{ row }">{{ row.equipmentStatus ? statusWords(row.equipmentStatus) : '—' }}</template>
        </DataTable>
      </PageSection>
    </template>
  </div>
</template>
