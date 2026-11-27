<script setup lang="ts">
import { formatDayLabel } from '~/utils/dateFormat'
import { ticketTitleText } from '~/utils/ticketGeneratedText'
import { apiV1 } from '~/utils/apiV1'
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { AlarmClock, Bot, Grid3x3, OctagonAlert, RefreshCw, Siren, Timer, TrendingDown, User } from 'lucide-vue-next'
import SkeletonStatTiles from '~/components/skeletons/SkeletonStatTiles.vue'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { asFetchError, backendErrorMessage } from '~/utils/fetchError'
import { timeZoneLabel } from '~/utils/timeZones'
import {
  countdown, durationSince, formatMinutes, handoverLabel, irregularDayHours, isAutomaticSource, levelTone, localizedStoredTargetLabel, sourceLabel,
  type EscalationOverview, type TicketEscalationState
} from '~/utils/escalationMatrix'
import { useAppI18n } from '~/composables/useAppI18n'

definePageMeta({ layout: 'shadcn-dashboard' })

/**
 * Escalations now: escalated open tickets in one lane per level, each with the time at its level, the target,
 * the handover and the countdown to the next level of its matrix row; KPIs; and the escalations reached per day
 * and level over the last week. Refreshes every minute; countdowns tick every 15 seconds.
 */
// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()
const overview = ref<EscalationOverview | null>(null)
const error = ref('')
const refreshing = ref(false)
const now = ref(Date.now())
const { showSkeleton, track } = useInitialLoad(() => overview.value !== null)

async function load() {
  refreshing.value = true
  try {
    overview.value = await apiV1<EscalationOverview>('/api/v1/escalations/overview', { query: { days: '7' } })
    error.value = ''
    now.value = Date.now()
  } catch (caught) {
    error.value = backendErrorMessage(asFetchError(caught)?.data, t('escalations.overview.loadFailed'))
  } finally {
    refreshing.value = false
  }
}

let poll: ReturnType<typeof setInterval> | null = null
let tick: ReturnType<typeof setInterval> | null = null
onMounted(() => {
  void track(load())
  poll = setInterval(() => { void load() }, 60_000)
  tick = setInterval(() => { now.value = Date.now() }, 15_000)
})
onBeforeUnmount(() => {
  if (poll) clearInterval(poll)
  if (tick) clearInterval(tick)
})

const lanes = computed(() => (overview.value?.levels ?? []).map(level => ({
  ...level,
  tickets: (overview.value?.active ?? []).filter(ticket => ticket.level === level.level)
    .sort((a, b) => (a.nextDueAt ? new Date(a.nextDueAt).getTime() : Infinity) - (b.nextDueAt ? new Date(b.nextDueAt).getTime() : Infinity))
})))

const kpis = computed(() => {
  const k = overview.value?.kpis
  if (!k) return []
  return [
    { key: 'active', label: t('escalations.overview.kpi.escalatedNow'), value: k.activeTotal, caption: t('escalations.overview.kpi.automaticManual', { automatic: k.activeAutomatic, manual: k.activeManual }), icon: Siren, tone: k.activeTotal ? 'warn' : 'good' },
    { key: 'soon', label: t('escalations.overview.kpi.nextLevelSoon'), value: k.nextLevelWithinHour, caption: k.nextLevelWithinHour ? t('escalations.overview.kpi.actBeforeClimb') : t('escalations.overview.kpi.nothingClimbing'), icon: AlarmClock, tone: k.nextLevelWithinHour ? 'warn' : 'good' },
    { key: 'reached', label: t('escalations.overview.kpi.levelsReached', { days: overview.value?.days ?? 7 }), value: k.reachedInWindow, caption: t('escalations.overview.kpi.closed', { count: k.closedInWindow }), icon: OctagonAlert, tone: 'neutral' },
    { key: 'mttd', label: t('escalations.overview.kpi.meanTimeToDeescalate'), value: k.meanMinutesToDeescalate === null ? '–' : formatMinutes(k.meanMinutesToDeescalate), caption: t('escalations.overview.kpi.fromFirstLevel'), icon: TrendingDown, tone: 'neutral' }
  ]
})

const TONE: Record<string, string> = {
  warn: 'border-amber-500/50',
  good: 'border-border',
  neutral: 'border-border'
}

function next(ticket: TicketEscalationState) {
  if (ticket.suspended) return { text: t('tickets.escalation.panel.heldWhilePending'), overdue: false }
  if (!ticket.nextLevel) return { text: t('escalations.overview.lanes.topLevel'), overdue: false }
  const c = countdown(ticket.nextDueAt, now.value)
  return { text: `L${ticket.nextLevel} ${c.text}`, overdue: c.overdue }
}

// Heat table: one hue, darker with more escalations; every cell also prints its number.
const maxCell = computed(() => Math.max(1, ...(overview.value?.timeline ?? []).flatMap(d => d.perLevel)))
function heatStyle(count: number) {
  if (!count) return {}
  const alpha = 0.18 + 0.62 * (count / maxCell.value)
  return { backgroundColor: `color-mix(in oklab, var(--color-orange-500, #f97316) ${Math.round(alpha * 100)}%, transparent)` }
}
const dayLabel = (iso: string) => formatDayLabel(iso)
const timelineMax = computed(() => Math.max(1, ...(overview.value?.timeline ?? []).map(d => d.automatic + d.manual)))
</script>

<template>
  <div class="space-y-6 pb-12" data-testid="escalations-page">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <div class="min-w-0">
        <h1 class="text-2xl font-bold tracking-tight text-foreground">{{ t('nav.items.escalations') }}</h1>
        <p class="text-sm text-muted-foreground">
          {{ t('escalations.overview.subtitle') }}
          <span v-if="overview?.runnerLastRunAt"> {{ t('escalations.overview.runnerLastRan', { duration: durationSince(overview.runnerLastRunAt, now) }) }}</span>
        </p>
      </div>
      <div class="flex items-center gap-2">
        <span v-if="error && overview" class="text-xs text-amber-700 dark:text-amber-400" role="status">{{ t('escalations.common.staleData', { error }) }}</span>
        <NuxtLink to="/dashboard/escalations/matrix" class="inline-flex items-center gap-1.5 h-8 px-3 rounded-md border border-border text-xs hover:bg-muted/50">
          <Grid3x3 class="size-3.5" /> {{ t('escalations.common.matrix') }}
        </NuxtLink>
        <button type="button" class="inline-flex items-center gap-1.5 h-8 px-3 rounded-md border border-border text-xs text-muted-foreground hover:text-foreground hover:bg-muted/50 cursor-pointer disabled:opacity-50" :disabled="refreshing" @click="load()">
          <RefreshCw class="size-3.5" :class="refreshing ? 'animate-spin' : ''" /> {{ t('common.actions.refresh') }}
        </button>
      </div>
    </div>

    <template v-if="showSkeleton">
      <SkeletonStatTiles :count="4" grid-class="grid-cols-2 xl:grid-cols-4" />
      <SkeletonCardGrid :count="4" grid-class="grid-cols-1 md:grid-cols-2 xl:grid-cols-4" card-class="h-72" />
    </template>

    <div v-else-if="!overview" class="rounded-lg border border-border p-8 text-center text-sm text-muted-foreground" role="alert">
      {{ error || t('escalations.overview.loadFailed') }}
      <button type="button" class="ml-2 text-primary hover:underline cursor-pointer" @click="track(load())">{{ t('common.actions.retry') }}</button>
    </div>

    <template v-else>
      <!-- KPIs -->
      <div class="grid grid-cols-2 xl:grid-cols-4 gap-3" data-testid="escalation-kpis">
        <div v-for="k in kpis" :key="k.key" class="rounded-lg border bg-card p-4 flex flex-col gap-1" :class="TONE[k.tone]" :data-kpi="k.key">
          <div class="flex items-center justify-between gap-2">
            <span class="text-xs font-medium text-muted-foreground leading-tight">{{ k.label }}</span>
            <component :is="k.icon" class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
          </div>
          <span class="text-3xl font-bold tabular-nums leading-tight">{{ k.value }}</span>
          <span class="text-xs text-muted-foreground truncate">{{ k.caption }}</span>
        </div>
      </div>

      <!-- Lanes per level -->
      <section aria-labelledby="lanes-heading" class="space-y-2">
        <h2 id="lanes-heading" class="text-xs font-bold text-muted-foreground">{{ t('escalations.overview.lanes.title') }}</h2>
        <div class="grid gap-3 grid-cols-1 md:grid-cols-2" :class="lanes.length >= 4 ? 'xl:grid-cols-4' : 'xl:grid-cols-3'" data-testid="escalation-lanes">
          <div v-for="lane in lanes" :key="lane.level" class="rounded-lg border border-border bg-muted/30 flex flex-col min-h-40" :data-lane="lane.level">
            <div class="flex items-center gap-2 px-3 py-2.5 border-b border-border">
              <span class="rounded-full border px-2 text-xs font-bold tabular-nums" :class="levelTone(lane.level)">L{{ lane.level }}</span>
              <span class="font-semibold text-sm truncate">{{ lane.name }}</span>
              <span class="ml-auto text-sm font-bold tabular-nums" :aria-label="t('escalations.overview.lanes.ticketCount', { count: lane.tickets.length })">{{ lane.tickets.length }}</span>
            </div>
            <ul class="p-2 space-y-2 flex-1">
              <li v-if="lane.tickets.length === 0" class="py-6 text-center text-xs text-muted-foreground">{{ t('escalations.overview.lanes.empty') }}</li>
              <li v-for="ticket in lane.tickets" :key="ticket.ticketId">
                <NuxtLink :to="`/dashboard/tickets/${ticket.ticketId}`" class="block rounded-lg border border-border bg-card p-3 space-y-1.5 hover:border-foreground/40 transition-colors" :data-ticket="ticket.ticketId">
                  <div class="flex items-start justify-between gap-2">
                    <span class="min-w-0">
                      <span class="block text-2xs font-mono text-muted-foreground">{{ ticket.ticketNumber || ticket.ticketId.slice(0, 8) }}</span>
                      <span class="block text-sm font-semibold leading-snug line-clamp-2">{{ ticketTitleText(ticket) }}</span>
                    </span>
                    <span v-if="ticket.isLineStop" class="shrink-0 rounded bg-destructive/10 px-1.5 py-0.5 text-xs font-bold text-destructive">{{ t('tickets.escalation.row.LineStop') }}</span>
                    <span v-else class="shrink-0 rounded bg-muted px-1.5 py-0.5 text-xs font-semibold">{{ tEnum('tickets.priority', ticket.priority) }}</span>
                  </div>
                  <p v-if="ticket.stationName" class="text-xs text-muted-foreground truncate">{{ ticket.stationName }}</p>
                  <p class="text-xs"><span class="text-muted-foreground">{{ t('escalations.overview.lanes.to') }}</span> {{ localizedStoredTargetLabel(ticket.target) || '—' }} · {{ handoverLabel(ticket.handover) }}</p>
                  <div class="flex flex-wrap items-center gap-x-3 gap-y-1 text-2xs text-muted-foreground">
                    <span class="inline-flex items-center gap-1" :title="sourceLabel(ticket.source || 'Manual')">
                      <component :is="isAutomaticSource(ticket.source) ? Bot : User" class="size-3" aria-hidden="true" />{{ isAutomaticSource(ticket.source) ? t('escalations.overview.lanes.auto') : t('escalations.overview.lanes.manual') }}
                    </span>
                    <span class="inline-flex items-center gap-1"><Timer class="size-3" aria-hidden="true" />{{ t('escalations.overview.lanes.atLevel', { duration: durationSince(ticket.levelReachedAt, now) }) }}</span>
                    <span class="inline-flex items-center gap-1 font-medium" :class="next(ticket).overdue ? 'text-destructive' : 'text-foreground'" data-testid="next-level">
                      <AlarmClock class="size-3" aria-hidden="true" />{{ next(ticket).text }}
                    </span>
                  </div>
                </NuxtLink>
              </li>
            </ul>
          </div>
        </div>
      </section>

      <!-- Last days: per day and level -->
      <section aria-labelledby="timeline-heading" class="rounded-lg border border-border bg-card p-4 space-y-3">
        <div class="flex flex-wrap items-baseline justify-between gap-2">
          <h2 id="timeline-heading" class="text-sm font-semibold">{{ t('escalations.overview.timeline.title', { count: overview.days }) }}</h2>
          <p class="text-xs text-muted-foreground" data-testid="escalation-timeline-zone">{{ t('escalations.overview.timeline.zone', { zone: timeZoneLabel(overview.timeZone) }) }}</p>
        </div>
        <div class="overflow-x-auto">
          <table class="w-full text-xs tabular-nums" data-testid="escalation-heat">
            <thead>
              <tr class="text-muted-foreground">
                <th scope="col" class="py-1 pr-3 text-left font-medium">{{ t('escalations.overview.timeline.day') }}</th>
                <th v-for="l in overview.levels" :key="l.level" scope="col" class="px-1 py-1 font-medium min-w-14" :title="l.name">L{{ l.level }}</th>
                <th scope="col" class="pl-3 py-1 text-left font-medium min-w-40">{{ t('escalations.overview.timeline.automaticManual') }}</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="day in overview.timeline" :key="day.date">
                <th scope="row" class="py-0.5 pr-3 text-left font-normal text-muted-foreground whitespace-nowrap">{{ dayLabel(day.date) }}<span v-if="irregularDayHours(day)" class="ml-1 text-xs" :title="t('escalations.overview.timeline.dstChange')"> · {{ t('escalations.overview.timeline.hours', { count: irregularDayHours(day) }) }}</span></th>
                <td v-for="(count, i) in day.perLevel" :key="i" class="p-0.5">
                  <span class="flex h-7 items-center justify-center rounded-md border border-border/60" :class="count ? 'font-semibold text-foreground' : 'text-muted-foreground/60'" :style="heatStyle(count)" :title="`${dayLabel(day.date)}: ${count} × L${i + 1}`">{{ count }}</span>
                </td>
                <td class="pl-3">
                  <div class="flex items-center gap-2">
                    <div class="flex h-2.5 w-28 overflow-hidden rounded-full bg-muted" aria-hidden="true">
                      <span class="h-full bg-orange-500 dark:bg-orange-400" :style="{ width: `${(day.automatic / timelineMax) * 100}%` }" />
                      <span class="h-full bg-slate-400 dark:bg-slate-500 border-l-2 border-card" :style="{ width: `${(day.manual / timelineMax) * 100}%` }" />
                    </div>
                    <span>{{ day.automatic }} / {{ day.manual }}</span>
                  </div>
                </td>
              </tr>
            </tbody>
          </table>
        </div>
        <p class="flex items-center gap-3 text-2xs text-muted-foreground">
          <span class="inline-flex items-center gap-1"><span class="size-2.5 rounded-sm bg-orange-500 dark:bg-orange-400" /> {{ t('escalations.overview.timeline.legendAutomatic') }}</span>
          <span class="inline-flex items-center gap-1"><span class="size-2.5 rounded-sm bg-slate-400 dark:bg-slate-500" /> {{ t('escalations.overview.timeline.legendManual') }}</span>
        </p>
      </section>
    </template>
  </div>
</template>
