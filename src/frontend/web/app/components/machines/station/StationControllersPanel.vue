<script setup lang="ts">
/**
 * Controllers (client PCs) bound to one station, each with its live state and the actions an
 * operator needs: its own page, remote view, copy the SSH command. Shared by the station page and
 * the station quick view.
 *
 * Props: machine, tree (`useStationTopology`); title (section heading).
 * Controllers come from the station tree (else the machine record) and are enriched with the fleet
 * store's live figures when the controller is known there. Nothing is invented: a station without
 * controllers shows an empty state and values never reported stay "—".
 */
import { computed, ref } from 'vue'
import { useIntervalFn } from '@vueuse/core'
import { Check, Copy, Monitor } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import RemoteQuickViewModal from '~/components/controllers/RemoteQuickViewModal.vue'
import RbacTooltip from '~/components/common/RbacTooltip.vue'
import PageSection from '~/components/common/PageSection.vue'
import EntityLink from '~/components/common/EntityLink.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import EmptyState from '~/components/common/EmptyState.vue'
import { useControllers } from '~/composables/useControllers'
import { useRbacPermission, RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import type { StationTree } from '~/composables/useStationTopology'
import type { IndustrialController } from '~/types/domain'
import { controllerOnline, controllerState } from '~/utils/stationStatus'
import { relativeTimeLabel } from '~/utils/dateFormat'
import { useAppI18n } from '~/composables/useAppI18n'

const props = withDefaults(defineProps<{
  machine?: any | null
  tree: StationTree | null
  title?: string
}>(), { machine: null, title: '' })

// i18n: every user-visible text goes through t()
// i18n-allow: IP, MAC, VLAN, CPU
const { t } = useAppI18n()

/** The controller's state in the current language (the tone comes from `controllerState`). */
const stateLabel = (lastOnline: string | null | undefined) =>
  !lastOnline ? t('machines.controllers.state.never') : controllerOnline(lastOnline, now.value) ? t('machines.controllers.state.online') : t('machines.controllers.state.offline')

// Fleet controller store (CPU / RAM / last seen). Read here; this panel does not start a poll.
const { controllers: fleet } = useControllers({ poll: false })
const { canExecuteRemote } = useRbacPermission()

// The 15 s clock keeps "x min ago" and the online state moving when a controller goes silent.
const now = ref(Date.now())
useIntervalFn(() => { now.value = Date.now() }, 15_000)

type Row = IndustrialController & { vlanId: number | null }

const rows = computed<Row[]>(() => {
  const source: any[] = props.tree?.controllers?.length ? props.tree.controllers : (props.machine?.controllers || [])
  return source.filter(Boolean).map((c: any) => {
    const known = fleet.value.find(f => f.id === c.id)
    return {
      ...(known || {}),
      id: c.id,
      name: c.name || c.hostname || known?.name || t('machines.controllers.fallbackName'),
      hostname: c.hostname || known?.hostname || c.name || '',
      macAddress: c.macAddress || known?.macAddress || '',
      ipAddress: c.ipAddress || known?.ipAddress,
      lastOnline: known?.lastOnline || c.lastOnline || c.lastSeen || null,
      vlanId: c.vlanId ?? null,
      telemetry: known?.telemetry
    } as Row
  })
})

const percent = (value: number | null | undefined) => (typeof value === 'number' && Number.isFinite(value) ? `${Math.round(value)} %` : '—')

// Remote view of one specific controller; the modal resolves that controller's own endpoint.
const remoteTarget = ref<IndustrialController | null>(null)
const remoteOpen = ref(false)
const openRemote = (controller: IndustrialController) => {
  remoteTarget.value = controller
  remoteOpen.value = true
}

const copiedId = ref<string | null>(null)
const copySsh = async (controller: IndustrialController) => {
  const target = controller.ipAddress || controller.hostname
  if (!target) return
  try {
    await navigator.clipboard.writeText(`ssh ${target}`)
    copiedId.value = controller.id
    setTimeout(() => { if (copiedId.value === controller.id) copiedId.value = null }, 2000)
  } catch {
    // Clipboard unavailable (insecure context): nothing to confirm.
  }
}
</script>

<template>
  <PageSection :title="title || t('machines.controllers.title')" :count="rows.length" flush data-testid="station-controllers">
    <EmptyState v-if="rows.length === 0" compact :icon="Monitor" :title="t('machines.controllers.empty')" />
    <ul v-else class="divide-y divide-border">
      <li
        v-for="ctrl in rows"
        :key="ctrl.id || ctrl.hostname"
        v-ctx:controller="ctrl"
        class="px-4 py-3 space-y-2"
      >
        <div class="flex flex-wrap items-center gap-x-3 gap-y-1">
          <EntityLink kind="controller" :id="ctrl.id" :name="ctrl.hostname || ctrl.name" mono class="font-medium" />
          <StatusBadge :tone="controllerState(ctrl.lastOnline, now).tone" :label="stateLabel(ctrl.lastOnline)" />
          <span class="text-xs text-muted-foreground">{{ t('machines.controllers.lastSeen', { time: relativeTimeLabel(ctrl.lastOnline, now) }) }}</span>
        </div>
        <dl class="flex flex-wrap gap-x-6 gap-y-1 text-[13px]">
          <div class="flex gap-1.5"><dt class="text-muted-foreground">IP</dt><dd class="font-mono">{{ ctrl.ipAddress || '—' }}</dd></div>
          <div class="flex gap-1.5"><dt class="text-muted-foreground">MAC</dt><dd class="font-mono">{{ ctrl.macAddress || '—' }}</dd></div>
          <div class="flex gap-1.5"><dt class="text-muted-foreground">VLAN</dt><dd class="tabular-nums">{{ ctrl.vlanId ?? '—' }}</dd></div>
          <div class="flex gap-1.5"><dt class="text-muted-foreground">CPU</dt><dd class="tabular-nums">{{ percent(ctrl.telemetry?.cpuUsagePercent) }}</dd></div>
          <div class="flex gap-1.5"><dt class="text-muted-foreground">{{ t('machines.controllers.memory') }}</dt><dd class="tabular-nums">{{ percent(ctrl.telemetry?.ramUsagePercent) }}</dd></div>
        </dl>
        <div class="flex flex-wrap items-center gap-2">
          <RbacTooltip :disabled="!canExecuteRemote" :tooltip="RBAC_TOOLTIPS.REMOTE_EXECUTION">
            <Button size="sm" variant="outline" :disabled="!canExecuteRemote || !ctrl.id" class="h-8 text-xs gap-1.5 cursor-pointer" @click="openRemote(ctrl)">
              <Monitor class="size-3.5" />
              <span>{{ t('machines.controllers.remoteView') }}</span>
            </Button>
          </RbacTooltip>
          <Button size="sm" variant="ghost" :disabled="!ctrl.ipAddress && !ctrl.hostname" class="h-8 text-xs gap-1.5 cursor-pointer" @click="copySsh(ctrl)">
            <Check v-if="copiedId === ctrl.id" class="size-3.5 text-emerald-600" />
            <Copy v-else class="size-3.5" />
            <span>{{ copiedId === ctrl.id ? t('machines.controllers.copied') : t('machines.controllers.copySsh') }}</span>
          </Button>
        </div>
      </li>
    </ul>

    <RemoteQuickViewModal v-model:open="remoteOpen" :controller="remoteTarget" />
  </PageSection>
</template>
