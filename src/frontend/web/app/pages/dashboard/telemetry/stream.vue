<script setup lang="ts">
import { ref, computed, onMounted, defineAsyncComponent } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import {
  Activity,
  Cpu,
  HardDrive,
  Gauge,
  Radio,
  Zap,
  RefreshCw,
  SlidersHorizontal,
  Terminal,
  Search,
  Wifi,
} from 'lucide-vue-next'
import { Button } from '@/components/ui/button'
import { Badge } from '@/components/ui/badge'
import { Card, CardHeader, CardTitle, CardDescription, CardContent } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import RbacButton from '@/components/common/RbacButton.vue'
import ControllerCommandModal from '~/components/controllers/ControllerCommandModal.vue'
import { useControllers } from '~/composables/useControllers'
import { useFeatureFlags } from '~/composables/useFeatureFlags'
import { useStationTelemetry } from '~/composables/useStationTelemetry'
import type { IndustrialController } from '~/types/domain'
import SkeletonStatTiles from '~/components/skeletons/SkeletonStatTiles.vue'
import SkeletonPanes from '~/components/skeletons/SkeletonPanes.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'

definePageMeta({
  layout: 'shadcn-dashboard'
})

const { controllers, isLoading, fetchControllers } = useControllers()
const { enableDebugFeatures } = useFeatureFlags()
// Diagnostic snapshot capture, payload view, history and export are debug features: dev builds only
// (`__HEIMDALL_DEV__`), shown there with HEIMDALL_ENABLE_DEBUG. A production build drops the panel and its chunk.
const DiagnosticSnapshotPanel = __HEIMDALL_DEV__
  ? defineAsyncComponent(() => import('~/components/debug/DiagnosticSnapshotPanel.vue'))
  : null
const router = useRouter()
const route = useRoute()
const { getStationKpi, getStationOscillation, isLiveStreamSubscribed, fetchStationKpis } = useStationTelemetry()

const searchQuery = ref('')
const selectedControllerId = ref<string>('')
const filterOnlineOnly = ref(false)
const commandModalOpen = ref(false)

const resetTelemetryView = () => {
  searchQuery.value = ''
  filterOnlineOnly.value = false
  const firstController = controllers.value[0]
  if (firstController) {
    selectedControllerId.value = firstController.id
  }
  router.push('/dashboard/telemetry')
  fetchControllers(false)
}

const filteredControllers = computed(() => {
  let list = controllers.value
  if (filterOnlineOnly.value) {
    list = list.filter(c => c.telemetry?.isOnline ?? false)
  }
  if (!searchQuery.value) return list
  const q = searchQuery.value.toLowerCase()
  return list.filter(c =>
    (c.hostname || '').toLowerCase().includes(q) ||
    (c.name || '').toLowerCase().includes(q) ||
    (c.macAddress || '').toLowerCase().includes(q)
  )
})

const activeController = computed<IndustrialController | null>(() => {
  if (selectedControllerId.value) {
    const found = controllers.value.find(c => c.id === selectedControllerId.value)
    if (found) return found
  }
  return controllers.value[0] || null
})

/**
 * Live process values of the stations this controller runs, as reported by their PLCs.
 * Rows exist only for quantities that were actually reported.
 */
const stationSignals = computed(() => {
  const rows: Array<{ key: string; station: string; stationId: string; name: string; value: string; unit: string; at: string | null }> = []
  for (const m of activeController.value?.controlledMachines || []) {
    const kpi = getStationKpi(m.id)
    const osc = getStationOscillation(m.id)
    const station = m.customIdentifier || m.name
    const at = osc ? new Date(osc.timestamp).toISOString() : (kpi?.lastTelemetryAt ?? null)
    const add = (name: string, value: number | null | undefined, unit: string, digits: number) => {
      if (typeof value !== 'number' || !Number.isFinite(value)) return
      rows.push({ key: `${m.id}:${name}`, station, stationId: m.id, name, value: value.toFixed(digits), unit, at })
    }
    add('Vibration RMS', osc?.vibrationMmS ?? kpi?.vibrationMmS, 'mm/s', 2)
    add('Spindle speed', osc?.spindleRpm ?? kpi?.spindleRpm, 'RPM', 0)
    add('Cycle time', osc?.cycleTimeMs ?? kpi?.cycleTimeMs, 'ms', 0)
    add('Active power', osc?.powerKw ?? kpi?.powerKw, 'kW', 2)
    add('Temperature', osc?.temperatureC ?? kpi?.temperatureC, '°C', 1)
    add('OEE', kpi?.oee, '%', 1)
    add('Throughput', kpi?.partsPerHour, 'parts/h', 0)
  }
  return rows
})

const fleetStats = computed(() => {
  const total = controllers.value.length
  const online = controllers.value.filter(c => c.telemetry?.isOnline).length
  const avgCpu = total > 0
    ? Math.round(controllers.value.reduce((acc, c) => acc + (c.telemetry?.cpuUsagePercent ?? 0), 0) / total)
    : 0
  const avgRam = total > 0
    ? Math.round(controllers.value.reduce((acc, c) => acc + (c.telemetry?.ramUsagePercent ?? 0), 0) / total)
    : 0

  return { total, online, offline: total - online, avgCpu, avgRam }
})

// KPI strip and gauge panes show skeletons in the server render and until the first controller load
// settles (none when the fleet is cached); Refresh keeps the view with a spinning icon.
const { showSkeleton, track: trackInitialLoad } = useInitialLoad(() => controllers.value.length > 0)

onMounted(async () => {
  fetchStationKpis()
  await trackInitialLoad(fetchControllers())
  const requested = typeof route.query.controllerId === 'string' ? route.query.controllerId : ''
  if (requested && controllers.value.some(c => c.id === requested)) {
    selectedControllerId.value = requested
  } else if (!selectedControllerId.value) {
    const firstController = controllers.value[0]
    if (firstController) selectedControllerId.value = firstController.id
  }
})

</script>

<template>
  <div class="space-y-6">
    <!-- Header Section -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 pb-2 border-b border-border">
      <div
        role="button"
        tabindex="0"
        @click="resetTelemetryView"
        @keydown.enter="resetTelemetryView"
        class="flex items-center gap-3 cursor-pointer select-none group p-1 -m-1 rounded-xl transition-all hover:bg-muted/60"
        title="Click to reset filters and refresh telemetry stream"
      >
        <div class="p-2.5 rounded-xl bg-indigo-500/10 border border-indigo-500/20 text-indigo-600 dark:text-indigo-400 group-hover:scale-105 group-hover:bg-indigo-500/20 transition-all">
          <Activity class="size-6" />
        </div>
        <div>
          <div class="flex items-center gap-2">
            <h1 class="text-2xl font-bold tracking-tight text-foreground transition-colors">
              Live Industrial Telemetry Stream
            </h1>
            <Badge
              variant="outline"
              class="text-xs gap-1 py-0.5"
              :class="isLiveStreamSubscribed ? 'border-emerald-500/30 text-emerald-600 dark:text-emerald-400 bg-emerald-500/10' : 'border-border text-muted-foreground bg-muted/40'"
            >
              <span class="size-1.5 rounded-full" :class="isLiveStreamSubscribed ? 'bg-emerald-600 dark:bg-emerald-400 animate-pulse' : 'bg-muted-foreground/50'"></span>
              {{ isLiveStreamSubscribed ? 'Live updates on' : 'Live updates off' }}
            </Badge>
          </div>
          <p class="text-sm text-muted-foreground mt-0.5 transition-colors">
            Real-time IPC telemetry, Beckhoff ADS cycle diagnostics, and sensor gauges
          </p>
        </div>
      </div>

      <div class="flex items-center gap-2.5">
        <Button
          variant="outline"
          size="sm"
          @click="fetchControllers(false)"
          class="border-border bg-card text-foreground hover:bg-muted text-xs font-medium h-8"
        >
          <RefreshCw class="size-3.5 mr-1" :class="{ 'animate-spin': isLoading }" />
          Refresh
        </Button>
        <NuxtLink to="/dashboard/telemetry/configure">
          <Button
            variant="outline"
            size="sm"
            class="border-border bg-card text-indigo-600 dark:text-indigo-400 hover:text-indigo-700 dark:hover:text-indigo-300 text-xs font-medium h-8"
          >
            <SlidersHorizontal class="size-3.5 mr-1" />
            Config & Recipes
          </Button>
        </NuxtLink>
      </div>
    </div>

    <!-- Fleet Overview KPI Strip -->
    <SkeletonStatTiles v-if="showSkeleton" grid-class="grid-cols-2 sm:grid-cols-4" />
    <div v-else class="grid grid-cols-2 sm:grid-cols-4 gap-4">
      <Card
        role="button"
        tabindex="0"
        @click="filterOnlineOnly = !filterOnlineOnly"
        @keydown.enter="filterOnlineOnly = !filterOnlineOnly"
        class="bg-card border-border cursor-pointer transition-all hover:scale-[1.02] hover:border-emerald-500/40 select-none"
        :class="{ 'ring-2 ring-emerald-500/60 border-emerald-500/60': filterOnlineOnly }"
        :title="filterOnlineOnly ? 'Click to show all nodes' : 'Click to filter to online nodes only'"
      >
        <CardContent class="p-4 flex items-center justify-between">
          <div>
            <div class="text-[11px] font-semibold text-muted-foreground uppercase tracking-wider flex items-center gap-1.5">
              <span>Active Nodes</span>
              <Badge v-if="filterOnlineOnly" variant="outline" class="text-[9px] py-0 px-1 border-emerald-500/40 text-emerald-600 dark:text-emerald-400 bg-emerald-500/10">
                Online Only
              </Badge>
            </div>
            <div class="text-2xl font-bold text-foreground mt-1">
              {{ fleetStats.online }} / {{ fleetStats.total }}
            </div>
          </div>
          <div class="p-3 rounded-xl bg-emerald-500/10 border border-emerald-500/20 text-emerald-600 dark:text-emerald-400">
            <Wifi class="size-5" />
          </div>
        </CardContent>
      </Card>

      <Card class="bg-card border-border">
        <CardContent class="p-4 flex items-center justify-between">
          <div>
            <div class="text-[11px] font-semibold text-muted-foreground uppercase tracking-wider">Fleet Avg CPU</div>
            <div class="text-2xl font-bold text-foreground mt-1">
              {{ fleetStats.avgCpu }}%
            </div>
          </div>
          <div class="p-3 rounded-xl bg-indigo-500/10 border border-indigo-500/20 text-indigo-600 dark:text-indigo-400">
            <Cpu class="size-5" />
          </div>
        </CardContent>
      </Card>

      <Card class="bg-card border-border">
        <CardContent class="p-4 flex items-center justify-between">
          <div>
            <div class="text-[11px] font-semibold text-muted-foreground uppercase tracking-wider">Fleet Avg RAM</div>
            <div class="text-2xl font-bold text-foreground mt-1">
              {{ fleetStats.avgRam }}%
            </div>
          </div>
          <div class="p-3 rounded-xl bg-purple-500/10 border border-purple-500/20 text-purple-600 dark:text-purple-400">
            <Gauge class="size-5" />
          </div>
        </CardContent>
      </Card>

      <Card class="bg-card border-border">
        <CardContent class="p-4 flex items-center justify-between">
          <div>
            <div class="text-[11px] font-semibold text-muted-foreground uppercase tracking-wider">Streaming Heartbeat</div>
            <div class="text-2xl font-bold text-emerald-600 dark:text-emerald-400 mt-1">
              1.2s
            </div>
          </div>
          <div class="p-3 rounded-xl bg-emerald-500/10 border border-emerald-500/20 text-emerald-600 dark:text-emerald-400">
            <Radio class="size-5" />
          </div>
        </CardContent>
      </Card>
    </div>

    <!-- Main Live Gauge & Inspection Section -->
    <SkeletonPanes v-if="showSkeleton" layout="detail" data-testid="telemetry-stream-skeleton" />
    <div v-else-if="activeController" class="grid grid-cols-1 lg:grid-cols-3 gap-6">
      <!-- Node Selector Card -->
      <Card class="bg-card border-border lg:col-span-1">
        <CardHeader class="p-4 border-b border-border">
          <CardTitle class="text-sm text-foreground flex items-center justify-between">
            <span>Select Controller Node</span>
            <Badge variant="outline" class="text-[10px] font-mono text-indigo-600 dark:text-indigo-400 border-indigo-500/30">
              {{ filteredControllers.length }} Hosts
            </Badge>
          </CardTitle>
          <div class="relative mt-2">
            <Search class="size-3.5 absolute left-2.5 top-1/2 -translate-y-1/2 text-muted-foreground" />
            <Input
              v-model="searchQuery"
              placeholder="Search hostname or IP..."
              class="h-8 pl-8 text-xs bg-background border-border text-foreground"
            />
          </div>
        </CardHeader>
        <CardContent class="p-2 max-h-[460px] overflow-y-auto space-y-1">
          <button
            v-for="c in filteredControllers"
            :key="c.id"
            v-ctx:controller="c"
            type="button"
            @click="selectedControllerId = c.id"
            :class="[
              'w-full text-left p-2.5 rounded-lg text-xs transition-colors flex items-center justify-between border',
              c.id === activeController.id
                ? 'bg-indigo-500/10 border-indigo-500/40 text-foreground font-semibold'
                : 'bg-muted/30 border-border text-muted-foreground hover:text-foreground hover:bg-muted/50'
            ]"
          >
            <div class="truncate">
              <div class="font-semibold text-foreground truncate flex items-center gap-1.5">
                <span
                  class="size-2 rounded-full shrink-0"
                  :class="c.telemetry?.isOnline ? 'bg-emerald-400' : 'bg-muted-foreground/60'"
                ></span>
                <span>{{ c.hostname || c.name }}</span>
              </div>
              <div class="text-[10px] font-mono text-muted-foreground mt-0.5 truncate">{{ c.macAddress || 'No MAC' }}</div>
            </div>
            <div class="text-right shrink-0">
              <span class="font-mono font-medium text-[11px] text-foreground">
                {{ c.telemetry?.cpuUsagePercent ?? 0 }}% CPU
              </span>
            </div>
          </button>
        </CardContent>
      </Card>

      <!-- Gauges & Telemetry Detail -->
      <Card class="bg-card border-border lg:col-span-2">
        <CardHeader class="p-5 pb-3 border-b border-border flex flex-col sm:flex-row sm:items-center justify-between gap-3">
          <div>
            <div class="flex items-center gap-2">
              <CardTitle class="text-base text-foreground">
                {{ activeController.hostname || activeController.name }}
              </CardTitle>
              <Badge
                variant="outline"
                class="text-xs font-mono"
                :class="activeController.telemetry?.isOnline ? 'border-emerald-500/30 text-emerald-600 dark:text-emerald-400 bg-emerald-500/10' : 'border-border text-muted-foreground'"
              >
                {{ activeController.telemetry?.isOnline ? 'Active Stream' : 'Offline' }}
              </Badge>
            </div>
            <CardDescription class="text-xs text-muted-foreground mt-0.5 font-mono">
              MAC: {{ activeController.macAddress || 'N/A' }} • IP: {{ activeController.ipAddress || '192.168.10.x' }}
            </CardDescription>
          </div>

          <!-- RBAC Gated Controls -->
          <div class="flex items-center gap-2">
            <RbacButton
              capability="canExecuteRemote"
              size="sm"
              @click="commandModalOpen = true"
              class="bg-indigo-600 hover:bg-indigo-700 text-white text-xs h-8 px-3 border-0"
            >
              <Terminal class="size-3.5 mr-1" />
              <span>Queue Command</span>
            </RbacButton>
          </div>
        </CardHeader>

        <CardContent class="p-5 space-y-6">
          <!-- Diagnostic snapshots: a debug feature (dev builds only) -->
          <DiagnosticSnapshotPanel v-if="DiagnosticSnapshotPanel && enableDebugFeatures" :controller="activeController" />

          <!-- Radial Dials Grid -->
          <div class="grid grid-cols-2 sm:grid-cols-4 gap-4">
            <!-- CPU Gauge -->
            <div class="p-4 rounded-xl bg-muted/30 border border-border text-center space-y-2">
              <div class="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground flex items-center justify-center gap-1">
                <Cpu class="size-3.5 text-indigo-600 dark:text-indigo-400" /> CPU Load
              </div>
              <div class="relative size-20 mx-auto flex items-center justify-center">
                <svg class="size-full -rotate-90" viewBox="0 0 36 36">
                  <path
                    class="text-muted/60"
                    stroke-width="3.5"
                    stroke="currentColor"
                    fill="none"
                    d="M18 2.0845 a 15.9155 15.9155 0 0 1 0 31.831 a 15.9155 15.9155 0 0 1 0 -31.831"
                  />
                  <path
                    class="text-indigo-500 transition-all duration-500"
                    :stroke-dasharray="`${activeController.telemetry?.cpuUsagePercent ?? 0}, 100`"
                    stroke-width="3.5"
                    stroke-linecap="round"
                    stroke="currentColor"
                    fill="none"
                    d="M18 2.0845 a 15.9155 15.9155 0 0 1 0 31.831 a 15.9155 15.9155 0 0 1 0 -31.831"
                  />
                </svg>
                <div class="absolute font-mono font-bold text-sm text-foreground">
                  {{ activeController.telemetry?.cpuUsagePercent ?? 0 }}%
                </div>
              </div>
            </div>

            <!-- RAM Gauge -->
            <div class="p-4 rounded-xl bg-muted/30 border border-border text-center space-y-2">
              <div class="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground flex items-center justify-center gap-1">
                <Gauge class="size-3.5 text-purple-600 dark:text-purple-400" /> Memory
              </div>
              <div class="relative size-20 mx-auto flex items-center justify-center">
                <svg class="size-full -rotate-90" viewBox="0 0 36 36">
                  <path
                    class="text-muted/60"
                    stroke-width="3.5"
                    stroke="currentColor"
                    fill="none"
                    d="M18 2.0845 a 15.9155 15.9155 0 0 1 0 31.831 a 15.9155 15.9155 0 0 1 0 -31.831"
                  />
                  <path
                    class="text-purple-500 transition-all duration-500"
                    :stroke-dasharray="`${activeController.telemetry?.ramUsagePercent ?? 0}, 100`"
                    stroke-width="3.5"
                    stroke-linecap="round"
                    stroke="currentColor"
                    fill="none"
                    d="M18 2.0845 a 15.9155 15.9155 0 0 1 0 31.831 a 15.9155 15.9155 0 0 1 0 -31.831"
                  />
                </svg>
                <div class="absolute font-mono font-bold text-sm text-foreground">
                  {{ activeController.telemetry?.ramUsagePercent ?? 0 }}%
                </div>
              </div>
            </div>

            <!-- Beckhoff ADS Cycle Time -->
            <div class="p-4 rounded-xl bg-muted/30 border border-border text-center space-y-2">
              <div class="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground flex items-center justify-center gap-1">
                <Zap class="size-3.5 text-amber-600 dark:text-amber-400" /> Stations
              </div>
              <div class="pt-3">
                <div class="text-xl font-bold font-mono text-amber-600 dark:text-amber-300">
                  {{ activeController.controlledMachines?.length ?? 0 }}
                </div>
                <div class="text-[10px] text-muted-foreground mt-1">controlled by this node</div>
              </div>
            </div>

            <!-- Free Storage Headroom -->
            <div class="p-4 rounded-xl bg-muted/30 border border-border text-center space-y-2">
              <div class="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground flex items-center justify-center gap-1">
                <HardDrive class="size-3.5 text-cyan-600 dark:text-cyan-400" /> Disk Free
              </div>
              <div class="pt-3">
                <div class="text-xl font-bold font-mono text-cyan-600 dark:text-cyan-300">
                  {{ activeController.freeDiskSpace?.totalFreeGB ? Math.round(activeController.freeDiskSpace.totalFreeGB) + ' GB' : '—' }}
                </div>
                <div class="text-[10px] text-muted-foreground mt-1">
                  {{ activeController.freeDiskSpace?.totalFreeGB ? 'free across drives' : 'not reported' }}
                </div>
              </div>
            </div>
          </div>

          <!-- Process values of the stations this controller runs -->
          <div class="space-y-2">
            <div class="flex items-center justify-between">
              <h4 class="text-xs font-semibold text-muted-foreground uppercase tracking-wider">
                Station Process Values
              </h4>
              <NuxtLink
                :to="{ path: '/dashboard/telemetry', query: { controllerId: activeController.id } }"
                class="text-[11px] font-medium text-primary hover:underline"
              >
                Open station view
              </NuxtLink>
            </div>
            <div v-if="stationSignals.length === 0" class="rounded-lg border border-dashed border-border p-4 text-xs text-muted-foreground">
              {{ (activeController.controlledMachines?.length ?? 0) === 0
                ? 'This controller is not bound to any station.'
                : 'None of this controller\'s stations has reported process telemetry yet.' }}
            </div>
            <div v-else class="rounded-lg border border-border overflow-hidden">
              <table class="w-full text-xs text-left">
                <thead class="bg-muted/50 text-muted-foreground uppercase text-[10px] border-b border-border">
                  <tr>
                    <th class="px-4 py-2.5">Station</th>
                    <th class="px-4 py-2.5">Signal</th>
                    <th class="px-4 py-2.5">Value</th>
                    <th class="px-4 py-2.5 text-right">Unit</th>
                  </tr>
                </thead>
                <tbody class="divide-y divide-border font-mono">
                  <tr
                    v-for="row in stationSignals"
                    :key="row.key"
                    class="hover:bg-muted/40 cursor-pointer"
                    tabindex="0"
                    role="link"
                    :title="row.at ? `Last sample ${new Date(row.at).toLocaleTimeString()}` : undefined"
                    @click="router.push({ path: '/dashboard/telemetry', query: { station: row.stationId } })"
                    @keydown.enter="router.push({ path: '/dashboard/telemetry', query: { station: row.stationId } })"
                  >
                    <td class="px-4 py-2.5 text-foreground">{{ row.station }}</td>
                    <td class="px-4 py-2.5 text-muted-foreground">{{ row.name }}</td>
                    <td class="px-4 py-2.5 font-bold text-indigo-600 dark:text-indigo-300">{{ row.value }}</td>
                    <td class="px-4 py-2.5 text-right text-muted-foreground">{{ row.unit }}</td>
                  </tr>
                </tbody>
              </table>
            </div>
          </div>
        </CardContent>
      </Card>
    </div>

    <!-- Command Dispatch Dialog -->
    <ControllerCommandModal
      :controller="activeController"
      :open="commandModalOpen"
      @update:open="commandModalOpen = $event"
      @submitted="fetchControllers"
    />
  </div>
</template>
