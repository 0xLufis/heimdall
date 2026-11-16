<script setup lang="ts">
/**
 * Agent plugins: /dashboard/plugins.
 * The packages registered with the server (countersigned, ready to push to agents) with the OS
 * confinement each declares, the flow that registers a new one (inspect first, then countersign)
 * and the push of a plugin to chosen client PCs (`PluginPushDialog`: queued, then delivered;
 * "installed" only from the agent's own report).
 * What an agent actually applied is on the client PC's page (Software tab, Plugins).
 *
 * Data: `GET / POST / DELETE /api/v1/plugin` and `POST /api/v1/plugin/{id}/push/agent/{clientPcId}`
 * through the BFF proxy (PluginManagement policy: engineering roles and platform administrators,
 * not the plant director).
 */
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import { Plug, Plus, RefreshCw, Send, Trash2 } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import PageHeader from '~/components/common/PageHeader.vue'
import PageState from '~/components/common/PageState.vue'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import EmptyState from '~/components/common/EmptyState.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import PluginRegisterDialog from '~/components/plugins/PluginRegisterDialog.vue'
import PluginPushDialog from '~/components/plugins/PluginPushDialog.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { usePageAccess } from '~/composables/usePageAccess'
import { useRbacPermission, RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'
import { formatDateTime } from '~/utils/dateFormat'
import { confinementLevelInfo, effectiveConfinementLevel, type PluginManifest } from '~/utils/agentPlugins'
import type { TableSort } from '~/utils/dataTable'

definePageMeta({ layout: 'shadcn-dashboard' })

const { canManagePlugins } = useRbacPermission()
const plugins = ref<PluginManifest[]>([])
const loadError = ref<{ kind: 'forbidden' | 'error'; message: string } | null>(null)
const refreshing = ref(false)
const { showSkeleton, track } = useInitialLoad()

async function load() {
  try {
    const rows = await $fetch<PluginManifest[]>('/api/proxy/v1/Plugin')
    plugins.value = Array.isArray(rows) ? rows : []
    loadError.value = null
  } catch (caught) {
    const status = asFetchError(caught)?.statusCode
    loadError.value = status === 401 || status === 403
      ? { kind: 'forbidden', message: RBAC_TOOLTIPS.PLUGIN_MANAGEMENT }
      : { kind: 'error', message: fetchErrorMessage(caught, 'The plugins could not be loaded.') }
  }
}
async function refresh() {
  refreshing.value = true
  try { await load() } finally { refreshing.value = false }
}

// A role without plugin management (the plant director, technicians) gets a notice, not a 403.
const { denied } = usePageAccess(canManagePlugins, () => { void track(load()) })

const sort = ref<TableSort | null>({ key: 'name', dir: 'asc' })
const columns: DataTableColumn<PluginManifest>[] = [
  { key: 'name', label: 'Plugin', sortable: true, sortValue: p => p.name || p.pluginId, class: 'min-w-48' },
  { key: 'version', label: 'Version', sortable: true, class: 'whitespace-nowrap' },
  { key: 'confinement', label: 'Declared confinement', sortable: true, sortValue: p => effectiveConfinementLevel(p) },
  { key: 'kind', label: 'Kind', sortable: true, sortValue: p => p.kind || 'Command', hideBelow: 'md' },
  { key: 'runtime', label: 'Runtime', sortable: true, sortValue: p => p.runtimeType || '', hideBelow: 'lg' },
  { key: 'createdUtc', label: 'Registered', sortable: true, sortValue: p => (p.createdUtc ? Date.parse(p.createdUtc) : null), hideBelow: 'lg', class: 'whitespace-nowrap' },
  { key: 'actions', label: '', align: 'right' }
]
const levelOf = (p: PluginManifest) => confinementLevelInfo(effectiveConfinementLevel(p))

const registering = ref(false)
// The plugin being pushed stays set while the dialog closes, so its content does not vanish mid-animation.
const pushing = ref<PluginManifest | null>(null)
const pushOpen = ref(false)
function openPush(plugin: PluginManifest) {
  pushing.value = plugin
  pushOpen.value = true
}
const deleting = ref<PluginManifest | null>(null)
async function remove() {
  const target = deleting.value
  deleting.value = null
  if (!target) return
  try {
    await $fetch(`/api/proxy/v1/Plugin/${encodeURIComponent(target.pluginId)}`, { method: 'DELETE' })
    toast.success(`Plugin "${target.name || target.pluginId}" removed`)
    await load()
  } catch (caught) {
    toast.error(fetchErrorMessage(caught, 'The plugin could not be removed.'))
  }
}
const count = computed(() => plugins.value.length)
</script>

<template>
  <PageState
    v-if="denied"
    kind="forbidden"
    entity="page"
    :message="RBAC_TOOLTIPS.PLUGIN_MANAGEMENT"
    back-to="/dashboard"
    back-label="Back to the dashboard"
    data-testid="plugins-forbidden"
  />
  <div v-else class="space-y-6 pb-12" data-testid="plugins-page">
    <PageHeader title="Agent plugins" :icon="Plug" subtitle="Packages the server has countersigned for the agents, and the OS confinement each declares.">
      <template #actions>
        <Button size="sm" class="h-8 gap-1.5" data-testid="plugin-register-open" @click="registering = true"><Plus class="size-3.5" />Register plugin</Button>
        <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" aria-label="Refresh" @click="refresh">
          <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" /><span class="max-sm:hidden">Refresh</span>
        </Button>
      </template>
    </PageHeader>

    <SkeletonTable v-if="showSkeleton" />
    <PageState v-else-if="loadError" :kind="loadError.kind" entity="plugins" :message="loadError.message" back-to="/dashboard" back-label="Back to the dashboard" @retry="refresh" />
    <EmptyState
      v-else-if="!count"
      :icon="Plug"
      title="No plugin is registered."
      description="Sign a package with your user certificate (scripts/sign-plugin.sh), then register it here: you see what it declares before the server countersigns it."
    >
      <Button size="sm" class="h-8" @click="registering = true">Register plugin</Button>
    </EmptyState>
    <div v-else class="rounded-lg border border-border bg-card overflow-hidden" data-testid="plugins-table">
      <DataTable v-model:sort="sort" :columns="columns" :rows="plugins" row-key="pluginId" caption="Registered agent plugins">
        <template #head-actions><span class="sr-only">Actions</span></template>
        <template #cell-name="{ row }">
          <span class="font-medium text-foreground">{{ row.name || row.pluginId }}</span>
          <span class="block font-mono text-xs text-muted-foreground">{{ row.pluginId }}</span>
          <span v-if="row.description" class="block text-xs text-muted-foreground line-clamp-2">{{ row.description }}</span>
        </template>
        <template #cell-version="{ row }"><span class="tabular-nums">{{ row.version }}</span></template>
        <template #cell-confinement="{ row }">
          <StatusBadge plain :tone="levelOf(row).tone" :label="levelOf(row).label" :title="levelOf(row).meaning" />
          <span v-if="!row.confinement?.level" class="block text-xs text-muted-foreground">default</span>
        </template>
        <template #cell-kind="{ row }">{{ row.kind || 'Command' }}</template>
        <template #cell-runtime="{ row }">{{ row.runtimeType }}<span v-if="row.targetOs && row.targetOs !== 'Any'" class="text-muted-foreground"> · {{ row.targetOs }}</span></template>
        <template #cell-createdUtc="{ row }"><span class="text-muted-foreground tabular-nums">{{ row.createdUtc ? formatDateTime(row.createdUtc) : '—' }}</span></template>
        <template #cell-actions="{ row }">
          <div class="flex justify-end gap-1">
            <Button variant="outline" size="sm" class="h-8 gap-1.5 text-xs" :aria-label="`Push ${row.name || row.pluginId} to agents`" title="Queue the installation on chosen client PCs" data-testid="plugin-push-open" @click="openPush(row)"><Send class="size-3.5" /><span class="max-sm:sr-only">Push</span></Button>
            <Button variant="ghost" size="icon" class="size-8 text-muted-foreground hover:text-rose-700 dark:hover:text-rose-300" :aria-label="`Remove ${row.name || row.pluginId}`" title="Remove" @click="deleting = row"><Trash2 class="size-3.5" /></Button>
          </div>
        </template>
      </DataTable>
    </div>

    <p class="text-xs text-muted-foreground max-w-prose">
      The level here is what the plugin asks for. Push queues a signed install command for the client PCs you choose; whether an agent could apply the confinement (and what its host does not enforce) is shown on each client PC's page, under Software.
    </p>

    <PluginRegisterDialog v-model:open="registering" @registered="load" />
    <PluginPushDialog v-model:open="pushOpen" :plugin="pushing" />
    <ConfirmActionDialog
      :open="!!deleting"
      title="Remove plugin"
      :description="deleting ? `${deleting.name || deleting.pluginId} is removed from the server. Agents that already installed it keep it.` : ''"
      confirm-label="Remove"
      @update:open="!$event && (deleting = null)"
      @confirm="remove"
    />
  </div>
</template>
