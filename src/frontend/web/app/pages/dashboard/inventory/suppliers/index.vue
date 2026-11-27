<script setup lang="ts">
/**
 * Suppliers of the parts catalogue: /dashboard/inventory/suppliers. The organisation's suppliers and the shared ones,
 * searchable; each opens on its own page (`suppliers/[id].vue`, edit and delete there). New suppliers with
 * ComponentManagement.
 *
 * Data: `GET / POST /api/inventory/suppliers` (backend `/api/v1/parts-catalogue/suppliers`).
 */
import { apiV1 } from '~/utils/apiV1'
import { computed, onMounted, ref } from 'vue'
import { Plus, RefreshCw, Search, Truck } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import PageHeader from '~/components/common/PageHeader.vue'
import PageState from '~/components/common/PageState.vue'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import EmptyState from '~/components/common/EmptyState.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import SupplierFormDialog from '~/components/inventory/SupplierFormDialog.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { useAuthSession } from '~/composables/useAuthSession'
import { roleSatisfies } from '~/utils/roles'
import { fetchErrorMessage } from '~/utils/fetchError'
import { filterSuppliers, isSharedSupplier, type SupplierRow } from '~/utils/suppliers'
import type { TableSort } from '~/utils/dataTable'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

definePageMeta({ layout: 'shadcn-dashboard' })

const { userRole } = useAuthSession()
const canManageComponents = computed(() => roleSatisfies(userRole.value, 'ComponentManagement'))

const suppliers = ref<SupplierRow[]>([])
const loadError = ref('')
const refreshing = ref(false)
const { showSkeleton, track } = useInitialLoad()

async function load() {
  try {
    const rows = await apiV1<SupplierRow[]>('parts-catalogue/suppliers')
    suppliers.value = Array.isArray(rows) ? rows : []
    loadError.value = ''
  } catch (caught) {
    loadError.value = fetchErrorMessage(caught, t('inventory.suppliers.loadFailed'))
  }
}
async function refresh() {
  refreshing.value = true
  try { await load() } finally { refreshing.value = false }
}
onMounted(() => { void track(load()) })

const search = ref('')
const shown = computed(() => filterSuppliers(suppliers.value, search.value))
const sort = ref<TableSort | null>({ key: 'name', dir: 'asc' })
const columns = computed<DataTableColumn<SupplierRow>[]>(() => [
  { key: 'name', label: t('inventory.suppliers.colSupplier'), sortable: true, class: 'min-w-48' },
  { key: 'contact', label: t('inventory.suppliers.colContact'), sortable: true, sortValue: s => s.contactPerson || s.email || '' },
  { key: 'leadTimeDays', label: t('inventory.suppliers.colLeadTime'), sortable: true, sortValue: s => s.leadTimeDays ?? null, class: 'whitespace-nowrap', hideBelow: 'md' },
  { key: 'scope', label: t('inventory.suppliers.colOwner'), sortable: true, sortValue: s => (isSharedSupplier(s) ? 1 : 0), hideBelow: 'md' }
])
const supplierTo = (s: SupplierRow) => `/dashboard/inventory/suppliers/${encodeURIComponent(s.id)}`

const creating = ref(false)
</script>

<template>
  <div class="space-y-6 pb-12" data-testid="suppliers-page">
    <PageHeader :title="t('nav.items.suppliers')" :icon="Truck" :subtitle="t('inventory.suppliers.subtitle')" back-to="/dashboard/inventory" :back-label="t('nav.items.inventory')">
      <template #actions>
        <Button v-if="canManageComponents" size="sm" class="h-8 gap-1.5" data-testid="supplier-create" @click="creating = true"><Plus class="size-3.5" />{{ t('inventory.suppliers.new') }}</Button>
        <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" :aria-label="t('common.actions.refresh')" @click="refresh">
          <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" /><span class="max-sm:hidden">{{ t('common.actions.refresh') }}</span>
        </Button>
      </template>
    </PageHeader>

    <SkeletonTable v-if="showSkeleton" />
    <PageState v-else-if="loadError" kind="error" :entity="t('inventory.suppliers.entityList')" :message="loadError" back-to="/dashboard/inventory" :back-label="t('inventory.suppliers.backToInventory')" @retry="refresh" />
    <EmptyState
      v-else-if="!suppliers.length"
      :icon="Truck"
      :title="t('inventory.suppliers.emptyTitle')"
      :description="canManageComponents ? t('inventory.suppliers.emptyManage') : t('inventory.suppliers.emptyRead')"
    >
      <Button v-if="canManageComponents" size="sm" class="h-8" @click="creating = true">{{ t('inventory.suppliers.new') }}</Button>
    </EmptyState>
    <template v-else>
      <div class="relative max-w-sm">
        <Search class="absolute left-2.5 top-1/2 -translate-y-1/2 size-4 text-muted-foreground" aria-hidden="true" />
        <Input v-model="search" type="search" :placeholder="t('inventory.suppliers.searchPlaceholder')" class="h-9 pl-8 text-sm bg-background" :aria-label="t('inventory.suppliers.searchLabel')" data-testid="supplier-search" />
      </div>
      <div class="rounded-lg border border-border bg-card overflow-hidden" data-testid="suppliers-table">
        <DataTable v-model:sort="sort" :columns="columns" :rows="shown" :row-to="supplierTo" :caption="t('nav.items.suppliers')" :empty="t('inventory.suppliers.noMatch', { query: search.trim() })">
          <template #cell-name="{ row }">
            <span class="font-medium text-foreground">{{ row.name }}</span>
            <span v-if="row.website" class="block text-xs text-muted-foreground truncate max-w-64">{{ row.website }}</span>
          </template>
          <template #cell-contact="{ row }">
            <span>{{ row.contactPerson || '—' }}</span>
            <span v-if="row.email || row.phoneNumber" class="block text-xs text-muted-foreground">{{ [row.email, row.phoneNumber].filter(Boolean).join(' · ') }}</span>
          </template>
          <template #cell-leadTimeDays="{ row }"><span class="tabular-nums">{{ typeof row.leadTimeDays === 'number' ? t('inventory.suppliers.leadDaysShort', { count: row.leadTimeDays }) : '—' }}</span></template>
          <template #cell-scope="{ row }">
            <StatusBadge plain :tone="isSharedSupplier(row) ? 'info' : 'neutral'" :label="isSharedSupplier(row) ? t('inventory.suppliers.shared') : t('inventory.suppliers.own')" />
          </template>
        </DataTable>
      </div>
    </template>

    <SupplierFormDialog v-model:open="creating" @saved="load" />
  </div>
</template>
