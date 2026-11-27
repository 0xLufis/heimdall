<script setup lang="ts">
import { controllerPath, machinePath } from '~/utils/entityLinks'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { ref, computed, onMounted } from 'vue'
import { useRoute } from 'vue-router'
import { toast } from 'vue-sonner'
import { Card, CardHeader, CardTitle, CardContent } from '~/components/ui/card'
import { Badge } from '~/components/ui/badge'
import { Button } from '~/components/ui/button'
import {
  ChevronLeft,
  Package,
  Monitor,
  History,
  Tag,
  Box,
  ArrowUpCircle,
  Edit3,
  Send,
  AlertTriangle,
  Boxes,
  Factory
} from 'lucide-vue-next'
import RemoteQuickViewModal from '~/components/controllers/RemoteQuickViewModal.vue'
import EditPartModal from '~/components/inventory/EditPartModal.vue'
import UsePartModal from '~/components/inventory/UsePartModal.vue'
import PartAuditLogDrawer from '~/components/inventory/PartAuditLogDrawer.vue'
import AdjustStockDialog from '~/components/inventory/AdjustStockDialog.vue'
import InstallOnStationDialog from '~/components/inventory/InstallOnStationDialog.vue'
import { partStateBadge, partClassLabel } from '~/utils/stockLevel'
import { fetchErrorMessage } from '~/utils/fetchError'
import { useInventoryLive } from '~/composables/useInventoryLive'
import { usePartsInventory } from '~/composables/usePartsInventory'
import SkeletonPanes from '~/components/skeletons/SkeletonPanes.vue'
import RbacTooltip from '~/components/common/RbacTooltip.vue'
import ReadOnlyNotice from '~/components/common/ReadOnlyNotice.vue'
import { useRowWriteAccess } from '~/composables/useRowWriteAccess'
import { useRbacPermission, RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

definePageMeta({
  layout: 'shadcn-dashboard'
})

const route = useRoute()
const id = route.params.id as string
const loading = ref(true)
const component = ref<any>(null)
usePageBreadcrumb(() => component.value?.displayName || component.value?.name || '', { title: () => (component.value ? `${component.value.displayName || component.value.name} · ${t('nav.items.inventory')}` : t('nav.items.inventory')) })

// Remote view needs RemoteExecution, like on the controller and station pages.
const { canExecuteRemote } = useRbacPermission()

// Modals
const isRemoteModalOpen = ref(false)
const remoteTargetController = ref<any>(null)
const showEditModal = ref(false)
const showUseModal = ref(false)
const showAuditDrawer = ref(false)
const showAdjustDialog = ref(false)
const showInstallDialog = ref(false)

/** Bulk stock can be adjusted; a serialized part that is not installed, scrapped or decommissioned can be installed. */
// A shared part (no organisation) is read-only for organisation users: the backend answers 403 to its update, use,
// restock, serialize, lifecycle, stock adjustment and installation, so those actions are left out.
const { refusal } = useRowWriteAccess()
const readOnlyReason = computed(() => (component.value ? refusal(component.value, 'part') : null))

const canAdjustStock = computed(() => component.value?.trackingType === 'bulk')
const canInstall = computed(() => {
  const c = component.value
  if (!c || c.trackingType !== 'serialized') return false
  if (c.linkedMachineId || c.machineId) return false
  return !['scrap', 'obsolete'].includes(String(c.condition || '')) && c.operationalState !== 'broken'
})
const stateBadge = computed(() => partStateBadge(component.value))
const hasSpecs = computed(() => !!component.value?.data && Object.keys(component.value.data).length > 0)

const { formatCurrency, usePart, serializeOnUse, fetchAuditLogs, auditLogs } = usePartsInventory()

const openAudit = async () => {
  try {
    await fetchAuditLogs(id)
  } catch (err) {
    console.warn('[inventory/[id]] audit log unavailable:', err)
  }
  showAuditDrawer.value = true
}

const fetchData = async () => {
  loading.value = true
  try {
    const res = await $fetch<any>(`/api/inventory/parts/${id}`)
    component.value = res?.part ?? (res && (res.id || res.name) ? res : null)
  } catch (e) {
    console.error('Error fetching inventory item:', e)
    component.value = null
  } finally {
    loading.value = false
  }
}

/** Controller hosting this item (software / IPC components), when the record names one. */
const hostController = computed<any | null>(() => {
  const c = component.value
  if (!c) return null
  if (c.clientPc?.id) return c.clientPc
  return c.clientPcId ? { id: c.clientPcId, hostname: c.clientPcHostname || '' } : null
})

// The viewer resolves the remote endpoint through this controller's id; pass only what is known
// about it (no stand-in address, MAC or OS).
const openRemoteForPc = (pc: any) => {
  const lastOnline = pc.lastOnline || pc.lastSeen || null
  const reportedRecently = lastOnline ? Date.now() - new Date(lastOnline).getTime() < 5 * 60 * 1000 : false
  remoteTargetController.value = {
    id: pc.id,
    name: pc.name || pc.hostname,
    hostname: pc.hostname,
    ipAddress: pc.ipAddress || undefined,
    lastOnline,
    isOnline: pc.isOnline ?? reportedRecently,
    macAddress: pc.macAddress || '',
    osVersion: pc.osVersion || undefined
  }
  isRemoteModalOpen.value = true
}

/**
 * The edit sheet saved the part itself (and shows its own error, staying open, when that failed): the page only
 * reloads. It used to save a second time here, and a failure of that second request was reported after the sheet
 * had already closed as if saved.
 */
const handleSaveEdit = async () => {
  toast.success(t('inventory.item.updatedToast'))
  await fetchData()
}

/** Use part: the chosen station goes with the movement; the sheet closes only once the server took it. */
const handlePartUsed = async (data: any) => {
  try {
    if (data.isSerializeOnUse) {
      // One unit of the bulk stock becomes its own serialized part (installed on the station when one was chosen).
      await serializeOnUse(id, {
        machineId: data.machineId,
        machineName: data.machineName,
        serialNumber: data.serialNumber,
        justification: data.justification,
        costCenter: data.costCenter,
        wbsElement: data.wbsElement
      })
    } else {
      await usePart(id, data.costCenter, data.quantity, data.machineId)
    }
    showUseModal.value = false
    toast.success(t('inventory.item.dispatchedToast'))
    await fetchData()
  } catch (e) {
    console.error('Error dispatching part:', e)
    toast.error(fetchErrorMessage(e, t('inventory.inspector.dispatchFailed')))
  }
}

async function afterStockChange(message: string) {
  toast.success(message)
  await fetchData()
}

const { onInventoryUpdate } = useInventoryLive()
onInventoryUpdate(() => {
  fetchData()
})

onMounted(fetchData)
</script>

<template>
  <div class="space-y-6 pb-20 text-foreground">
    <!-- Breadcrumbs & Quick Action Bar -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-3">
      <NuxtLink to="/dashboard/inventory">
        <Button variant="ghost" size="sm" class="text-muted-foreground hover:text-foreground -ml-2 text-xs font-medium gap-1.5 cursor-pointer">
          <ChevronLeft class="h-4 w-4" />
          <span>{{ t('inventory.item.back') }}</span>
        </Button>
      </NuxtLink>

      <div class="flex items-center gap-2">
        <Button
          variant="outline"
          size="sm"
          @click="openAudit"
          class="h-8 text-xs gap-1.5 cursor-pointer"
        >
          <History class="h-3.5 w-3.5 text-cyan-400" />
          <span>{{ t('inventory.actions.auditHistory') }}</span>
        </Button>

        <Button
          v-if="!readOnlyReason"
          variant="outline"
          size="sm"
          :disabled="!component"
          data-testid="part-use"
          :title="canAdjustStock ? t('inventory.item.useTitleBulk') : t('inventory.item.useTitle')"
          @click="showUseModal = true"
          class="h-8 text-xs gap-1.5 text-emerald-400 border-emerald-500/40 hover:bg-emerald-500/10 cursor-pointer disabled:opacity-50"
        >
          <Send class="h-3.5 w-3.5" />
          <span>{{ t('inventory.item.use') }}</span>
        </Button>

        <Button
          v-if="canAdjustStock && !readOnlyReason"
          variant="outline"
          size="sm"
          @click="showAdjustDialog = true"
          class="h-8 text-xs gap-1.5 cursor-pointer"
          data-testid="part-adjust-stock"
        >
          <Boxes class="h-3.5 w-3.5" />
          <span>{{ t('inventory.item.adjust') }}</span>
        </Button>

        <Button
          v-if="canInstall && !readOnlyReason"
          variant="outline"
          size="sm"
          @click="showInstallDialog = true"
          class="h-8 text-xs gap-1.5 cursor-pointer"
          data-testid="part-install"
        >
          <Factory class="h-3.5 w-3.5" />
          <span>{{ t('inventory.item.install') }}</span>
        </Button>

        <Button
          v-if="!readOnlyReason"
          size="sm"
          :disabled="!component"
          data-testid="part-edit"
          @click="showEditModal = true"
          class="h-8 text-xs gap-1.5 bg-primary text-primary-foreground hover:bg-primary/90 font-semibold cursor-pointer disabled:opacity-50"
        >
          <Edit3 class="h-3.5 w-3.5" />
          <span>{{ t('inventory.item.edit') }}</span>
        </Button>
      </div>
    </div>

    <!-- Loading State -->
    <SkeletonPanes v-if="loading" layout="detail" />

    <!-- Asset Profile Content -->
    <template v-else-if="component">
      <ReadOnlyNotice v-if="readOnlyReason" :message="readOnlyReason" />

      <!-- Top Hero Section -->
      <div class="grid grid-cols-1 lg:grid-cols-3 gap-6">
        <!-- Main Asset Identity Card -->
        <Card class="lg:col-span-2 border-border bg-card">
          <CardHeader class="p-6 pb-3">
            <div class="flex items-start justify-between gap-4">
              <div class="flex items-center gap-3.5">
                <Package class="h-7 w-7 shrink-0 text-muted-foreground" />
                <div>
                  <div class="flex items-center gap-2 flex-wrap">
                    <span class="font-mono text-xs text-cyan-400 font-bold">
                      {{ component.customIdentifier || component.id }}
                    </span>
                    <Badge variant="outline" class="text-xs px-2 py-0.5 font-mono" data-testid="part-class">
                      {{ partClassLabel(component) }}
                    </Badge>
                    <Badge
                      v-if="stateBadge"
                      variant="outline"
                      class="text-xs px-2 py-0.5"
                      :class="stateBadge.tone === 'bad' ? 'border-rose-500/40 text-rose-700 dark:text-rose-300 bg-rose-500/10' : stateBadge.tone === 'warn' ? 'border-amber-500/40 text-amber-700 dark:text-amber-300 bg-amber-500/10' : ''"
                      data-testid="part-state"
                    >
                      {{ stateBadge.label }}
                    </Badge>
                  </div>
                  <h1 class="text-2xl font-semibold text-foreground tracking-tight mt-1">
                    {{ component.displayName || component.name }}
                  </h1>
                </div>
              </div>
            </div>
          </CardHeader>

          <CardContent class="p-6 pt-3">
            <div class="grid grid-cols-2 md:grid-cols-4 gap-4 pt-3 border-t border-border/50">
              <div class="space-y-1">
                <span class="text-2xs font-mono text-muted-foreground">{{ t('inventory.table.manufacturer') }}</span>
                <div class="text-xs font-bold text-foreground truncate" data-testid="part-manufacturer">
                  {{ (component.manufacturer?.name && component.manufacturer.name !== 'Unknown') ? component.manufacturer.name : t('inventory.item.notSet') }}
                </div>
              </div>

              <div class="space-y-1">
                <span class="text-2xs font-mono text-muted-foreground">{{ t('inventory.item.location') }}</span>
                <div class="text-xs font-bold text-foreground truncate">
                  {{ component.location || component.storageLocation || t('inventory.item.notSet') }}
                </div>
              </div>

              <div class="space-y-1">
                <span class="text-2xs font-mono text-muted-foreground">{{ t('inventory.item.stockQuantity') }}</span>
                <div class="text-xs font-bold font-mono text-emerald-400" data-testid="part-quantity">
                  {{ component.quantity ?? component.stockQuantity ?? '—' }} {{ t('inventory.item.units', { count: component.quantity ?? component.stockQuantity ?? 0 }) }}
                </div>
              </div>

              <div class="space-y-1">
                <span class="text-2xs font-mono text-muted-foreground">{{ t('inventory.item.condition') }}</span>
                <div class="flex items-center gap-1.5" data-testid="part-condition">
                  <span class="size-2 rounded-full" :class="stateBadge?.tone === 'bad' ? 'bg-rose-500' : stateBadge?.tone === 'warn' ? 'bg-amber-500' : 'bg-emerald-500'" />
                  <span class="text-xs font-semibold">{{ stateBadge?.label || t('inventory.item.notReported') }}</span>
                </div>
              </div>
            </div>
          </CardContent>
        </Card>

        <!-- Financials & Allocation Card -->
        <Card class="border-border bg-card">
          <CardHeader class="p-6 pb-3">
            <CardTitle class="text-xs font-bold text-muted-foreground">
              {{ t('inventory.item.valuation') }}
            </CardTitle>
          </CardHeader>
          <CardContent class="p-6 pt-0 space-y-4">
            <div class="flex justify-between items-baseline border-b border-border pb-3">
              <span class="text-xs text-muted-foreground">{{ t('inventory.item.unitValue') }}</span>
              <div class="text-xl font-semibold font-mono text-foreground">
                <template v-if="component.priceEur">€{{ formatCurrency(component.priceEur, 'EUR') }}</template>
                <span v-else class="text-sm text-muted-foreground">{{ t('inventory.item.notSet') }}</span>
              </div>
            </div>

            <div class="space-y-2 text-xs font-mono">
              <div class="flex justify-between">
                <span class="text-muted-foreground">{{ t('inventory.item.serial') }}</span>
                <span class="text-cyan-400 font-semibold">{{ component.serialNumber || t('inventory.item.unserialized') }}</span>
              </div>
              <div class="flex justify-between">
                <span class="text-muted-foreground">{{ t('inventory.item.supplier') }}</span>
                <span class="text-foreground">{{ component.supplier?.name && component.supplier.name !== 'Unknown' ? component.supplier.name : t('inventory.item.notSet') }}</span>
              </div>
            </div>
          </CardContent>
        </Card>
      </div>

      <!-- Extended Details & Hierarchy -->
      <div class="grid grid-cols-1 lg:grid-cols-3 gap-6">
        <!-- Extended Specs -->
        <Card class="lg:col-span-2 border-border bg-card">
          <CardHeader class="p-5 border-b border-border">
            <div class="flex items-center gap-2">
              <Tag class="w-4 h-4 text-cyan-400" />
              <CardTitle class="text-xs font-bold text-foreground">
                {{ t('inventory.item.specs') }}
              </CardTitle>
            </div>
          </CardHeader>
          <CardContent class="p-0">
            <div v-if="hasSpecs" class="divide-y divide-border">
              <div
                v-for="(val, key) in component.data"
                :key="key"
                class="p-3.5 px-5 flex items-center justify-between text-xs font-mono hover:bg-muted/30 transition-colors"
              >
                <span class="text-muted-foreground">{{ key }}</span>
                <code class="bg-muted px-2 py-0.5 rounded text-foreground font-semibold">{{ val }}</code>
              </div>
            </div>
            <div v-else class="p-6 text-center text-xs font-mono text-muted-foreground">
              {{ t('inventory.item.noSpecs') }}
            </div>
          </CardContent>
        </Card>

        <!-- Hierarchy & Linkage -->
        <Card class="border-border bg-card">
          <CardHeader class="p-5 border-b border-border">
            <div class="flex items-center gap-2">
              <Box class="w-4 h-4 text-primary" />
              <CardTitle class="text-xs font-bold text-foreground">
                {{ t('inventory.item.linkage') }}
              </CardTitle>
            </div>
          </CardHeader>
          <CardContent class="p-5 space-y-4">
            <div v-if="component.parent" class="space-y-1">
              <span class="text-2xs font-mono text-muted-foreground">{{ t('inventory.item.parent') }}</span>
              <NuxtLink
                :to="`/dashboard/inventory/${component.parent.id}`"
                class="flex items-center gap-2 p-2.5 rounded-lg bg-muted/40 border border-border hover:border-primary/50 text-xs font-mono text-foreground"
              >
                <ArrowUpCircle class="w-4 h-4 text-primary" />
                <span class="truncate">{{ component.parent.name }}</span>
              </NuxtLink>
            </div>

            <div class="space-y-1">
              <span class="text-2xs font-mono text-muted-foreground">{{ t('inventory.item.machine') }}</span>
              <NuxtLink
                v-if="component.machineId || component.linkedMachineId"
                :to="machinePath(component.machineId || component.linkedMachineId, 'hardware')"
                class="flex items-center gap-2 p-2.5 rounded-lg bg-muted/40 border border-border hover:border-primary/50 text-xs font-mono text-foreground"
                :title="t('inventory.item.machineTitle')"
              >
                <span class="truncate">{{ component.machineName || component.linkedMachineName || component.machineId || component.linkedMachineId }}</span>
              </NuxtLink>
              <div v-else class="p-2.5 rounded-lg bg-muted/20 border border-border text-xs font-mono text-muted-foreground">
                {{ t('inventory.item.notInstalled') }}
              </div>
            </div>

            <div v-if="hostController" class="space-y-1">
              <span class="text-2xs font-mono text-muted-foreground">{{ t('inventory.item.host') }}</span>
              <div class="flex items-center gap-2">
                <NuxtLink
                  :to="controllerPath(hostController.id)"
                  class="flex-1 min-w-0 flex items-center gap-2 p-2.5 rounded-lg bg-muted/40 border border-border hover:border-primary/50 text-xs font-mono text-foreground"
                >
                  <Monitor class="w-4 h-4 text-primary shrink-0" />
                  <span class="truncate">{{ hostController.hostname || hostController.name || hostController.id }}</span>
                </NuxtLink>
                <RbacTooltip :disabled="!canExecuteRemote" :tooltip="RBAC_TOOLTIPS.REMOTE_EXECUTION">
                  <button
                    type="button"
                    class="shrink-0 h-9 px-3 rounded-lg bg-primary text-primary-foreground text-xs font-semibold hover:bg-primary/90 cursor-pointer disabled:opacity-50 disabled:pointer-events-none"
                    :title="t('inventory.item.remoteTitle')"
                    :disabled="!canExecuteRemote"
                    data-testid="inventory-remote-view"
                    @click="openRemoteForPc(hostController)"
                  >
                    {{ t('inventory.item.remote') }}
                  </button>
                </RbacTooltip>
              </div>
            </div>
          </CardContent>
        </Card>
      </div>
    </template>

    <!-- Asset Not Found State -->
    <div v-else class="flex flex-col items-center justify-center py-20 px-4">
      <Card class="max-w-md w-full border-border bg-card text-center p-8">
        <AlertTriangle class="h-6 w-6 shrink-0 text-amber-500" />
        <h2 class="text-lg font-bold text-foreground">{{ t('inventory.item.notFound') }}</h2>
        <p class="text-xs text-muted-foreground mt-2 leading-relaxed">
          {{ t('inventory.item.notFoundText', { id }) }}
        </p>
        <div class="mt-6 flex justify-center">
          <NuxtLink to="/dashboard/inventory">
            <Button size="sm" class="gap-2 cursor-pointer">
              <ChevronLeft class="h-4 w-4" />
              <span>{{ t('inventory.item.back') }}</span>
            </Button>
          </NuxtLink>
        </div>
      </Card>
    </div>

    <!-- Drawers & Non-Blocking Panels -->
    <RemoteQuickViewModal
      v-if="isRemoteModalOpen"
      :controller="remoteTargetController"
      :open="isRemoteModalOpen"
      @update:open="isRemoteModalOpen = $event"
    />

    <EditPartModal
      v-if="showEditModal"
      :open="showEditModal"
      :part="component"
      @update:open="showEditModal = $event"
      @updated="handleSaveEdit"
    />

    <AdjustStockDialog
      :open="showAdjustDialog"
      :part="component"
      @update:open="showAdjustDialog = $event"
      @adjusted="afterStockChange(t('inventory.item.adjustedToast'))"
    />

    <InstallOnStationDialog
      :open="showInstallDialog"
      :part="component"
      @update:open="showInstallDialog = $event"
      @installed="afterStockChange(t('inventory.item.installedToast'))"
    />

    <UsePartModal
      v-if="showUseModal"
      :open="showUseModal"
      :part="component"
      @update:open="showUseModal = $event"
      @used="handlePartUsed"
    />

    <PartAuditLogDrawer
      v-if="showAuditDrawer"
      :open="showAuditDrawer"
      :part="component"
      :audit-logs="auditLogs"
      @update:open="showAuditDrawer = $event"
    />
  </div>
</template>
