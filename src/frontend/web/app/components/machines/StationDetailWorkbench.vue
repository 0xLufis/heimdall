<script setup lang="ts">
/**
 * Station quick view: a slide-out for triage without leaving a list. It shows the same panels as
 * the station's own page (`pages/dashboard/machines/[id].vue`) and always links to that page; it is
 * never the only way to reach anything.
 */
import { enumLabel } from '~/utils/enumLabels'
import { ref, watch, computed, useId } from 'vue'
import { X, FolderTree, Monitor, Activity, Wrench, Users, Box, ArrowUpRight } from 'lucide-vue-next'
import { useDialogFocusTrap } from '~/composables/useDialogFocusTrap'
import { useStationTopology } from '~/composables/useStationTopology'
import DynamicUiExtensions from '~/components/lua/DynamicUiExtensions.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import StationHardwareTree from '~/components/machines/station/StationHardwareTree.vue'
import StationTwinPanel from '~/components/machines/station/StationTwinPanel.vue'
import StationControllersPanel from '~/components/machines/station/StationControllersPanel.vue'
import StationTelemetrySummary from '~/components/machines/station/StationTelemetrySummary.vue'
import StationLifecyclePanel from '~/components/machines/station/StationLifecyclePanel.vue'
import StationDedicationsPanel from '~/components/machines/station/StationDedicationsPanel.vue'
import { machinePath } from '~/utils/entityLinks'
import { stationStatus } from '~/utils/stationStatus'
import { useAppI18n, type MessageKey } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

type WorkbenchTab = 'tree' | '3d-twin' | 'diagnostics' | 'lifecycle' | 'dedications'

const props = withDefaults(
  defineProps<{
    open?: boolean
    machine?: any | null
    initialTab?: WorkbenchTab
  }>(),
  {
    open: false,
    machine: null,
    initialTab: 'tree'
  }
)

const emit = defineEmits<{
  (e: 'update:open', val: boolean): void
  (e: 'refresh'): void
}>()

const activeTab = ref<WorkbenchTab>(props.initialTab || 'tree')

/** Identity of the shown station; loads key on it, not on the (often re-created) machine object. */
const stationKey = computed(() => props.open ? String(props.machine?.id || props.machine?.customIdentifier || '') : '')
const { tree, loading: treeLoading, applyModelUrl } = useStationTopology(stationKey, () => props.machine)

watch(stationKey, (key, previousKey) => {
  if (key && !previousKey && props.initialTab) activeTab.value = props.initialTab
}, { immediate: true })

watch(() => props.initialTab, (tab) => { if (tab) activeTab.value = tab })

const panelRef = ref<HTMLElement | null>(null)
const { onKeydown: onPanelKeydown } = useDialogFocusTrap(panelRef, () => props.open, () => emit('update:open', false))
// SSR-stable id for aria-labelledby.
const titleId = `station-workbench-title-${useId() ?? ''}`

const status = computed(() => stationStatus(props.machine?.status))
const pageLink = computed(() => (stationKey.value ? machinePath(stationKey.value) : null))

const TABS: Array<{ value: WorkbenchTab; label: MessageKey; icon: any }> = [
  { value: 'tree', label: 'machines.workbench.tabs.tree', icon: FolderTree },
  { value: '3d-twin', label: 'machines.workbench.tabs.twin', icon: Box },
  { value: 'diagnostics', label: 'machines.workbench.tabs.diagnostics', icon: Activity },
  { value: 'lifecycle', label: 'machines.workbench.tabs.lifecycle', icon: Wrench },
  { value: 'dedications', label: 'machines.workbench.tabs.dedications', icon: Users }
]
</script>

<template>
  <!-- Slide-out Drawer Container -->
  <div
    v-if="open"
    ref="panelRef"
    role="dialog"
    aria-modal="true"
    :aria-labelledby="titleId"
    tabindex="-1"
    class="fixed inset-y-0 right-0 z-50 focus:outline-hidden w-full sm:w-[560px] md:w-[640px] bg-card border-l border-border shadow-2xl flex flex-col text-card-foreground animate-in slide-in-from-right duration-200"
    @keydown="onPanelKeydown"
  >
    <div class="px-4 pt-4 border-b border-border shrink-0">
      <div class="flex items-start justify-between gap-3">
        <div class="min-w-0">
          <div class="flex flex-wrap items-center gap-2">
            <Monitor class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
            <h2 :id="titleId" class="text-base font-semibold tracking-tight text-foreground break-words">
              {{ machine?.displayName || machine?.name || t('machines.workbench.station') }}
            </h2>
            <StatusBadge :tone="status.tone" :label="status.label" />
          </div>
          <p class="text-xs text-muted-foreground mt-1">
            <span v-if="machine?.machineType">{{ enumLabel(machine.machineType) }}</span>
            <span v-if="machine?.machineType && (machine?.lineGroupName || machine?.groupId)"> · </span>
            <span v-if="machine?.lineGroupName || machine?.groupId">{{ machine.lineGroupName || machine.groupId }}</span>
          </p>
        </div>

        <div class="flex items-center gap-1 shrink-0">
          <NuxtLink
            v-if="pageLink"
            :to="pageLink"
            class="inline-flex items-center gap-1.5 h-8 px-3 rounded-md border border-border text-xs font-medium text-foreground hover:bg-muted focus-visible:outline-2 focus-visible:outline-ring"
            data-testid="workbench-open-page"
          >
            <span>{{ t('machines.workbench.openPage') }}</span>
            <ArrowUpRight class="size-3.5" aria-hidden="true" />
          </NuxtLink>
          <button
            type="button"
            @click="emit('update:open', false)"
            class="p-2 rounded-md text-muted-foreground hover:text-foreground hover:bg-muted transition-colors cursor-pointer"
            :title="t('machines.workbench.close')"
            :aria-label="t('machines.workbench.close')"
            data-autofocus
          >
            <X class="size-4" />
          </button>
        </div>
      </div>

      <!-- Dynamic Lua UI Extensions -->
      <div v-if="machine" class="mt-2">
        <DynamicUiExtensions zone="MachineDetails" :context="{ machine_id: machine.id || machine.customIdentifier }" :station="machine" />
      </div>

      <div class="flex items-end gap-1 mt-3 -mb-px overflow-x-auto" role="tablist" :aria-label="t('machines.workbench.sections')">
        <button
          v-for="tab in TABS"
          :key="tab.value"
          type="button"
          role="tab"
          :aria-selected="activeTab === tab.value"
          class="px-2.5 h-9 text-xs border-b-2 whitespace-nowrap transition-colors flex items-center gap-1.5 cursor-pointer"
          :class="activeTab === tab.value ? 'border-foreground text-foreground font-medium' : 'border-transparent text-muted-foreground hover:text-foreground'"
          @click="activeTab = tab.value"
        >
          <component :is="tab.icon" class="size-3.5" aria-hidden="true" />
          <span>{{ t(tab.label) }}</span>
        </button>
      </div>
    </div>

    <div class="flex-1 overflow-y-auto p-4 space-y-4">
      <StationHardwareTree v-if="activeTab === 'tree'" :machine="machine" :tree="tree" :loading="treeLoading" />

      <StationTwinPanel v-else-if="activeTab === '3d-twin'" :machine="machine" :tree="tree" height="420px" class="!grid-cols-1" @model-saved="applyModelUrl" />

      <template v-else-if="activeTab === 'diagnostics'">
        <StationTelemetrySummary :station-key="stationKey" />
        <StationControllersPanel :machine="machine" :tree="tree" />
      </template>

      <StationLifecyclePanel v-else-if="activeTab === 'lifecycle'" :machine="machine" @refresh="emit('refresh')" />

      <!-- Always mounted (hidden): it loads when first shown and switching tabs does not reload it. -->
      <StationDedicationsPanel
        v-show="activeTab === 'dedications'"
        :machine="machine"
        :active="activeTab === 'dedications'"
        @refresh="emit('refresh')"
      />
    </div>
  </div>
</template>
