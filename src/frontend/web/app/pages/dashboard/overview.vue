<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import {
  AlertOctagon, AlarmClock, UserX, CheckCheck, Ticket, MonitorOff, Pin, ExternalLink, X,
  ArrowRight, Factory, Package, UserCheck, TrendingUp, RefreshCw, AlertTriangle
} from 'lucide-vue-next'
import { useAuthSession } from '~/composables/useAuthSession'
import { useFeatureFlags } from '~/composables/useFeatureFlags'
import { useOpsDashboard } from '~/composables/useOpsDashboard'
import { useTelemetryMetrics } from '~/composables/useTelemetryMetrics'
import type { PinnedTelemetryWidget } from '~/types/telemetryMetrics'
import type { DashboardTicketRow } from '~/types/dashboard'
import { formatAgo, formatMinutes, slaState, type SlaTone } from '~/utils/dashboardFormat'
import { Badge } from '~/components/ui/badge'
import { Card, CardHeader, CardTitle, CardContent } from '~/components/ui/card'
import TicketTrendChart from '~/components/dashboard/TicketTrendChart.vue'
import SkeletonStatTiles from '~/components/skeletons/SkeletonStatTiles.vue'
import SkeletonPanes from '~/components/skeletons/SkeletonPanes.vue'

definePageMeta({
  layout: 'shadcn-dashboard',
  alias: ['/dashboard']
})

/**
 * Operations dashboard: what needs attention now (line stops, SLA breaches, unassigned work, silent
 * controllers, spares below minimum) and how the last week went. Everything comes from the caller's own
 * data (`GET /api/dashboard/summary`); every tile and row links to where the work is done.
 */
const { user } = useAuthSession()
const { isModuleEnabled } = useFeatureFlags()
const showTickets = computed(() => isModuleEnabled('ticketing'))
const showInventory = computed(() => isModuleEnabled('inventory'))

const { summary, error, refreshing, showSkeleton, refresh } = useOpsDashboard()
const tickets = computed(() => summary.value?.tickets ?? null)
const controllers = computed(() => summary.value?.controllers ?? null)
const spares = computed(() => summary.value?.spares ?? null)

const updatedAt = computed(() => summary.value ? new Date(summary.value.generatedAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) : '')
const today = ref('')
onMounted(() => { today.value = new Date().toLocaleDateString(undefined, { weekday: 'long', day: 'numeric', month: 'long' }) })

type Tone = 'critical' | 'warning' | 'neutral' | 'good'
interface Kpi { key: string; label: string; value: number | string; caption: string; tone: Tone; icon: unknown; to: string }

const kpis = computed<Kpi[]>(() => {
  const list: Kpi[] = []
  const c = tickets.value?.counts
  if (showTickets.value && c) {
    list.push(
      { key: 'line-stops', label: 'Line stops', value: c.lineStops, caption: c.lineStops ? 'Production halted' : 'No line stopped', tone: c.lineStops ? 'critical' : 'good', icon: AlertOctagon, to: '/dashboard/tickets' },
      { key: 'sla-breached', label: 'SLA breached', value: c.slaBreached, caption: c.slaDueSoon ? `${c.slaDueSoon} more due within 1h` : 'None due within 1h', tone: c.slaBreached ? 'critical' : c.slaDueSoon ? 'warning' : 'good', icon: AlarmClock, to: '/dashboard/tickets' },
      { key: 'open', label: 'Open tickets', value: c.open, caption: c.escalated ? `${c.escalated} escalated` : 'None escalated', tone: 'neutral', icon: Ticket, to: '/dashboard/tickets' },
      { key: 'unassigned', label: 'Unassigned', value: c.unassigned, caption: c.unassigned ? 'Waiting for a technician' : 'All open work assigned', tone: c.unassigned ? 'warning' : 'good', icon: UserX, to: '/dashboard/tickets' },
      { key: 'awaiting-close', label: 'Awaiting close', value: c.awaitingClose, caption: 'Resolved, not yet closed', tone: 'neutral', icon: CheckCheck, to: '/dashboard/tickets' }
    )
  }
  const k = controllers.value
  if (k) {
    list.push({ key: 'controllers-offline', label: 'Controllers offline', value: k.offlineCount, caption: `${k.online} of ${k.total} reporting`, tone: k.offlineCount ? 'warning' : 'good', icon: MonitorOff, to: '/dashboard/clients' })
  }
  return list
})

const TONE_CLASS: Record<Tone, { tile: string; value: string; icon: string }> = {
  critical: { tile: 'border-rose-500/40 bg-rose-500/5', value: 'text-rose-600 dark:text-rose-400', icon: 'text-rose-600 dark:text-rose-400' },
  warning: { tile: 'border-amber-500/40 bg-amber-500/5', value: 'text-amber-600 dark:text-amber-400', icon: 'text-amber-600 dark:text-amber-400' },
  neutral: { tile: 'border-border', value: 'text-foreground', icon: 'text-muted-foreground' },
  good: { tile: 'border-border', value: 'text-foreground', icon: 'text-emerald-600 dark:text-emerald-400' }
}

const SLA_CLASS: Record<SlaTone, string> = {
  breached: 'text-rose-600 dark:text-rose-400 font-semibold',
  'due-soon': 'text-amber-600 dark:text-amber-400 font-semibold',
  ok: 'text-muted-foreground',
  none: 'text-muted-foreground/70'
}

const PRIORITY_CLASS: Record<string, string> = {
  Critical: 'border-rose-500/40 text-rose-600 dark:text-rose-400 bg-rose-500/10',
  High: 'border-amber-500/40 text-amber-600 dark:text-amber-400 bg-amber-500/10',
  Medium: 'border-sky-500/40 text-sky-600 dark:text-sky-400 bg-sky-500/10',
  Low: 'border-border text-muted-foreground'
}

const sla = (row: DashboardTicketRow) => slaState(row.slaRemainingMs)
const ticketLink = (row: DashboardTicketRow) => `/dashboard/tickets/${encodeURIComponent(row.id)}`
const stationLink = (stationId: string) => ({ path: '/dashboard/tickets', query: { stationId } })
const myTicketsLink = computed(() => ({ path: '/dashboard/tickets', query: user.value?.name ? { technician: user.value.name } : {} }))

// Pinned telemetry widgets (pinned from the telemetry hub; kept per browser).
const { getPinnedWidgets, unpinFromOverview } = useTelemetryMetrics()
const pinnedTelemetry = ref<PinnedTelemetryWidget[]>([])
const pinnedWhen = (iso: string) => {
  const at = new Date(iso)
  return Number.isNaN(at.getTime()) ? 'time unknown' : at.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
}
const loadPinned = () => { pinnedTelemetry.value = getPinnedWidgets() }
onMounted(() => {
  loadPinned()
  window.addEventListener('heimdall:pinned-telemetry-changed', loadPinned)
})
onUnmounted(() => window.removeEventListener('heimdall:pinned-telemetry-changed', loadPinned))
</script>

<template>
  <div class="space-y-6 pb-12" data-testid="ops-dashboard">
    <!-- Header -->
    <div class="flex flex-wrap items-end justify-between gap-3">
      <div class="min-w-0">
        <h1 class="text-2xl font-bold tracking-tight text-foreground">Operations</h1>
        <p class="text-sm text-muted-foreground">
          <span v-if="today">{{ today }}</span>
          <span v-if="updatedAt"> · updated {{ updatedAt }}</span>
        </p>
      </div>
      <div class="flex items-center gap-2">
        <span v-if="error && summary" class="text-xs text-amber-600 dark:text-amber-400 flex items-center gap-1" role="status">
          <AlertTriangle class="w-3.5 h-3.5" /> Showing the last data: {{ error }}
        </span>
        <button
          type="button"
          class="inline-flex items-center gap-1.5 h-8 px-3 rounded-md border border-border text-xs text-muted-foreground hover:text-foreground hover:bg-muted/50 cursor-pointer disabled:opacity-50"
          :disabled="refreshing"
          @click="refresh()"
        >
          <RefreshCw class="w-3.5 h-3.5" :class="refreshing ? 'animate-spin' : ''" />
          Refresh
        </button>
      </div>
    </div>

    <template v-if="showSkeleton">
      <SkeletonStatTiles :count="6" grid-class="grid-cols-2 md:grid-cols-3 xl:grid-cols-6" />
      <SkeletonPanes layout="detail" />
    </template>

    <div v-else-if="!summary" class="rounded-xl border border-border p-8 text-center text-sm text-muted-foreground" role="alert">
      {{ error || 'The dashboard could not be loaded.' }}
      <button type="button" class="ml-2 text-primary hover:underline cursor-pointer" @click="refresh()">Try again</button>
    </div>

    <template v-else>
      <!-- KPI tiles: each is a link to where the work is done -->
      <div class="grid grid-cols-2 md:grid-cols-3 xl:grid-cols-6 gap-3" data-testid="ops-kpis">
        <NuxtLink
          v-for="k in kpis"
          :key="k.key"
          :to="k.to"
          :data-kpi="k.key"
          class="group rounded-xl border bg-card p-4 flex flex-col gap-1 hover:bg-muted/40 transition-colors"
          :class="TONE_CLASS[k.tone].tile"
        >
          <div class="flex items-center justify-between gap-2">
            <span class="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground leading-tight line-clamp-2">{{ k.label }}</span>
            <component :is="k.icon" class="w-4 h-4 shrink-0" :class="TONE_CLASS[k.tone].icon" aria-hidden="true" />
          </div>
          <span class="text-3xl font-bold tabular-nums leading-tight" :class="TONE_CLASS[k.tone].value">{{ k.value }}</span>
          <span class="text-xs text-muted-foreground truncate">{{ k.caption }}</span>
        </NuxtLink>
      </div>

      <!-- Pinned telemetry -->
      <div v-if="pinnedTelemetry.length > 0" class="space-y-2">
        <div class="flex items-center justify-between">
          <h2 class="text-xs font-bold uppercase tracking-wider text-muted-foreground flex items-center gap-2">
            <Pin class="w-3.5 h-3.5" /> Pinned telemetry
          </h2>
          <NuxtLink to="/dashboard/telemetry?tab=live" class="text-xs text-primary hover:underline flex items-center gap-1">
            Telemetry hub <ExternalLink class="w-3 h-3" />
          </NuxtLink>
        </div>
        <div class="grid grid-cols-2 lg:grid-cols-4 gap-3">
          <div v-for="p in pinnedTelemetry" :key="p.id" class="group relative rounded-xl border border-border bg-card px-4 py-3">
            <div class="text-[10px] font-mono text-muted-foreground truncate pr-5">{{ p.machineName }}</div>
            <div class="text-xs font-semibold text-foreground truncate">{{ p.metricName }}</div>
            <div class="text-xl font-bold text-foreground mt-1">{{ p.currentValue }} <span class="text-[11px] font-normal text-muted-foreground">{{ p.unit }}</span></div>
            <!-- The value is the one stored when the widget was pinned; it is not refreshed. -->
            <div class="text-[10px] text-muted-foreground" data-testid="pinned-as-of">value when pinned, {{ pinnedWhen(p.pinnedAt) }}</div>
            <button type="button" class="absolute top-2 right-2 opacity-0 group-hover:opacity-100 focus:opacity-100 p-1 text-muted-foreground hover:text-rose-500 rounded cursor-pointer" title="Unpin" @click="unpinFromOverview(p.id)">
              <X class="w-3 h-3" />
            </button>
          </div>
        </div>
      </div>

      <!-- Needs attention + stations -->
      <div v-if="showTickets" class="grid grid-cols-1 lg:grid-cols-3 gap-4">
        <Card class="lg:col-span-2 gap-0 py-0 overflow-hidden" data-testid="ops-attention">
          <CardHeader class="flex flex-row items-center justify-between px-4 py-3 border-b border-border">
            <CardTitle class="text-sm font-semibold flex items-center gap-2">
              <AlertOctagon class="w-4 h-4 text-muted-foreground" /> Needs attention
            </CardTitle>
            <NuxtLink to="/dashboard/tickets" class="text-xs text-primary hover:underline flex items-center gap-1">All tickets <ArrowRight class="w-3 h-3" /></NuxtLink>
          </CardHeader>
          <CardContent class="p-0">
            <p v-if="!tickets" class="px-4 py-6 text-sm text-muted-foreground">Tickets could not be loaded.</p>
            <p v-else-if="tickets.attention.length === 0" class="px-4 py-6 text-sm text-muted-foreground">No open tickets. Nothing needs attention.</p>
            <ul v-else class="divide-y divide-border">
              <li v-for="row in tickets.attention" :key="row.id">
                <NuxtLink :to="ticketLink(row)" class="flex items-center gap-3 px-4 py-2.5 hover:bg-muted/40 transition-colors" data-testid="attention-row">
                  <span class="w-1 self-stretch rounded-full shrink-0" :class="row.isLineStop ? 'bg-rose-500' : sla(row).tone === 'breached' ? 'bg-rose-500/50' : 'bg-transparent'" aria-hidden="true" />
                  <div class="min-w-0 flex-1">
                    <div class="flex flex-wrap sm:flex-nowrap items-center gap-x-2 gap-y-0.5 min-w-0">
                      <span class="font-mono text-[11px] text-muted-foreground shrink-0">{{ row.ticketNumber }}</span>
                      <Badge v-if="row.isLineStop" variant="outline" class="text-[10px] px-1.5 py-0 border-rose-500/40 text-rose-600 dark:text-rose-400 bg-rose-500/10 shrink-0">Line stop</Badge>
                      <Badge v-if="row.isEscalated" variant="outline" class="text-[10px] px-1.5 py-0 shrink-0">Escalated</Badge>
                      <span class="text-sm text-foreground truncate min-w-0 basis-full sm:basis-auto">{{ row.title }}</span>
                    </div>
                    <div class="text-xs text-muted-foreground truncate">
                      {{ row.stationName || 'No station' }} · {{ row.assignee || 'Unassigned' }} · {{ row.status }}
                    </div>
                  </div>
                  <Badge variant="outline" class="text-[10px] px-1.5 py-0 shrink-0 hidden sm:inline-flex" :class="PRIORITY_CLASS[row.priority] || PRIORITY_CLASS.Low">{{ row.priority }}</Badge>
                  <span class="text-xs tabular-nums shrink-0 sm:w-28 text-right whitespace-nowrap" :class="SLA_CLASS[sla(row).tone]">{{ sla(row).label }}</span>
                </NuxtLink>
              </li>
            </ul>
            <div v-if="tickets && tickets.counts.open > tickets.attention.length" class="px-4 py-2 border-t border-border text-xs text-muted-foreground">
              {{ tickets.counts.open - tickets.attention.length }} more open
            </div>
          </CardContent>
        </Card>

        <Card class="gap-0 py-0 overflow-hidden" data-testid="ops-stations">
          <CardHeader class="px-4 py-3 border-b border-border">
            <CardTitle class="text-sm font-semibold flex items-center gap-2"><Factory class="w-4 h-4 text-muted-foreground" /> Stations with open issues</CardTitle>
          </CardHeader>
          <CardContent class="p-0">
            <p v-if="!tickets" class="px-4 py-6 text-sm text-muted-foreground">Tickets could not be loaded.</p>
            <p v-else-if="tickets.stations.length === 0" class="px-4 py-6 text-sm text-muted-foreground">No station has an open ticket.</p>
            <ul v-else class="divide-y divide-border">
              <li v-for="s in tickets.stations" :key="s.stationId">
                <NuxtLink :to="stationLink(s.stationId)" class="flex items-center gap-3 px-4 py-2.5 hover:bg-muted/40 transition-colors">
                  <div class="min-w-0 flex-1">
                    <div class="text-sm text-foreground truncate">{{ s.stationName }}</div>
                    <div class="text-xs text-muted-foreground">oldest open {{ formatAgo(s.oldestOpenAt) }}</div>
                  </div>
                  <Badge v-if="s.lineStops" variant="outline" class="text-[10px] px-1.5 py-0 border-rose-500/40 text-rose-600 dark:text-rose-400 bg-rose-500/10">{{ s.lineStops }} stop{{ s.lineStops > 1 ? 's' : '' }}</Badge>
                  <span class="text-sm font-semibold tabular-nums">{{ s.openTickets }}</span>
                </NuxtLink>
              </li>
            </ul>
          </CardContent>
        </Card>
      </div>

      <!-- My work, controllers, spares -->
      <div class="grid grid-cols-1 md:grid-cols-2 xl:grid-cols-3 gap-4">
        <Card v-if="showTickets" class="gap-0 py-0 overflow-hidden" data-testid="ops-mine">
          <CardHeader class="flex flex-row items-center justify-between px-4 py-3 border-b border-border">
            <CardTitle class="text-sm font-semibold flex items-center gap-2"><UserCheck class="w-4 h-4 text-muted-foreground" /> Assigned to me</CardTitle>
            <span v-if="tickets" class="text-xs text-muted-foreground tabular-nums">{{ tickets.counts.assignedToMe }}</span>
          </CardHeader>
          <CardContent class="p-0">
            <p v-if="!tickets" class="px-4 py-6 text-sm text-muted-foreground">Tickets could not be loaded.</p>
            <p v-else-if="tickets.mine.length === 0" class="px-4 py-6 text-sm text-muted-foreground">Nothing open is assigned to you.</p>
            <ul v-else class="divide-y divide-border">
              <li v-for="row in tickets.mine" :key="row.id">
                <NuxtLink :to="ticketLink(row)" class="flex items-center gap-3 px-4 py-2.5 hover:bg-muted/40 transition-colors">
                  <div class="min-w-0 flex-1">
                    <div class="text-sm text-foreground truncate">{{ row.title }}</div>
                    <div class="text-xs text-muted-foreground truncate">{{ row.ticketNumber }} · {{ row.stationName || 'No station' }}</div>
                  </div>
                  <span class="text-xs tabular-nums shrink-0 whitespace-nowrap" :class="SLA_CLASS[sla(row).tone]">{{ sla(row).label }}</span>
                </NuxtLink>
              </li>
            </ul>
            <NuxtLink v-if="tickets && tickets.counts.assignedToMe > tickets.mine.length" :to="myTicketsLink" class="block px-4 py-2 border-t border-border text-xs text-primary hover:underline">
              All {{ tickets.counts.assignedToMe }} of mine
            </NuxtLink>
          </CardContent>
        </Card>

        <Card class="gap-0 py-0 overflow-hidden" data-testid="ops-controllers">
          <CardHeader class="flex flex-row items-center justify-between px-4 py-3 border-b border-border">
            <CardTitle class="text-sm font-semibold flex items-center gap-2"><MonitorOff class="w-4 h-4 text-muted-foreground" /> Controllers not reporting</CardTitle>
            <NuxtLink to="/dashboard/clients" class="text-xs text-primary hover:underline">Client PCs</NuxtLink>
          </CardHeader>
          <CardContent class="p-0">
            <p v-if="!controllers" class="px-4 py-6 text-sm text-muted-foreground">Controllers could not be loaded.</p>
            <p v-else-if="controllers.offlineCount === 0" class="px-4 py-6 text-sm text-muted-foreground">All {{ controllers.total }} controllers reported in the last 5 minutes.</p>
            <ul v-else class="divide-y divide-border">
              <li v-for="c in controllers.offline" :key="c.id">
                <NuxtLink :to="{ path: '/dashboard/clients', query: { selected: c.id } }" class="flex items-center gap-3 px-4 py-2.5 hover:bg-muted/40 transition-colors">
                  <span class="w-2 h-2 rounded-full bg-muted-foreground/40 shrink-0" aria-hidden="true" />
                  <span class="text-sm text-foreground truncate flex-1 font-mono">{{ c.name }}</span>
                  <span class="text-xs text-muted-foreground shrink-0">last seen {{ formatAgo(c.lastSeen) }}</span>
                </NuxtLink>
              </li>
            </ul>
            <div v-if="controllers && controllers.offlineCount > controllers.offline.length" class="px-4 py-2 border-t border-border text-xs text-muted-foreground">
              {{ controllers.offlineCount - controllers.offline.length }} more not reporting
            </div>
          </CardContent>
        </Card>

        <Card v-if="showInventory" class="gap-0 py-0 overflow-hidden" data-testid="ops-spares">
          <CardHeader class="flex flex-row items-center justify-between px-4 py-3 border-b border-border">
            <CardTitle class="text-sm font-semibold flex items-center gap-2"><Package class="w-4 h-4 text-muted-foreground" /> Spares below minimum</CardTitle>
            <NuxtLink to="/dashboard/inventory" class="text-xs text-primary hover:underline">Inventory</NuxtLink>
          </CardHeader>
          <CardContent class="p-0">
            <p v-if="!spares" class="px-4 py-6 text-sm text-muted-foreground">Spares could not be loaded.</p>
            <p v-else-if="spares.items.length === 0" class="px-4 py-6 text-sm text-muted-foreground">Every stocked spare is above its minimum.</p>
            <ul v-else class="divide-y divide-border">
              <li v-for="p in spares.items" :key="p.id">
                <NuxtLink :to="{ path: '/dashboard/inventory', query: { placement: 'all', query: p.identifier } }" class="flex items-center gap-3 px-4 py-2.5 hover:bg-muted/40 transition-colors">
                  <div class="min-w-0 flex-1">
                    <div class="text-sm text-foreground truncate">{{ p.name }}</div>
                    <div class="text-xs text-muted-foreground truncate">{{ p.identifier }}<span v-if="p.location"> · {{ p.location }}</span></div>
                  </div>
                  <Badge variant="outline" class="text-[10px] px-1.5 py-0 shrink-0" :class="p.stockAlertStatus === 'out_of_stock' ? 'border-rose-500/40 text-rose-600 dark:text-rose-400 bg-rose-500/10' : 'border-amber-500/40 text-amber-600 dark:text-amber-400 bg-amber-500/10'">
                    {{ p.stockAlertStatus === 'out_of_stock' ? 'Depleted' : 'Low' }} {{ p.quantity }}/{{ p.minQuantity }}
                  </Badge>
                </NuxtLink>
              </li>
            </ul>
            <div v-if="spares && spares.outOfStock + spares.lowStock > spares.items.length" class="px-4 py-2 border-t border-border text-xs text-muted-foreground">
              {{ spares.outOfStock + spares.lowStock - spares.items.length }} more below minimum
            </div>
          </CardContent>
        </Card>
      </div>

      <!-- Last 7 days -->
      <Card v-if="showTickets && tickets" class="gap-0 py-0 overflow-hidden" data-testid="ops-trend">
        <CardHeader class="px-4 py-3 border-b border-border">
          <CardTitle class="text-sm font-semibold flex items-center gap-2"><TrendingUp class="w-4 h-4 text-muted-foreground" /> Last 7 days</CardTitle>
        </CardHeader>
        <CardContent class="p-4 grid grid-cols-1 lg:grid-cols-4 gap-6">
          <div class="lg:col-span-3 min-w-0">
            <TicketTrendChart :days="tickets.trend" />
          </div>
          <dl class="grid grid-cols-3 lg:grid-cols-1 gap-4 content-start">
            <div>
              <dt class="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground">Mean time to resolve</dt>
              <dd class="text-2xl font-bold tabular-nums">{{ formatMinutes(tickets.meanTimeToResolveMinutes) }}</dd>
            </div>
            <div>
              <dt class="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground">Mean reaction</dt>
              <dd class="text-2xl font-bold tabular-nums">{{ formatMinutes(tickets.meanReactionMinutes) }}</dd>
            </div>
            <div>
              <dt class="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground">Resolved</dt>
              <dd class="text-2xl font-bold tabular-nums">{{ tickets.trend.reduce((n, d) => n + d.resolved, 0) }}</dd>
            </div>
          </dl>
        </CardContent>
      </Card>
    </template>
  </div>
</template>
