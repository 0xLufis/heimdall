<script setup lang="ts">
import { Card, CardHeader, CardTitle, CardContent } from '~/components/ui/card'
import { Badge } from '~/components/ui/badge'
import { Button } from '~/components/ui/button'
import {
  Monitor,
  FolderTree,
  Archive,
  Wrench,
  Box,
  Activity,
  Layers,
  User,
  Ticket
} from 'lucide-vue-next'
import { useStationTelemetry, type StationTelemetryKpi } from '~/composables/useStationTelemetry'
import { useAppI18n } from '~/composables/useAppI18n'
import { operationalState } from '~/utils/stationStatus'
import { relativeTimeLabel } from '~/utils/dateFormat'

/**
 * One station of the machines grid. A component of its own so that a live KPI commit (every
 * 250 ms under load, a handful of stations each time) re-renders the cards of those stations only:
 * the KPI store is reactive per station, and with the cards inlined in MachineCardGrid's v-for
 * every commit re-rendered all of them.
 */
const props = defineProps<{
  m: any
  /** Shared clock (ms) of the grid for "x min ago". */
  now: number
}>()

const emit = defineEmits<{
  /** The card itself was activated (click / Enter / Space): open the station's detail view. */
  'open': [machine: any]
  'openTree': [stationId: string]
  'open3d': [machine: any]
  'openQuickView': [controller: any, machine: any]
  'openDecommission': [machine: any]
  'contextMenu': [machine: any, event: MouseEvent]
}>()

// i18n: every user-visible text goes through t()
// i18n-allow: BOM, OEE
const { t } = useAppI18n()

const { getStationKpi } = useStationTelemetry()

const getStatusBadge = (status: string) => {
  switch (status) {
    case 'active':
      return { label: t('machines.card.status.active'), class: 'border-emerald-500/30 text-emerald-600 dark:text-emerald-400 bg-emerald-500/10' }
    case 'maintenance':
      return { label: t('machines.card.status.maintenance'), class: 'border-amber-500/30 text-amber-600 dark:text-amber-400 bg-amber-500/10' }
    case 'inactive':
      return { label: t('machines.card.status.inactive'), class: 'border-border text-muted-foreground bg-muted/40' }
    case 'decommissioned':
    case 'dismantled':
      return { label: t('machines.card.status.decommissioned'), class: 'border-rose-500/30 text-rose-500 bg-rose-500/10' }
    default:
      return { label: status || t('machines.card.status.unknown'), class: 'border-border text-muted-foreground' }
  }
}

/** Dot colour of each reported PLC state; the words are `operationalState`'s. */
const LIVE_STATE_DOT: Record<string, string> = {
  RUNNING: 'bg-emerald-500',
  IDLE: 'bg-sky-500',
  WARNING: 'bg-amber-500',
  FAULTED: 'bg-rose-500',
  MAINTENANCE: 'bg-primary'
}

/** Live telemetry of a station, looked up by machine id, floor-plan handle, then identifier. */
const kpiFor = (m: any): StationTelemetryKpi | null =>
  (m?.id && getStationKpi(String(m.id))) ||
  (m?.pinnedObjectHandle && getStationKpi(m.pinnedObjectHandle)) ||
  (m?.customIdentifier && getStationKpi(m.customIdentifier)) ||
  null

const liveState = (kpi: StationTelemetryKpi | null) => {
  const dot = kpi ? LIVE_STATE_DOT[kpi.operationalStatus] : undefined
  return dot ? { label: operationalState(kpi!.operationalStatus).label, dot } : null
}

const lastSample = (kpi: StationTelemetryKpi | null) => {
  if (!kpi?.lastTelemetryAt || !Number.isFinite(Date.parse(kpi.lastTelemetryAt))) return null
  return relativeTimeLabel(kpi.lastTelemetryAt, props.now)
}

const lineLabel = (m: any) => m.lineGroupName || m.groupId || null

/** Keyboard activation of the card; keys pressed on inner controls are theirs. */
const onCardKey = (m: any, e: KeyboardEvent) => {
  if (e.target !== e.currentTarget) return
  e.preventDefault()
  emit('open', m)
}
</script>

<template>
  <Card
    role="button"
    tabindex="0"
    :aria-label="t('machines.card.open', { name: m.displayName || m.name })"
    class="border border-border bg-card hover:border-primary/50 transition-colors flex flex-col justify-between group cursor-pointer focus:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/50"
    @click="emit('open', m)"
    @keydown.enter="onCardKey(m, $event)"
    @keydown.space="onCardKey(m, $event)"
    @contextmenu="emit('contextMenu', m, $event)"
  >
    <CardHeader class="pb-2 pt-4 px-4">
      <div class="flex items-start justify-between gap-2">
        <div class="min-w-0">
          <div class="flex items-center gap-1.5 flex-wrap">
            <span class="text-2xs font-mono text-cyan-600 dark:text-cyan-400 font-semibold">
              {{ m.customIdentifier || m.id?.substring(0, 8) }}
            </span>
            <span v-if="lineLabel(m)" class="text-2xs font-mono text-muted-foreground inline-flex items-center gap-1">
              <Layers class="w-3 h-3" />{{ lineLabel(m) }}
            </span>
          </div>
          <CardTitle class="text-sm font-bold text-foreground mt-0.5 group-hover:text-primary transition-colors truncate">
            {{ m.displayName || m.name }}
          </CardTitle>
          <div class="text-2xs text-muted-foreground mt-0.5 truncate">
            {{ m.machineType || t('machines.card.typeNotSet') }}
            <span v-if="m.subMachines?.length"> · {{ t('machines.card.subMachines', { count: m.subMachines.length }) }}</span>
          </div>
        </div>

        <Badge variant="outline" :class="getStatusBadge(m.status).class" class="text-2xs px-1.5 py-0 font-mono shrink-0">
          {{ getStatusBadge(m.status).label }}
        </Badge>
      </div>
    </CardHeader>

    <CardContent class="pt-0 pb-4 px-4 space-y-3">
      <!-- Live telemetry summary (only what the station's PLC reported) -->
      <div class="grid grid-cols-3 gap-2 p-2.5 rounded-lg bg-muted/30 border border-border/60 text-center">
        <div>
          <div class="text-xs font-medium text-muted-foreground">{{ t('machines.card.state') }}</div>
          <div class="text-2xs font-semibold text-foreground mt-0.5 flex items-center justify-center gap-1">
            <template v-if="liveState(kpiFor(m))">
              <span class="size-2 rounded-full" :class="liveState(kpiFor(m))!.dot" />
              <span>{{ liveState(kpiFor(m))!.label }}</span>
            </template>
            <span v-else class="text-muted-foreground font-normal">{{ t('machines.card.noTelemetry') }}</span>
          </div>
        </div>
        <div class="border-x border-border/60">
          <div class="text-xs font-medium text-muted-foreground">OEE</div>
          <div class="text-2xs font-mono font-semibold text-foreground mt-0.5">
            {{ kpiFor(m)?.oee != null ? `${kpiFor(m)!.oee!.toFixed(0)} %` : '—' }}
          </div>
        </div>
        <div>
          <div class="text-xs font-medium text-muted-foreground">{{ t('machines.card.lastSample') }}</div>
          <div class="text-2xs font-mono font-semibold text-foreground mt-0.5">{{ lastSample(kpiFor(m)) || '—' }}</div>
        </div>
      </div>

      <!-- Open tickets -->
      <NuxtLink
        v-if="kpiFor(m)?.activeTicketCount"
        :to="{ path: '/dashboard/tickets', query: { stationId: m.id, handle: kpiFor(m)!.handle } }"
        class="flex items-center gap-1.5 text-2xs font-medium hover:underline"
        :class="kpiFor(m)!.hasSlaBreach || kpiFor(m)!.criticalTicketCount > 0 ? 'text-rose-600 dark:text-rose-400' : 'text-amber-600 dark:text-amber-400'"
        @click.stop
      >
        <Ticket class="w-3.5 h-3.5" />
        <span>
          {{ t('machines.card.openTickets', { count: kpiFor(m)!.activeTicketCount }) }}
          <template v-if="kpiFor(m)!.hasSlaBreach"> · {{ t('machines.card.slaBreached') }}</template>
          <template v-else-if="kpiFor(m)!.criticalTicketCount > 0"> · {{ t('machines.card.critical', { count: kpiFor(m)!.criticalTicketCount }) }}</template>
        </span>
      </NuxtLink>

      <!-- Controllers bound to this station (each opens its own diagnostics) -->
      <div v-if="m.controllers && m.controllers.length > 0" class="flex flex-wrap gap-1.5">
        <button
          v-for="c in m.controllers"
          :key="c.id || c.hostname"
          v-ctx="{ entityType: 'controller', entityId: c.id, entityName: c.hostname || c.name, machineId: m.id, machineName: m.name }"
          type="button"
          class="inline-flex items-center gap-1.5 px-2 py-1 rounded-md bg-muted/40 border border-border/60 text-2xs font-mono text-foreground hover:border-primary/50 hover:text-primary transition-colors cursor-pointer max-w-full"
          :title="t('machines.card.inspectController', { name: c.hostname || c.name })"
          @click.stop="emit('openQuickView', c, m)"
        >
          <Monitor class="w-3.5 h-3.5 text-muted-foreground shrink-0" />
          <span class="truncate">{{ c.hostname || c.name }}</span>
        </button>
      </div>
      <div v-else class="text-2xs text-muted-foreground/80 italic">
        {{ t('machines.card.noController') }}
      </div>

      <div v-if="m.spoc || m.owner || m.preferredTechnicianName" class="text-2xs text-muted-foreground flex items-center gap-1 truncate">
        <User class="w-3 h-3 shrink-0" />
        <span class="truncate">{{ m.spoc || m.preferredTechnicianName || m.owner }}</span>
      </div>

      <!-- Actions Footer -->
      <div class="flex items-center justify-between pt-1 border-t border-border/40 text-xs">
        <div class="flex items-center gap-0.5 flex-wrap">
          <Button
            variant="ghost"
            size="sm"
            class="h-7 px-2 text-2xs text-muted-foreground hover:text-foreground gap-1 cursor-pointer"
            :title="t('machines.card.bomTitle')"
            @click.stop="emit('openTree', m.id)"
          >
            <FolderTree class="w-3 h-3 text-cyan-500" />
            <span>BOM</span>
          </Button>

          <Button
            variant="ghost"
            size="sm"
            class="h-7 px-2 text-2xs text-muted-foreground hover:text-foreground gap-1 cursor-pointer"
            :title="t('machines.card.twinTitle')"
            @click.stop="emit('open3d', m)"
          >
            <Box class="w-3 h-3 text-cyan-500" />
            <span>3D</span>
          </Button>

          <NuxtLink
            :to="{ path: '/dashboard/telemetry', query: { station: m.id } }"
            class="inline-flex items-center h-7 px-2 rounded-md text-2xs text-muted-foreground hover:text-foreground hover:bg-accent gap-1"
            :title="t('machines.card.liveTitle')"
            @click.stop
          >
            <Activity class="w-3 h-3 text-emerald-500" />
            <span>{{ t('machines.card.live') }}</span>
          </NuxtLink>

          <NuxtLink
            :to="`/terminal/machine/${m.id}`"
            target="_blank"
            class="inline-flex items-center h-7 px-2 rounded-md text-2xs text-muted-foreground hover:text-foreground hover:bg-accent gap-1"
            :title="t('machines.card.kioskTitle')"
            @click.stop
          >
            <Wrench class="w-3 h-3 text-amber-500" />
            <span>{{ t('machines.card.kiosk') }}</span>
          </NuxtLink>
        </div>

        <Button
          v-if="m.status !== 'decommissioned' && m.status !== 'dismantled'"
          variant="ghost"
          size="sm"
          class="h-7 px-2 text-2xs text-muted-foreground hover:text-rose-500 cursor-pointer"
          :title="t('machines.card.decommission')"
          :aria-label="t('machines.card.decommission')"
          @click.stop="emit('openDecommission', m)"
        >
          <Archive class="w-3 h-3" />
        </Button>
      </div>
    </CardContent>
  </Card>
</template>
