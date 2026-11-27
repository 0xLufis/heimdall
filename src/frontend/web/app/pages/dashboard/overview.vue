<script setup lang="ts">
import { onReconnectRefresh } from '~/composables/useConnectivity'
import { formatDayLabel, formatTime } from '~/utils/dateFormat'
import { controllerPath } from '~/utils/entityLinks'
import { computed, onMounted, onUnmounted, ref } from 'vue'
import {
  AlertOctagon, AlarmClock, UserX, CheckCheck, Ticket, MonitorOff, Pin, ExternalLink,
  ArrowRight, Factory, Package, UserCheck, TrendingUp, RefreshCw, AlertTriangle
} from 'lucide-vue-next'
import { useAuthSession } from '~/composables/useAuthSession'
import { useFeatureFlags } from '~/composables/useFeatureFlags'
import { useOpsDashboard } from '~/composables/useOpsDashboard'
import { useTelemetryMetrics } from '~/composables/useTelemetryMetrics'
import type { PinnedTelemetryWidget } from '~/types/telemetryMetrics'
import type { DashboardTicketRow } from '~/types/dashboard'
import { formatAgo, formatMinuteSpan, slaState, type SlaTone } from '~/utils/dashboardFormat'
import { ticketStatus } from '~/utils/stationStatus'
import { Badge } from '~/components/ui/badge'
import { Card, CardHeader, CardTitle, CardContent } from '~/components/ui/card'
import TicketTrendChart from '~/components/dashboard/TicketTrendChart.vue'
import SkeletonStatTiles from '~/components/skeletons/SkeletonStatTiles.vue'
import SkeletonPanes from '~/components/skeletons/SkeletonPanes.vue'
import PinnedTelemetryWidgets from '~/components/dashboard/PinnedTelemetryWidgets.vue'
import DynamicUiExtensions from '~/components/lua/DynamicUiExtensions.vue'
import { useAppI18n } from '~/composables/useAppI18n'

definePageMeta({
  layout: 'shadcn-dashboard',
  alias: ['/dashboard']
})

/**
 * Operations dashboard: what needs attention now (line stops, SLA breaches, unassigned work, silent
 * controllers, spares below minimum) and how the last week went. Everything comes from the caller's own
 * data (`GET /api/dashboard/summary`); every tile and row links to where the work is done.
 */
// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()
const { user } = useAuthSession()
const { isModuleEnabled } = useFeatureFlags()
const showTickets = computed(() => isModuleEnabled('ticketing'))
const showInventory = computed(() => isModuleEnabled('inventory'))

const { summary, error, refreshing, showSkeleton, refresh } = useOpsDashboard()
onReconnectRefresh(() => refresh())
const tickets = computed(() => summary.value?.tickets ?? null)
const controllers = computed(() => summary.value?.controllers ?? null)
const spares = computed(() => summary.value?.spares ?? null)

const updatedAt = computed(() => summary.value ? formatTime(summary.value.generatedAt) : '')
const today = ref('')
onMounted(() => { today.value = formatDayLabel(new Date()) })

type Tone = 'critical' | 'warning' | 'neutral' | 'good'
interface Kpi { key: string; label: string; value: number | string; caption: string; tone: Tone; icon: unknown; to: string }

const kpis = computed<Kpi[]>(() => {
  const list: Kpi[] = []
  const c = tickets.value?.counts
  if (showTickets.value && c) {
    list.push(
      { key: 'line-stops', label: t('dashboard.kpi.lineStops'), value: c.lineStops, caption: c.lineStops ? t('dashboard.kpi.productionHalted') : t('dashboard.kpi.noLineStopped'), tone: c.lineStops ? 'critical' : 'good', icon: AlertOctagon, to: '/dashboard/tickets' },
      { key: 'sla-breached', label: t('dashboard.kpi.slaBreached'), value: c.slaBreached, caption: c.slaDueSoon ? t('dashboard.kpi.dueWithinHour', { count: c.slaDueSoon }) : t('dashboard.kpi.noneDueWithinHour'), tone: c.slaBreached ? 'critical' : c.slaDueSoon ? 'warning' : 'good', icon: AlarmClock, to: '/dashboard/tickets' },
      { key: 'open', label: t('dashboard.kpi.openTickets'), value: c.open, caption: c.escalated ? t('dashboard.kpi.escalated', { count: c.escalated }) : t('dashboard.kpi.noneEscalated'), tone: 'neutral', icon: Ticket, to: '/dashboard/tickets' },
      { key: 'unassigned', label: t('dashboard.kpi.unassigned'), value: c.unassigned, caption: c.unassigned ? t('dashboard.kpi.waitingForTechnician') : t('dashboard.kpi.allAssigned'), tone: c.unassigned ? 'warning' : 'good', icon: UserX, to: '/dashboard/tickets' },
      { key: 'awaiting-close', label: t('dashboard.kpi.awaitingClose'), value: c.awaitingClose, caption: t('dashboard.kpi.resolvedNotClosed'), tone: 'neutral', icon: CheckCheck, to: '/dashboard/tickets' }
    )
  }
  const k = controllers.value
  if (k) {
    list.push({ key: 'controllers-offline', label: t('dashboard.kpi.controllersOffline'), value: k.offlineCount, caption: t('dashboard.kpi.reporting', { online: k.online, total: k.total }), tone: k.offlineCount ? 'warning' : 'good', icon: MonitorOff, to: '/dashboard/clients' })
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

// Pinned telemetry (pinned on the telemetry page, Live tab; kept per browser). The tiles show the stations' current
// values; their component subscribes to the station telemetry only while something is pinned.
const { getPinnedWidgets, unpinFromOverview } = useTelemetryMetrics()
const pinnedTelemetry = ref<PinnedTelemetryWidget[]>([])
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
        <h1 class="text-2xl font-bold tracking-tight text-foreground">{{ t('nav.items.dashboard') }}</h1>
        <p class="text-sm text-muted-foreground">
          <span v-if="today">{{ today }}</span>
          <span v-if="updatedAt"> · {{ t('dashboard.page.updated', { time: updatedAt }) }}</span>
        </p>
      </div>
      <div class="flex items-center gap-2">
        <span v-if="error && summary" class="text-xs text-amber-600 dark:text-amber-400 flex items-center gap-1" role="status">
          <AlertTriangle class="w-3.5 h-3.5" /> {{ t('dashboard.page.staleData', { error }) }}
        </span>
        <button
          type="button"
          class="inline-flex items-center gap-1.5 h-8 px-3 rounded-md border border-border text-xs text-muted-foreground hover:text-foreground hover:bg-muted/50 cursor-pointer disabled:opacity-50"
          :disabled="refreshing"
          @click="refresh()"
        >
          <RefreshCw class="w-3.5 h-3.5" :class="refreshing ? 'animate-spin' : ''" />
          {{ t('common.actions.refresh') }}
        </button>
      </div>
    </div>

    <!-- Lua UI extensions registered for the dashboard target (ui.register_banner's default) -->
    <DynamicUiExtensions zone="DashboardOverview" />

    <template v-if="showSkeleton">
      <SkeletonStatTiles :count="6" grid-class="grid-cols-2 md:grid-cols-3 xl:grid-cols-6" />
      <SkeletonPanes layout="detail" />
    </template>

    <div v-else-if="!summary" class="rounded-lg border border-border p-8 text-center text-sm text-muted-foreground" role="alert">
      {{ error || t('dashboard.page.loadFailed') }}
      <button type="button" class="ml-2 text-primary hover:underline cursor-pointer" @click="refresh()">{{ t('common.actions.retry') }}</button>
    </div>

    <template v-else>
      <!-- KPI tiles: each is a link to where the work is done -->
      <div class="grid grid-cols-2 md:grid-cols-3 xl:grid-cols-6 gap-3" data-testid="ops-kpis">
        <NuxtLink
          v-for="k in kpis"
          :key="k.key"
          :to="k.to"
          :data-kpi="k.key"
          class="group rounded-lg border bg-card p-4 flex flex-col gap-1 hover:bg-muted/40 transition-colors"
          :class="TONE_CLASS[k.tone].tile"
        >
          <div class="flex items-center justify-between gap-2">
            <span class="text-xs font-medium text-muted-foreground leading-tight line-clamp-2">{{ k.label }}</span>
            <component :is="k.icon" class="w-4 h-4 shrink-0" :class="TONE_CLASS[k.tone].icon" aria-hidden="true" />
          </div>
          <span class="text-3xl font-bold tabular-nums leading-tight" :class="TONE_CLASS[k.tone].value">{{ k.value }}</span>
          <span class="text-xs text-muted-foreground line-clamp-2" :title="k.caption">{{ k.caption }}</span>
        </NuxtLink>
      </div>

      <!-- Pinned telemetry -->
      <div class="space-y-2" data-testid="ops-pinned">
        <div class="flex items-center justify-between">
          <h2 class="text-xs font-bold text-muted-foreground flex items-center gap-2">
            <Pin class="w-3.5 h-3.5" /> {{ t('dashboard.pinned.title') }}
          </h2>
          <NuxtLink to="/dashboard/telemetry?tab=live" class="text-xs text-primary hover:underline flex items-center gap-1">
            {{ t('dashboard.pinned.hub') }} <ExternalLink class="w-3 h-3" />
          </NuxtLink>
        </div>
        <PinnedTelemetryWidgets v-if="pinnedTelemetry.length > 0" :pins="pinnedTelemetry" @unpin="unpinFromOverview" />
        <p v-else class="rounded-lg border border-dashed border-border px-4 py-3 text-xs text-muted-foreground" data-testid="pinned-empty">
          {{ t('dashboard.pinned.emptyBefore') }} <NuxtLink to="/dashboard/telemetry?tab=live" class="text-primary hover:underline">{{ t('dashboard.pinned.emptyLink') }}</NuxtLink>{{ t('dashboard.pinned.emptyAfter') }}
        </p>
      </div>

      <!-- Needs attention + stations -->
      <div v-if="showTickets" class="grid grid-cols-1 lg:grid-cols-3 gap-4">
        <Card class="lg:col-span-2 gap-0 py-0 overflow-hidden" data-testid="ops-attention">
          <CardHeader class="flex flex-row items-center justify-between px-4 py-3 border-b border-border">
            <CardTitle class="text-sm font-semibold flex items-center gap-2">
              <AlertOctagon class="w-4 h-4 text-muted-foreground" /> {{ t('dashboard.attention.title') }}
            </CardTitle>
            <NuxtLink to="/dashboard/tickets" class="text-xs text-primary hover:underline flex items-center gap-1">{{ t('dashboard.attention.allTickets') }} <ArrowRight class="w-3 h-3" /></NuxtLink>
          </CardHeader>
          <CardContent class="p-0">
            <p v-if="!tickets" class="px-4 py-6 text-sm text-muted-foreground">{{ t('dashboard.attention.ticketsLoadFailed') }}</p>
            <p v-else-if="tickets.attention.length === 0" class="px-4 py-6 text-sm text-muted-foreground">{{ t('dashboard.attention.empty') }}</p>
            <ul v-else class="divide-y divide-border">
              <li v-for="row in tickets.attention" :key="row.id">
                <NuxtLink :to="ticketLink(row)" class="flex items-center gap-3 px-4 py-2.5 hover:bg-muted/40 transition-colors" data-testid="attention-row">
                  <span class="w-1 self-stretch rounded-full shrink-0" :class="row.isLineStop ? 'bg-rose-500' : sla(row).tone === 'breached' ? 'bg-rose-500/50' : 'bg-transparent'" aria-hidden="true" />
                  <div class="min-w-0 flex-1">
                    <div class="flex flex-wrap sm:flex-nowrap items-center gap-x-2 gap-y-0.5 min-w-0">
                      <span class="font-mono text-2xs text-muted-foreground shrink-0">{{ row.ticketNumber }}</span>
                      <Badge v-if="row.isLineStop" variant="outline" class="text-2xs px-1.5 py-0 border-rose-500/40 text-rose-600 dark:text-rose-400 bg-rose-500/10 shrink-0">{{ t('dashboard.attention.lineStop') }}</Badge>
                      <Badge v-if="row.isEscalated" variant="outline" class="text-2xs px-1.5 py-0 shrink-0">{{ t('dashboard.attention.escalated') }}</Badge>
                      <span class="text-sm text-foreground truncate min-w-0 basis-full sm:basis-auto">{{ row.title }}</span>
                    </div>
                    <div class="text-xs text-muted-foreground truncate">
                      {{ row.stationName || t('dashboard.attention.noStation') }} · {{ row.assignee || t('dashboard.attention.unassigned') }} · {{ ticketStatus(row.status).label }}
                    </div>
                  </div>
                  <Badge variant="outline" class="text-2xs px-1.5 py-0 shrink-0 hidden sm:inline-flex" :class="PRIORITY_CLASS[row.priority] || PRIORITY_CLASS.Low">{{ tEnum('tickets.priority', row.priority) }}</Badge>
                  <span class="text-xs tabular-nums shrink-0 sm:w-28 text-right whitespace-nowrap" :class="SLA_CLASS[sla(row).tone]">{{ sla(row).label }}</span>
                </NuxtLink>
              </li>
            </ul>
            <div v-if="tickets && tickets.counts.open > tickets.attention.length" class="px-4 py-2 border-t border-border text-xs text-muted-foreground">
              {{ t('dashboard.attention.moreOpen', { count: tickets.counts.open - tickets.attention.length }) }}
            </div>
          </CardContent>
        </Card>

        <Card class="gap-0 py-0 overflow-hidden" data-testid="ops-stations">
          <CardHeader class="px-4 py-3 border-b border-border">
            <CardTitle class="text-sm font-semibold flex items-center gap-2"><Factory class="w-4 h-4 text-muted-foreground" /> {{ t('dashboard.stations.title') }}</CardTitle>
          </CardHeader>
          <CardContent class="p-0">
            <p v-if="!tickets" class="px-4 py-6 text-sm text-muted-foreground">{{ t('dashboard.attention.ticketsLoadFailed') }}</p>
            <p v-else-if="tickets.stations.length === 0" class="px-4 py-6 text-sm text-muted-foreground">{{ t('dashboard.stations.empty') }}</p>
            <ul v-else class="divide-y divide-border">
              <li v-for="s in tickets.stations" :key="s.stationId">
                <NuxtLink :to="stationLink(s.stationId)" class="flex items-center gap-3 px-4 py-2.5 hover:bg-muted/40 transition-colors">
                  <div class="min-w-0 flex-1">
                    <div class="text-sm text-foreground truncate">{{ s.stationName }}</div>
                    <div class="text-xs text-muted-foreground">{{ t('dashboard.stations.oldestOpen', { ago: formatAgo(s.oldestOpenAt) }) }}</div>
                  </div>
                  <Badge v-if="s.lineStops" variant="outline" class="text-2xs px-1.5 py-0 border-rose-500/40 text-rose-600 dark:text-rose-400 bg-rose-500/10">{{ t('dashboard.stations.stops', { count: s.lineStops }) }}</Badge>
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
            <CardTitle class="text-sm font-semibold flex items-center gap-2"><UserCheck class="w-4 h-4 text-muted-foreground" /> {{ t('dashboard.mine.title') }}</CardTitle>
            <span v-if="tickets" class="text-xs text-muted-foreground tabular-nums">{{ tickets.counts.assignedToMe }}</span>
          </CardHeader>
          <CardContent class="p-0">
            <p v-if="!tickets" class="px-4 py-6 text-sm text-muted-foreground">{{ t('dashboard.attention.ticketsLoadFailed') }}</p>
            <p v-else-if="tickets.mine.length === 0" class="px-4 py-6 text-sm text-muted-foreground">{{ t('dashboard.mine.empty') }}</p>
            <ul v-else class="divide-y divide-border">
              <li v-for="row in tickets.mine" :key="row.id">
                <NuxtLink :to="ticketLink(row)" class="flex items-center gap-3 px-4 py-2.5 hover:bg-muted/40 transition-colors">
                  <div class="min-w-0 flex-1">
                    <div class="text-sm text-foreground truncate">{{ row.title }}</div>
                    <div class="text-xs text-muted-foreground truncate">{{ row.ticketNumber }} · {{ row.stationName || t('dashboard.attention.noStation') }}</div>
                  </div>
                  <span class="text-xs tabular-nums shrink-0 whitespace-nowrap" :class="SLA_CLASS[sla(row).tone]">{{ sla(row).label }}</span>
                </NuxtLink>
              </li>
            </ul>
            <NuxtLink v-if="tickets && tickets.counts.assignedToMe > tickets.mine.length" :to="myTicketsLink" class="block px-4 py-2 border-t border-border text-xs text-primary hover:underline">
              {{ t('dashboard.mine.all', { count: tickets.counts.assignedToMe }) }}
            </NuxtLink>
          </CardContent>
        </Card>

        <Card class="gap-0 py-0 overflow-hidden" data-testid="ops-controllers">
          <CardHeader class="flex flex-row items-center justify-between px-4 py-3 border-b border-border">
            <CardTitle class="text-sm font-semibold flex items-center gap-2"><MonitorOff class="w-4 h-4 text-muted-foreground" /> {{ t('dashboard.controllers.title') }}</CardTitle>
            <NuxtLink to="/dashboard/clients" class="text-xs text-primary hover:underline">{{ t('nav.items.clientPcs') }}</NuxtLink>
          </CardHeader>
          <CardContent class="p-0">
            <p v-if="!controllers" class="px-4 py-6 text-sm text-muted-foreground">{{ t('dashboard.controllers.loadFailed') }}</p>
            <p v-else-if="controllers.offlineCount === 0" class="px-4 py-6 text-sm text-muted-foreground">{{ t('dashboard.controllers.allReporting', { count: controllers.total }) }}</p>
            <ul v-else class="divide-y divide-border">
              <li v-for="c in controllers.offline" :key="c.id">
                <NuxtLink :to="controllerPath(c.id)" class="flex items-center gap-3 px-4 py-2.5 hover:bg-muted/40 transition-colors">
                  <span class="w-2 h-2 rounded-full bg-muted-foreground/40 shrink-0" aria-hidden="true" />
                  <span class="text-sm text-foreground truncate flex-1 font-mono">{{ c.name }}</span>
                  <span class="text-xs text-muted-foreground shrink-0">{{ t('dashboard.controllers.lastSeen', { ago: formatAgo(c.lastSeen) }) }}</span>
                </NuxtLink>
              </li>
            </ul>
            <div v-if="controllers && controllers.offlineCount > controllers.offline.length" class="px-4 py-2 border-t border-border text-xs text-muted-foreground">
              {{ t('dashboard.controllers.moreNotReporting', { count: controllers.offlineCount - controllers.offline.length }) }}
            </div>
          </CardContent>
        </Card>

        <Card v-if="showInventory" class="gap-0 py-0 overflow-hidden" data-testid="ops-spares">
          <CardHeader class="flex flex-row items-center justify-between px-4 py-3 border-b border-border">
            <CardTitle class="text-sm font-semibold flex items-center gap-2"><Package class="w-4 h-4 text-muted-foreground" /> {{ t('dashboard.spares.title') }}</CardTitle>
            <NuxtLink to="/dashboard/inventory" class="text-xs text-primary hover:underline">{{ t('nav.items.inventory') }}</NuxtLink>
          </CardHeader>
          <CardContent class="p-0">
            <p v-if="!spares" class="px-4 py-6 text-sm text-muted-foreground">{{ t('dashboard.spares.loadFailed') }}</p>
            <p v-else-if="spares.items.length === 0" class="px-4 py-6 text-sm text-muted-foreground">{{ t('dashboard.spares.empty') }}</p>
            <ul v-else class="divide-y divide-border">
              <li v-for="p in spares.items" :key="p.id">
                <NuxtLink :to="{ path: '/dashboard/inventory', query: { placement: 'all', query: p.identifier } }" class="flex items-center gap-3 px-4 py-2.5 hover:bg-muted/40 transition-colors">
                  <div class="min-w-0 flex-1">
                    <div class="text-sm text-foreground truncate">{{ p.name }}</div>
                    <div class="text-xs text-muted-foreground truncate">{{ p.identifier }}<span v-if="p.location"> · {{ p.location }}</span></div>
                  </div>
                  <Badge variant="outline" class="text-2xs px-1.5 py-0 shrink-0" :class="p.stockAlertStatus === 'out_of_stock' ? 'border-rose-500/40 text-rose-600 dark:text-rose-400 bg-rose-500/10' : 'border-amber-500/40 text-amber-600 dark:text-amber-400 bg-amber-500/10'">
                    {{ p.stockAlertStatus === 'out_of_stock' ? t('dashboard.spares.depleted') : t('dashboard.spares.low') }} {{ p.quantity }}/{{ p.minQuantity }}
                  </Badge>
                </NuxtLink>
              </li>
            </ul>
            <div v-if="spares && spares.outOfStock + spares.lowStock > spares.items.length" class="px-4 py-2 border-t border-border text-xs text-muted-foreground">
              {{ t('dashboard.spares.moreBelowMinimum', { count: spares.outOfStock + spares.lowStock - spares.items.length }) }}
            </div>
          </CardContent>
        </Card>
      </div>

      <!-- Last 7 days -->
      <Card v-if="showTickets && tickets" class="gap-0 py-0 overflow-hidden" data-testid="ops-trend">
        <CardHeader class="px-4 py-3 border-b border-border">
          <CardTitle class="text-sm font-semibold flex items-center gap-2"><TrendingUp class="w-4 h-4 text-muted-foreground" /> {{ t('dashboard.trend.title') }}</CardTitle>
        </CardHeader>
        <CardContent class="p-4 grid grid-cols-1 lg:grid-cols-4 gap-6">
          <div class="lg:col-span-3 min-w-0">
            <TicketTrendChart :days="tickets.trend" :time-zone="tickets.timeZone" />
          </div>
          <dl class="grid grid-cols-3 lg:grid-cols-1 gap-4 content-start">
            <div>
              <dt class="text-xs font-medium text-muted-foreground">{{ t('dashboard.trend.meanTimeToResolve') }}</dt>
              <dd class="text-xl sm:text-2xl font-bold tabular-nums whitespace-nowrap">{{ formatMinuteSpan(tickets.meanTimeToResolveMinutes) }}</dd>
            </div>
            <div>
              <dt class="text-xs font-medium text-muted-foreground">{{ t('dashboard.trend.meanReaction') }}</dt>
              <dd class="text-xl sm:text-2xl font-bold tabular-nums whitespace-nowrap">{{ formatMinuteSpan(tickets.meanReactionMinutes) }}</dd>
            </div>
            <div>
              <dt class="text-xs font-medium text-muted-foreground">{{ t('dashboard.trend.resolved') }}</dt>
              <dd class="text-2xl font-bold tabular-nums">{{ tickets.trend.reduce((n, d) => n + d.resolved, 0) }}</dd>
            </div>
          </dl>
        </CardContent>
      </Card>
    </template>
  </div>
</template>
