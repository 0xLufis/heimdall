<script setup lang="ts">
/**
 * Lua access requests: /dashboard/scripts/access-requests.
 *
 * "My requests": what the viewer filed, with its state; pending ones can be withdrawn, grants
 * revoked. "Awaiting approval": pending requests in the viewer's scope, the ones the viewer may
 * decide first; a request the viewer may not decide shows why (`cannotDecideReason`).
 *
 * Data: `GET /api/v1/lua/access-requests?view=mine` and `?view=all&status=Pending`; refreshed live
 * on the hub's `LuaAccessRequestChanged`.
 */
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { KeyRound, RefreshCw } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { SegmentedControl } from '~/components/ui/segmented-control'
import PageHeader from '~/components/common/PageHeader.vue'
import PageTabs from '~/components/common/PageTabs.vue'
import PageState from '~/components/common/PageState.vue'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import EmptyState from '~/components/common/EmptyState.vue'
import EntityLink from '~/components/common/EntityLink.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import LuaAccessDecisionDialog from '~/components/lua/LuaAccessDecisionDialog.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { useTabQuery } from '~/composables/useTabQuery'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { useLuaAccess, useLuaApprovalCount } from '~/composables/useLuaAccess'
import { useAuthSession } from '~/composables/useAuthSession'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'
import { formatDateTime } from '~/utils/dateFormat'
import { roleSatisfies } from '~/utils/roles'
import { expiryText, requestActions, requestState, rightLabel, type LuaAccessActionKind } from '~/utils/lua/access'
import type { LuaAccessRequest } from '~/types/lua'
import type { TableSort } from '~/utils/dataTable'

definePageMeta({ layout: 'shadcn-dashboard' })
// The trail takes this fixed segment's name from the URL ("Access Requests"), the same on the server
// and in the browser; only the document title is set here.
usePageBreadcrumb('', { title: 'Access requests · Lua Automation' })

const api = useLuaAccess()
const approvals = useLuaApprovalCount()
const { user, userRole } = useAuthSession()
const viewer = computed(() => ({
  userId: (user.value as { id?: string } | null)?.id ?? null,
  mayManage: roleSatisfies(userRole.value, 'SystemAdministration') || roleSatisfies(userRole.value, 'OrganizationManagement')
}))

const mine = ref<LuaAccessRequest[]>([])
const pending = ref<LuaAccessRequest[]>([])
const loadError = ref<{ kind: 'forbidden' | 'error'; message: string } | null>(null)
const refreshing = ref(false)
const { showSkeleton, track } = useInitialLoad()

async function load() {
  try {
    const [own, waiting] = await Promise.all([api.list('mine'), api.list('all', 'Pending')])
    mine.value = Array.isArray(own) ? own : []
    pending.value = Array.isArray(waiting) ? waiting : []
    loadError.value = null
  } catch (caught) {
    const status = asFetchError(caught)?.statusCode
    loadError.value = status === 401 || status === 403
      ? { kind: 'forbidden', message: '' }
      : { kind: 'error', message: fetchErrorMessage(caught, 'The access requests could not be loaded.') }
  }
}
async function refresh() {
  refreshing.value = true
  try { await Promise.all([load(), approvals.refresh()]) } finally { refreshing.value = false }
}

// ── Tabs ────────────────────────────────────────────────────────────────────
type TabKey = 'mine' | 'approvals'
const tab = useTabQuery<TabKey>(['mine', 'approvals'], 'mine')
const decidable = computed(() => pending.value.filter(r => r.canDecide === true))
const tabs = computed(() => [
  { value: 'mine' as const, label: 'My requests', count: mine.value.length || null },
  { value: 'approvals' as const, label: 'Awaiting my approval', count: decidable.value.length || null }
])

// "My requests": open ones (pending, grants in force) or everything.
const mineFilter = ref<'open' | 'all'>('open')
const isOpen = (r: LuaAccessRequest) => r.status === 'Pending' || (r.status === 'Approved' && r.inForce)
const mineShown = computed(() => (mineFilter.value === 'open' ? mine.value.filter(isOpen) : mine.value))
const MINE_FILTERS = [{ value: 'open', label: 'Open' }, { value: 'all', label: 'All' }] as const

const sortMine = ref<TableSort | null>({ key: 'requestedAt', dir: 'desc' })
const sortPending = ref<TableSort | null>({ key: 'requestedAt', dir: 'asc' })
const scriptTo = (r: LuaAccessRequest) => `/dashboard/scripts/${encodeURIComponent(r.scriptId)}`

const mineColumns: DataTableColumn<LuaAccessRequest>[] = [
  { key: 'scriptName', label: 'Script', sortable: true, class: 'min-w-48' },
  { key: 'right', label: 'Right', sortable: true, sortValue: r => rightLabel(r.right) },
  { key: 'state', label: 'State', sortable: true, sortValue: r => requestState(r).label },
  { key: 'decidedBy', label: 'Decided by', sortable: true, sortValue: r => r.decidedByName || '', hideBelow: 'lg' },
  { key: 'requestedAt', label: 'Requested', sortable: true, sortValue: r => Date.parse(r.requestedAt), hideBelow: 'md', class: 'whitespace-nowrap' },
  { key: 'actions', label: '', align: 'right', class: 'whitespace-nowrap' }
]
const pendingColumns: DataTableColumn<LuaAccessRequest>[] = [
  { key: 'scriptName', label: 'Script', sortable: true, class: 'min-w-48' },
  { key: 'right', label: 'Right', sortable: true, sortValue: r => rightLabel(r.right) },
  { key: 'requestedBy', label: 'Requested by', sortable: true, sortValue: r => r.requestedByName || '' },
  { key: 'requestedAt', label: 'Requested', sortable: true, sortValue: r => Date.parse(r.requestedAt), hideBelow: 'md', class: 'whitespace-nowrap' },
  { key: 'actions', label: '', align: 'right', class: 'whitespace-nowrap' }
]
const YOURS = 'Yours to decide'
const OTHERS = 'Pending, not yours to decide'
const pendingGroup = (r: LuaAccessRequest) => (r.canDecide === true ? YOURS : OTHERS)
const groupOrder = (a: string, b: string) => (a === b ? 0 : a === YOURS ? -1 : 1)

// ── Actions ─────────────────────────────────────────────────────────────────
const deciding = ref<{ request: LuaAccessRequest; action: LuaAccessActionKind } | null>(null)
function applied() {
  void refresh()
}

let unsubscribe: (() => void) | null = null
onMounted(() => {
  void track(load())
  approvals.ensureLoaded()
  unsubscribe = api.onChanged(() => { void load() })
})
onBeforeUnmount(() => unsubscribe?.())
</script>

<template>
  <div class="pb-12 space-y-6" data-testid="lua-access-requests-page">
    <PageHeader title="Access requests" :icon="KeyRound" back-to="/dashboard/scripts" back-label="Lua Automation">
      <template #meta>
        <span>A script runs as its last editor. When it needs a right that user lacks, its owner asks here; a manager of the script's organisation or a platform administrator decides.</span>
      </template>
      <template #actions>
        <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" aria-label="Refresh" @click="refresh">
          <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" /><span class="max-sm:hidden">Refresh</span>
        </Button>
      </template>
      <template #tabs><PageTabs v-model="tab" :tabs="tabs" aria-label="Access requests" id-prefix="lua-access" /></template>
    </PageHeader>

    <SkeletonTable v-if="showSkeleton" />
    <PageState v-else-if="loadError" :kind="loadError.kind" entity="access requests" :message="loadError.message" back-to="/dashboard/scripts" back-label="Lua Automation" @retry="refresh" />

    <!-- My requests -->
    <section v-else-if="tab === 'mine'" id="lua-access-panel-mine" role="tabpanel" aria-labelledby="lua-access-tab-mine" class="space-y-3">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <SegmentedControl v-model="mineFilter" :options="MINE_FILTERS" aria-label="Which requests" size="sm" data-testid="mine-filter" />
        <span class="text-xs text-muted-foreground tabular-nums">{{ mineShown.length }} of {{ mine.length }}</span>
      </div>
      <EmptyState
        v-if="!mine.length"
        :icon="KeyRound"
        title="You have not requested access for any script."
        description="Open a script's page and use “Request access” when a run reports a refused write."
      >
        <Button as-child size="sm" variant="outline" class="h-8"><NuxtLink to="/dashboard/scripts">Lua Automation</NuxtLink></Button>
      </EmptyState>
      <div v-else class="rounded-lg border border-border bg-card overflow-hidden" data-testid="mine-table">
        <DataTable v-model:sort="sortMine" :columns="mineColumns" :rows="mineShown" :row-to="scriptTo" caption="My access requests" empty="No open request. Switch to All to see the closed ones.">
          <template #head-actions><span class="sr-only">Actions</span></template>
          <template #cell-scriptName="{ row }">
            <NuxtLink :to="scriptTo(row)" class="font-medium text-foreground hover:underline rounded-sm focus-visible:outline-2 focus-visible:outline-ring">{{ row.scriptName }}</NuxtLink>
            <span class="block text-xs text-muted-foreground line-clamp-2 [overflow-wrap:anywhere]" :title="row.reason">{{ row.reason }}</span>
          </template>
          <template #cell-right="{ row }">
            <span>{{ rightLabel(row.right) }}</span>
            <span class="block font-mono text-xs text-muted-foreground">{{ row.right }}</span>
          </template>
          <template #cell-state="{ row }">
            <StatusBadge plain :tone="requestState(row).tone" :label="requestState(row).label" />
            <span v-if="row.status === 'Approved'" class="block text-xs text-muted-foreground tabular-nums">{{ expiryText(row, formatDateTime) }}</span>
          </template>
          <template #cell-decidedBy="{ row }">
            <EntityLink v-if="row.decidedByUserId" kind="user" :id="row.decidedByUserId" :label="row.decidedByName || row.decidedByUserId" plain />
            <span v-else class="text-muted-foreground">—</span>
            <span v-if="row.decisionNote" class="block text-xs text-muted-foreground line-clamp-2 [overflow-wrap:anywhere]" :title="row.decisionNote">{{ row.decisionNote }}</span>
          </template>
          <template #cell-requestedAt="{ row }"><span class="text-muted-foreground tabular-nums">{{ formatDateTime(row.requestedAt) }}</span></template>
          <template #cell-actions="{ row }">
            <span class="inline-flex flex-wrap justify-end gap-1.5">
              <Button
                v-for="a in requestActions(row, viewer).filter(x => x.action === 'cancel' || x.action === 'revoke')"
                :key="a.action"
                size="sm" variant="outline" class="h-7 px-2.5 text-xs"
                :disabled="a.disabled" :title="a.reason" :data-action="a.action"
                @click.stop="deciding = { request: row, action: a.action }"
              >{{ a.label }}</Button>
            </span>
          </template>
        </DataTable>
      </div>
    </section>

    <!-- Awaiting my approval -->
    <section v-else id="lua-access-panel-approvals" role="tabpanel" aria-labelledby="lua-access-tab-approvals" class="space-y-3">
      <EmptyState
        v-if="!pending.length"
        :icon="KeyRound"
        title="Nothing is waiting for a decision."
        description="Requests for scripts of your organisation appear here when their owners file them."
      />
      <div v-else class="rounded-lg border border-border bg-card overflow-hidden" data-testid="approvals-table">
        <DataTable
          v-model:sort="sortPending"
          :columns="pendingColumns"
          :rows="pending"
          :row-to="scriptTo"
          :group-by="pendingGroup"
          :group-order="groupOrder"
          caption="Pending access requests"
        >
          <template #head-actions><span class="sr-only">Actions</span></template>
          <template #cell-scriptName="{ row }">
            <NuxtLink :to="scriptTo(row)" class="font-medium text-foreground hover:underline rounded-sm focus-visible:outline-2 focus-visible:outline-ring">{{ row.scriptName }}</NuxtLink>
            <span class="block text-xs text-muted-foreground line-clamp-3 [overflow-wrap:anywhere]" :title="row.reason">{{ row.reason }}</span>
            <span v-if="row.canDecide !== true" class="block text-xs text-foreground mt-0.5" data-testid="cannot-decide-reason">{{ row.cannotDecideReason || 'You may not decide this request.' }}</span>
          </template>
          <template #cell-right="{ row }">
            <span>{{ rightLabel(row.right) }}</span>
            <span class="block font-mono text-xs text-muted-foreground">{{ row.right }}</span>
          </template>
          <template #cell-requestedBy="{ row }">
            <EntityLink kind="user" :id="row.requestedByUserId" :label="row.requestedByName || row.requestedByUserId" plain />
          </template>
          <template #cell-requestedAt="{ row }"><span class="text-muted-foreground tabular-nums">{{ formatDateTime(row.requestedAt) }}</span></template>
          <template #cell-actions="{ row }">
            <span class="inline-flex flex-wrap justify-end gap-1.5">
              <Button
                v-for="a in requestActions(row, viewer)"
                :key="a.action"
                size="sm" :variant="a.action === 'approve' ? 'default' : 'outline'" class="h-7 px-2.5 text-xs"
                :disabled="a.disabled" :title="a.reason" :data-action="a.action"
                @click.stop="deciding = { request: row, action: a.action }"
              >{{ a.label }}</Button>
            </span>
          </template>
        </DataTable>
      </div>
    </section>

    <LuaAccessDecisionDialog
      :open="!!deciding"
      :request="deciding?.request ?? null"
      :action="deciding?.action ?? 'approve'"
      @update:open="!$event && (deciding = null)"
      @done="applied"
    />
  </div>
</template>
