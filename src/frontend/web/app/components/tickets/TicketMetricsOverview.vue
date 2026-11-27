<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { ref, onMounted, watch } from 'vue'
import {
  AlertTriangle,
  CheckCircle2,
  Wrench,
  Package,
  ShieldCheck,
  Flame,
  Activity,
  QrCode,
  Laptop,
  Building2,
  Cpu
} from 'lucide-vue-next'
import { Card, CardContent } from '~/components/ui/card'
import { Badge } from '~/components/ui/badge'
import type { TicketMetrics, StoppageStats } from '~/types/maintenance'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
// i18n-allow: SLA
const { t } = useAppI18n()

const props = withDefaults(
  defineProps<{
    metrics?: TicketMetrics
    activeFilter?: string | null
    stoppageStats?: StoppageStats | null
    allowRemoteStart?: boolean
  }>(),
  {
    activeFilter: null,
    stoppageStats: null,
    allowRemoteStart: true
  }
)

const emit = defineEmits<{
  (e: 'filter-change', filter: string | null): void
  (e: 'update:allowRemoteStart', val: boolean): void
}>()

const defaultStats: StoppageStats = {
  totalStoppageMinutesThisWeek: 0,
  totalLineStopIncidents: 0,
  departmentBreakdown: [],
  topWorstMachines: []
}

const localStoppageStats = ref<StoppageStats>(props.stoppageStats || defaultStats)
const localRemoteStart = ref(props.allowRemoteStart)

async function fetchStoppageStats() {
  try {
    const res = await apiV1<StoppageStats>('tickets/stoppage-stats')
    if (res) {
      localStoppageStats.value = res
    }
  } catch (err) {
    console.warn('[TicketMetricsOverview] stoppage statistics unavailable:', err)
  }
}

onMounted(() => {
  if (props.stoppageStats) {
    localStoppageStats.value = props.stoppageStats
  } else {
    fetchStoppageStats()
  }
})

watch(() => props.stoppageStats, (newVal) => {
  if (newVal) localStoppageStats.value = newVal
}, { immediate: true })

watch(() => props.allowRemoteStart, (newVal) => {
  localRemoteStart.value = newVal
})

const toggleFilter = (filterKey: string) => {
  if (props.activeFilter === filterKey) {
    emit('filter-change', null)
  } else {
    emit('filter-change', filterKey)
  }
}

const toggleRemoteStart = () => {
  localRemoteStart.value = !localRemoteStart.value
  emit('update:allowRemoteStart', localRemoteStart.value)
}

/** Whole minutes as `45m` / `2h 7m` (the backend sums fractional minutes: 126.98 is "2h 7m", not "2h 6.98…m"). */
function formatMinutes(mins: number | null | undefined): string {
  if (typeof mins !== 'number' || !Number.isFinite(mins)) return '—'
  const total = Math.max(0, Math.round(mins))
  const h = Math.floor(total / 60)
  const m = total % 60
  if (h === 0) return t('tickets.metrics.m', { m })
  return t('tickets.metrics.hm', { h, m })
}
</script>

<template>
  <div class="space-y-3">
    <!-- Top 6 Hero Metric Cards -->
    <div class="grid grid-cols-2 md:grid-cols-3 lg:grid-cols-6 gap-3">
      <!-- 1. Total Active / Open Tickets -->
      <Card
        role="button"
        tabindex="0"
        @click="toggleFilter('open')"
        @keydown.enter="toggleFilter('open')"
        @keydown.space.prevent="toggleFilter('open')"
        :class="[
          activeFilter === 'open' ? 'ring-2 ring-indigo-500 bg-indigo-500/10 border-indigo-500/40' : 'hover:border-border/80 hover:bg-muted/50',
          'bg-card border-border rounded-lg cursor-pointer transition-colors duration-200 select-none group'
        ]"
        :title="t('tickets.metrics.openTitle')"
      >
        <CardContent class="p-4 flex items-center justify-between">
          <div>
            <span class="text-xs font-medium text-muted-foreground group-hover:text-foreground transition-colors">{{ t('tickets.metrics.open') }}</span>
            <div class="text-xl font-bold text-foreground mt-0.5">
              {{ (metrics?.openCount || 0) + (metrics?.inProgressCount || 0) + (metrics?.pendingCount || 0) }}
            </div>
          </div>
          <Wrench class="size-4 shrink-0 text-muted-foreground" />
        </CardContent>
      </Card>

      <!-- 2. Critical Incidents -->
      <Card
        role="button"
        tabindex="0"
        @click="toggleFilter('critical')"
        @keydown.enter="toggleFilter('critical')"
        @keydown.space.prevent="toggleFilter('critical')"
        :class="[
          activeFilter === 'critical' ? 'ring-2 ring-rose-500 bg-rose-500/15 border-rose-500/50' : ((metrics?.criticalCount || 0) > 0 ? 'border-rose-500/30 bg-rose-500/5 hover:bg-rose-500/10' : 'hover:border-border/80 hover:bg-muted/50'),
          'bg-card border-border rounded-lg cursor-pointer transition-colors duration-200 select-none group'
        ]"
        :title="t('tickets.metrics.criticalTitle')"
      >
        <CardContent class="p-4 flex items-center justify-between">
          <div>
            <span class="text-xs font-medium text-rose-700 dark:text-rose-400">{{ t('tickets.metrics.critical') }}</span>
            <div class="text-xl font-bold text-rose-700 dark:text-rose-400 mt-0.5">
              {{ metrics?.criticalCount || 0 }}
            </div>
          </div>
          <AlertTriangle class="size-4 shrink-0 text-rose-700 dark:text-rose-400" />
        </CardContent>
      </Card>

      <!-- 3. Pending Tickets -->
      <Card
        role="button"
        tabindex="0"
        @click="toggleFilter('pending')"
        @keydown.enter="toggleFilter('pending')"
        @keydown.space.prevent="toggleFilter('pending')"
        :class="[
          activeFilter === 'pending' ? 'ring-2 ring-amber-500 bg-amber-500/15 border-amber-500/50' : 'hover:border-border/80 hover:bg-muted/50',
          'bg-card border-border rounded-lg cursor-pointer transition-colors duration-200 select-none group'
        ]"
        :title="t('tickets.metrics.pendingTitle')"
      >
        <CardContent class="p-4 flex items-center justify-between">
          <div>
            <span class="text-xs font-medium text-amber-800 dark:text-amber-400">{{ t('tickets.metrics.pending') }}</span>
            <div class="text-xl font-bold text-amber-800 dark:text-amber-400 mt-0.5">
              {{ metrics?.pendingCount || 0 }}
            </div>
          </div>
          <Package class="size-4 shrink-0 text-amber-800 dark:text-amber-400" />
        </CardContent>
      </Card>

      <!-- 4. Escalated Tickets (Orthogonal Metric) -->
      <Card
        role="button"
        tabindex="0"
        @click="toggleFilter('escalated')"
        @keydown.enter="toggleFilter('escalated')"
        @keydown.space.prevent="toggleFilter('escalated')"
        :class="[
          activeFilter === 'escalated' ? 'ring-2 ring-rose-500 bg-rose-500/15 border-rose-500/50' : ((metrics?.escalatedCount || 0) > 0 ? 'border-rose-500/40 bg-rose-500/10 hover:bg-rose-500/15' : 'hover:border-border/80 hover:bg-muted/50'),
          'bg-card border-border rounded-lg cursor-pointer transition-colors duration-200 select-none group'
        ]"
        :title="t('tickets.metrics.escalatedTitle')"
      >
        <CardContent class="p-4 flex items-center justify-between">
          <div>
            <span class="text-xs font-medium text-rose-700 dark:text-rose-400">{{ t('tickets.metrics.escalated') }}</span>
            <div class="text-xl font-bold text-rose-700 dark:text-rose-400 mt-0.5">
              {{ metrics?.escalatedCount || 0 }}
            </div>
          </div>
          <Flame class="size-4 shrink-0 text-rose-600 dark:text-rose-400" />
        </CardContent>
      </Card>

      <!-- 5. Resolved / Closed -->
      <Card
        role="button"
        tabindex="0"
        @click="toggleFilter('resolved')"
        @keydown.enter="toggleFilter('resolved')"
        @keydown.space.prevent="toggleFilter('resolved')"
        :class="[
          activeFilter === 'resolved' ? 'ring-2 ring-emerald-500 bg-emerald-500/15 border-emerald-500/50' : 'hover:border-border/80 hover:bg-muted/50',
          'bg-card border-border rounded-lg cursor-pointer transition-colors duration-200 select-none group'
        ]"
        :title="t('tickets.metrics.resolvedTitle')"
      >
        <CardContent class="p-4 flex items-center justify-between">
          <div>
            <span class="text-xs font-medium text-emerald-700 dark:text-emerald-400">{{ t('tickets.metrics.resolved') }}</span>
            <div class="text-xl font-bold text-emerald-700 dark:text-emerald-400 mt-0.5">
              {{ (metrics?.resolvedCount || 0) + (metrics?.closedCount || 0) }}
            </div>
          </div>
          <CheckCircle2 class="size-4 shrink-0 text-emerald-700 dark:text-emerald-400" />
        </CardContent>
      </Card>

      <!-- 6. SLA Health -->
      <Card
        role="button"
        tabindex="0"
        @click="toggleFilter('sla')"
        @keydown.enter="toggleFilter('sla')"
        @keydown.space.prevent="toggleFilter('sla')"
        :class="[
          activeFilter === 'sla' ? 'ring-2 ring-indigo-500 bg-indigo-500/15 border-indigo-500/50' : 'hover:border-border/80 hover:bg-muted/50',
          'bg-card border-border rounded-lg cursor-pointer transition-colors duration-200 select-none group'
        ]"
        :title="t('tickets.metrics.slaTitle')"
      >
        <CardContent class="p-4 flex items-center justify-between">
          <div>
            <span class="text-xs font-medium text-indigo-700 dark:text-indigo-400">{{ t('tickets.metrics.sla') }}</span>
            <div class="text-xl font-bold text-indigo-700 dark:text-indigo-400 mt-0.5">
              {{ metrics?.slaCompliancePercent != null ? `${metrics.slaCompliancePercent}%` : "—" }}
            </div>
          </div>
          <ShieldCheck class="size-4 shrink-0 text-muted-foreground" />
        </CardContent>
      </Card>
    </div>

    <!-- Plant Floor Monitor & Stoppage Overview Bar -->
    <div
      v-if="localStoppageStats"
      class="p-4 rounded-lg bg-card border border-border space-y-3"
      data-testid="stoppage-monitor-overview"
    >
      <div class="flex items-center justify-between flex-wrap gap-2">
        <div class="flex items-center gap-2">
          <Activity class="size-4 text-rose-600 dark:text-rose-400" />
          <h3 class="text-xs font-semibold text-foreground">
            {{ t('tickets.metrics.monitorTitle') }}
          </h3>
          <Badge variant="outline" class="border-rose-500/30 bg-rose-500/10 text-rose-700 dark:text-rose-300 text-xs font-bold">
            {{ t('tickets.metrics.window') }}
          </Badge>
        </div>

        <!-- Configuration Toggle: Remote Start Allowed vs QR Only Start -->
        <div class="flex items-center gap-2 bg-muted/40 p-1 rounded-lg border border-border">
          <span class="text-xs font-medium text-muted-foreground px-1">{{ t('tickets.metrics.startMode') }}</span>
          <button
            type="button"
            @click="toggleRemoteStart"
            :class="[
              'px-2.5 py-1 rounded-lg text-xs font-bold transition-colors flex items-center gap-1.5 cursor-pointer',
              localRemoteStart
                ? 'bg-primary text-primary-foreground'
                : 'bg-muted text-muted-foreground hover:text-foreground'
            ]"
            :title="t('tickets.metrics.startModeTitle')"
          >
            <Laptop v-if="localRemoteStart" class="size-3" />
            <QrCode v-else class="size-3" />
            <span>{{ localRemoteStart ? t('tickets.metrics.remoteStart') : t('tickets.metrics.qrOnly') }}</span>
          </button>
        </div>
      </div>

      <div class="grid grid-cols-1 md:grid-cols-3 gap-3 pt-1">
        <!-- Weekly Stoppage Time -->
        <div class="p-3 bg-muted/20 border border-border rounded-lg space-y-1">
          <div class="flex items-center justify-between">
            <span class="text-2xs font-semibold text-muted-foreground flex items-center gap-1">
              <Flame class="size-3 text-rose-500" />
              {{ t('tickets.metrics.weeklyStoppage') }}
            </span>
            <span class="text-2xs font-mono text-muted-foreground font-bold">
              {{ t('tickets.metrics.incidents', { count: localStoppageStats.totalLineStopIncidents }) }}
            </span>
          </div>
          <div class="text-lg font-semibold text-rose-700 dark:text-rose-400">
            {{ formatMinutes(localStoppageStats.totalStoppageMinutesThisWeek) }}
          </div>
          <p class="text-2xs text-muted-foreground">
            {{ t('tickets.metrics.weeklyStoppageHint') }}
          </p>
        </div>

        <!-- Top Worst Machines -->
        <div class="p-3 bg-muted/20 border border-border rounded-lg space-y-1.5">
          <span class="text-2xs font-semibold text-muted-foreground flex items-center gap-1">
            <Cpu class="size-3 text-indigo-500" />
            {{ t('tickets.metrics.worstMachines') }}
          </span>
          <div class="space-y-1">
            <div
              v-for="(m, idx) in localStoppageStats.topWorstMachines.slice(0, 3)"
              :key="m.machineName"
              class="flex items-center justify-between text-xs font-mono"
            >
              <div class="flex items-center gap-1.5 truncate max-w-[170px]">
                <span class="text-2xs font-bold text-muted-foreground">#{{ idx + 1 }}</span>
                <span class="truncate text-foreground font-semibold">{{ m.machineName }}</span>
              </div>
              <span class="font-bold text-rose-600 dark:text-rose-400">
                {{ formatMinutes(m.totalStoppageMinutes) }}
              </span>
            </div>
            <div v-if="localStoppageStats.topWorstMachines.length === 0" class="text-xs text-muted-foreground italic">
              {{ t('tickets.metrics.noMachineStoppages') }}
            </div>
          </div>
        </div>

        <!-- Department Stoppage Attribution -->
        <div class="p-3 bg-muted/20 border border-border rounded-lg space-y-1.5">
          <span class="text-2xs font-semibold text-muted-foreground flex items-center gap-1">
            <Building2 class="size-3 text-cyan-500" />
            {{ t('tickets.metrics.departments') }}
          </span>
          <div class="flex flex-wrap gap-1.5">
            <div
              v-for="d in localStoppageStats.departmentBreakdown.slice(0, 4)"
              :key="d.department"
              class="px-2 py-0.5 bg-background border border-border rounded-md text-xs font-mono flex items-center gap-1"
            >
              <span class="font-bold text-indigo-600 dark:text-indigo-400">{{ d.department }}:</span>
              <span class="text-foreground">{{ formatMinutes(d.stoppageMinutes) }}</span>
            </div>
            <div v-if="localStoppageStats.departmentBreakdown.length === 0" class="text-xs text-muted-foreground italic">
              {{ t('tickets.metrics.noDepartmentDowntime') }}
            </div>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>
