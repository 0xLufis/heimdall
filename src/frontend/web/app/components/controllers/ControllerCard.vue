<script setup lang="ts">
import { computed } from 'vue'
import { machinePath } from '~/utils/entityLinks'
import { canOpenCommandDialog } from '~/utils/agentCommandAccess'
import { agentStatusLabel, agentLifecycleSummary } from '~/utils/agentLifecycle'
import type { IndustrialController } from '~/types/domain'
import { Monitor, Activity, HardDrive, Cpu, Terminal, ChevronRight, MapPin, Lock, Eye } from 'lucide-vue-next'
import { Badge } from '~/components/ui/badge'
import RbacTooltip from '~/components/common/RbacTooltip.vue'
import AgentClockWarning from '~/components/controllers/AgentClockWarning.vue'
import { RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { useAppI18n } from '~/composables/useAppI18n'

/**
 * One controller of the fleet grid. A component of its own so that a telemetry report re-renders
 * this card only: the hub sends one per agent report and updates the controller in place, and with
 * the cards inlined in ControllerGrid's v-for each report re-rendered the whole grid.
 */
const props = defineProps<{
  pc: IndustrialController
  selected?: boolean
  canManageEndpoints?: boolean
  canExecuteRemote?: boolean
}>()

// i18n: every user-visible text goes through t()
// i18n-allow: CPU, RAM, MAC, DXF, GB
const { t } = useAppI18n()

// The command dialog queues configuration updates (endpoint configuration) and file checks (remote execution).
const canQueueCommand = computed(() => canOpenCommandDialog(props))

const emit = defineEmits<{
  (e: 'select', controller: IndustrialController): void
  (e: 'queue-command', controller: IndustrialController): void
  (e: 'link-dxf', controller: IndustrialController): void
  (e: 'locate-dxf', handle: string): void
  (e: 'quick-view', controller: IndustrialController): void
  (e: 'context-menu', controller: IndustrialController, event: MouseEvent): void
}>()
</script>

<template>
  <div
    role="button"
    tabindex="0"
    :aria-label="t('clients.gridCard.select', { name: pc.hostname || pc.name })"
    @click="emit('select', pc)"
    @keydown.enter.self="emit('select', pc)"
    @keydown.space.self.prevent="emit('select', pc)"
    @contextmenu="emit('context-menu', pc, $event)"
    class="bg-card border rounded-lg p-5 transition-colors duration-200 group flex flex-col justify-between cursor-pointer focus:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/50"
    :class="selected ? 'border-zinc-500 border-primary ring-1 ring-primary/60 bg-card' : 'border-border hover:border-primary/50 hover:bg-card/95'"
  >
    <div>
      <!-- Header -->
      <div class="flex items-start justify-between mb-4">
        <div class="flex items-center gap-3">
          <Monitor class="w-5 h-5 shrink-0 text-muted-foreground" />
          <div>
            <h4 class="text-sm font-semibold text-foreground group-hover:text-primary flex items-center gap-2 transition-colors">
              {{ pc.hostname || pc.name }}
              <span
                class="w-2 h-2 rounded-full"
                :class="pc.telemetry?.isOnline ? 'bg-emerald-500' : 'bg-muted-foreground/40'"
              ></span>
            </h4>
            <p class="text-xs font-mono text-muted-foreground">{{ pc.macAddress || t('clients.gridCard.noMac') }}</p>
            <AgentClockWarning compact :offset-seconds="pc.agentClockOffsetSeconds" class="mt-0.5" />
          </div>
        </div>

        <Badge
          variant="outline"
          class="text-xs font-medium px-2 py-0.5 rounded-md font-mono"
          :class="pc.telemetry?.isOnline ? 'border-emerald-500/30 text-emerald-700 dark:text-emerald-400 bg-emerald-500/10' : 'border-border text-muted-foreground bg-muted/50'"
          :title="agentLifecycleSummary(pc.agentLifecycle) || undefined"
        >
          {{ agentStatusLabel(pc) }}
        </Badge>
      </div>

      <!-- Telemetry Mini Gauges -->
      <div class="grid grid-cols-3 gap-2 p-2.5 bg-muted/40 rounded-lg border border-border mb-4">
        <div class="text-center">
          <div class="text-xs font-medium text-muted-foreground flex items-center justify-center gap-1">
            <Cpu class="w-3 h-3 text-muted-foreground" /> CPU
          </div>
          <div class="text-xs font-mono font-semibold text-foreground mt-0.5">
            {{ pc.telemetry?.cpuUsagePercent != null ? `${Math.round(pc.telemetry.cpuUsagePercent)}%` : '—' }}
          </div>
        </div>

        <div class="text-center border-x border-border">
          <div class="text-xs font-medium text-muted-foreground flex items-center justify-center gap-1">
            <Activity class="w-3 h-3 text-muted-foreground" /> RAM
          </div>
          <div class="text-xs font-mono font-semibold text-foreground mt-0.5">
            {{ pc.telemetry?.ramUsagePercent != null ? `${Math.round(pc.telemetry.ramUsagePercent)}%` : '—' }}
          </div>
        </div>

        <div class="text-center">
          <div class="text-xs font-medium text-muted-foreground flex items-center justify-center gap-1">
            <HardDrive class="w-3 h-3 text-muted-foreground" /> {{ t('clients.gridCard.free') }}
          </div>
          <div class="text-xs font-mono font-semibold text-foreground mt-0.5">
            {{ pc.freeDiskSpace?.totalFreeGB ? Math.round(pc.freeDiskSpace.totalFreeGB) + 'GB' : t('clients.gridCard.notAvailable') }}
          </div>
        </div>
      </div>

      <!-- Spatial CAD / DXF Mapping Tag -->
      <div class="mb-4 p-2.5 bg-muted/30 rounded-lg border border-border flex items-center justify-between gap-2">
        <div class="flex items-center gap-2 truncate">
          <MapPin class="size-3.5 text-muted-foreground shrink-0" />
          <div class="truncate">
            <span class="text-xs text-muted-foreground block">{{ t('clients.gridCard.cadTag') }}</span>
            <span v-if="pc.pinnedObjectHandle" class="text-xs font-mono font-medium text-foreground truncate block">
              {{ pc.pinnedObjectHandle }}
            </span>
            <span v-else class="text-xs font-mono text-muted-foreground/70 block">
              {{ t('clients.gridCard.unpinned') }}
            </span>
          </div>
        </div>

        <div class="flex items-center gap-1.5 shrink-0">
          <button
            v-if="pc.pinnedObjectHandle"
            type="button"
            @click.stop="emit('locate-dxf', pc.pinnedObjectHandle)"
            class="px-2.5 py-1 rounded-md bg-card hover:bg-zinc-700 hover:bg-accent border border-border text-xs font-medium text-foreground transition-colors cursor-pointer"
            :title="t('clients.gridCard.locateTitle')"
          >
            {{ t('clients.gridCard.viewMap') }}
          </button>

          <RbacTooltip :disabled="!canManageEndpoints" :tooltip="RBAC_TOOLTIPS.ENDPOINT_MANAGEMENT">
            <button
              type="button"
              :disabled="!canManageEndpoints"
              @click.stop="canManageEndpoints && emit('link-dxf', pc)"
              class="px-2.5 py-1 rounded-md bg-card hover:bg-accent border border-border text-xs font-medium text-foreground transition-colors disabled:opacity-50 disabled:pointer-events-none flex items-center gap-1 cursor-pointer"
            >
              <Lock v-if="!canManageEndpoints" class="w-3 h-3 text-amber-500" />
              <span>{{ pc.pinnedObjectHandle ? t('clients.gridCard.editDxf') : t('clients.gridCard.linkDxf') }}</span>
            </button>
          </RbacTooltip>
        </div>
      </div>

      <!-- Controlled Stations Tags -->
      <div class="space-y-1 mb-4">
        <span class="text-xs text-muted-foreground block">{{ t('clients.gridCard.controlledStations') }}</span>
        <div v-if="pc.controlledMachines && pc.controlledMachines.length > 0" class="flex flex-wrap gap-1">
          <NuxtLink
            v-for="st in pc.controlledMachines"
            :key="st.id"
            :to="machinePath(st.id)"
            class="px-2 py-0.5 bg-muted text-foreground border border-border rounded-md text-xs font-mono font-medium hover:border-primary/50 hover:text-primary transition-colors"
            :title="t('clients.gridCard.openStation', { station: st.customIdentifier || st.name })"
            @click.stop
          >
            {{ st.customIdentifier || st.name }}
          </NuxtLink>
        </div>
        <div v-else class="text-xs text-muted-foreground">{{ t('clients.gridCard.standalone') }}</div>
      </div>
    </div>

    <!-- Action Footer -->
    <div class="pt-3 border-t border-border flex items-center justify-between gap-2">
      <div class="flex items-center gap-2">
        <RbacTooltip :disabled="canQueueCommand" :tooltip="RBAC_TOOLTIPS.ENDPOINT_MANAGEMENT">
          <button
            type="button"
            :disabled="!canQueueCommand"
            data-testid="controller-card-queue-command"
            @click.stop="canQueueCommand && emit('queue-command', pc)"
            class="px-2.5 py-1.5 rounded-lg bg-card hover:bg-accent border border-border text-xs font-medium text-foreground transition-colors disabled:opacity-50 disabled:pointer-events-none flex items-center gap-1.5 cursor-pointer"
          >
            <Lock v-if="!canQueueCommand" class="w-3.5 h-3.5 text-amber-500" />
            <Terminal v-else class="w-3.5 h-3.5 text-muted-foreground" />
            <span>{{ t('clients.gridCard.queueCommand') }}</span>
          </button>
        </RbacTooltip>

        <RbacTooltip :disabled="!canExecuteRemote" :tooltip="RBAC_TOOLTIPS.REMOTE_EXECUTION">
          <button
            type="button"
            :disabled="!canExecuteRemote"
            @click.stop="canExecuteRemote && emit('quick-view', pc)"
            class="px-2.5 py-1.5 rounded-lg bg-card hover:bg-zinc-800 hover:bg-accent border border-border text-xs font-medium text-foreground transition-colors disabled:opacity-50 disabled:pointer-events-none flex items-center gap-1.5 cursor-pointer"
            :title="t('clients.gridCard.remoteTitle')"
          >
            <Eye class="w-3.5 h-3.5 text-muted-foreground" />
            <span>{{ t('clients.gridCard.remote') }}</span>
          </button>
        </RbacTooltip>
      </div>

      <button
        type="button"
        @click.stop="emit('select', pc)"
        class="px-3 py-1.5 rounded-lg bg-primary hover:bg-primary/90 text-primary-foreground text-xs font-semibold transition-colors flex items-center gap-1.5 group/btn cursor-pointer"
      >
        <span>{{ t('clients.gridCard.telemetry') }}</span>
        <ChevronRight class="w-3.5 h-3.5 transition-transform duration-150" />
      </button>
    </div>
  </div>
</template>
