<script setup lang="ts">
import { apiV1, apiV1Url } from '~/utils/apiV1'
import { formatDateTime } from '~/utils/dateFormat'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { AlarmClock, Bot, Check, ChevronDown, Grid3x3, PauseCircle, ShieldAlert, ShieldCheck, User } from 'lucide-vue-next'
import { toast } from 'vue-sonner'
import { Skeleton } from '~/components/ui/skeleton'
import EscalationLadder from '~/components/escalations/EscalationLadder.vue'
import TicketEscalateDialog from '~/components/escalations/TicketEscalateDialog.vue'
import { asFetchError, backendErrorMessage } from '~/utils/fetchError'
import {
  HANDOVER_LABELS, ROW_LABELS, SOURCE_LABELS, acknowledgementText, countdown, durationSince, escalationActorLabel, formatMinutes, isAutomaticSource, levelTone,
  type HandoverMode, type RowKey, type TicketEscalationState
} from '~/utils/escalationMatrix'

/**
 * A ticket's escalation on its page: the ladder of its matrix row to scale (levels reached with their times,
 * the current one ringed, "now"), the next level with a live countdown, the target of each level resolved to
 * people, the history, and the acknowledge / escalate / de-escalate actions. *Acknowledge* records that the caller has
 * seen the current level (`POST /api/v1/tickets/{id}/escalation/acknowledge`); it stops neither the SLA clock nor the
 * next level, and a higher level is unacknowledged again.
 */
const props = withDefaults(defineProps<{
  ticketId: string
  /** Changes of the ticket that move its escalation (status, priority, line stop) trigger a reload. */
  revision?: string
  canAct?: boolean
}>(), { revision: '', canAct: true })

const emit = defineEmits<{ changed: [] }>()

const state = ref<TicketEscalationState | null>(null)
const error = ref('')
const now = ref(Date.now())
const dialogOpen = ref(false)
const historyOpen = ref(false)
const busy = ref(false)

async function load() {
  try {
    state.value = await apiV1<TicketEscalationState>(`/api/v1/escalations/tickets/${props.ticketId}`)
    error.value = ''
  } catch (caught) {
    error.value = backendErrorMessage(asFetchError(caught)?.data, 'The escalation could not be loaded.')
  }
}

let tick: ReturnType<typeof setInterval> | null = null
let poll: ReturnType<typeof setInterval> | null = null
onMounted(() => {
  void load()
  tick = setInterval(() => { now.value = Date.now() }, 5_000)
  poll = setInterval(() => { void load() }, 60_000)
})
onBeforeUnmount(() => {
  if (tick) clearInterval(tick)
  if (poll) clearInterval(poll)
})
watch(() => [props.ticketId, props.revision], () => { void load() })

const steps = computed(() => (state.value?.ladder ?? []).filter(s => s.enabled).map(s => ({
  level: s.level, levelId: s.levelId, name: s.name, minutes: s.thresholdMinutes, reached: s.reached, current: s.current
})))
const next = computed(() => state.value?.nextDueAt ? countdown(state.value.nextDueAt, now.value) : null)
const visibleLadder = computed(() => (state.value?.ladder ?? []).filter(s => s.enabled || s.reached))

async function deescalate() {
  busy.value = true
  try {
    state.value = await apiV1<TicketEscalationState>(`/api/v1/escalations/tickets/${props.ticketId}/deescalate`, { method: 'POST', body: {} })
    toast.success('Escalation closed. The matrix raises it again only when the next level is due.')
    emit('changed')
  } catch (caught) {
    toast.error(backendErrorMessage(asFetchError(caught)?.data, 'The escalation could not be closed.'))
  } finally {
    busy.value = false
  }
}

const canAcknowledge = computed(() => !!state.value && state.value.isEscalated && !state.value.resolved && !state.value.acknowledged)
const acknowledgedText = computed(() => state.value?.isEscalated && state.value.acknowledged
  ? acknowledgementText(state.value.acknowledgedBy, state.value.acknowledgedAt, now.value)
  : '')

async function acknowledge() {
  busy.value = true
  try {
    await apiV1(apiV1Url`tickets/${props.ticketId}/escalation/acknowledge`, { method: 'POST' })
    await load()
    toast.success('Escalation acknowledged. The next level still follows the matrix.')
    emit('changed')
  } catch (caught) {
    toast.error(backendErrorMessage(asFetchError(caught)?.data, 'The escalation could not be acknowledged.'))
  } finally {
    busy.value = false
  }
}

function onEscalated(next: TicketEscalationState) {
  state.value = next
  emit('changed')
}

function openEscalate() {
  dialogOpen.value = true
}
defineExpose({ openEscalate, reload: load })

const when = (iso: string | null | undefined) => iso ? formatDateTime(iso) : ''
const ACTION_LABEL: Record<string, string> = { Escalated: 'Escalated', Deescalated: 'De-escalated', Closed: 'Closed (ticket resolved)' }
</script>

<template>
  <section
    class="rounded-lg border p-4 space-y-3"
    :class="state?.isEscalated ? 'border-orange-500/50 bg-orange-500/5' : 'border-border bg-card'"
    aria-labelledby="ticket-escalation-heading"
    data-testid="ticket-escalation-panel"
  >
    <div class="flex flex-wrap items-center gap-x-3 gap-y-2">
      <h2 id="ticket-escalation-heading" class="text-sm font-semibold flex items-center gap-1.5">
        <component :is="state?.isEscalated ? ShieldAlert : ShieldCheck" class="size-4" :class="state?.isEscalated ? 'text-orange-600 dark:text-orange-400' : 'text-muted-foreground'" aria-hidden="true" />
        Escalation
      </h2>
      <template v-if="state">
        <span v-if="state.isEscalated" class="inline-flex items-center gap-1.5 text-sm" data-testid="escalation-current">
          <span class="rounded-full border px-1.5 text-xs font-bold" :class="levelTone(state.level)">L{{ state.level }}</span>
          <strong>{{ state.levelName }}</strong>
          <span class="text-muted-foreground">for {{ durationSince(state.levelReachedAt, now) }} · {{ state.target }} · {{ HANDOVER_LABELS[state.handover as HandoverMode] ?? state.handover }}</span>
          <span class="inline-flex items-center gap-1 text-xs text-muted-foreground">
            <component :is="isAutomaticSource(state.source) ? Bot : User" class="size-3" aria-hidden="true" />{{ SOURCE_LABELS[state.source ?? ''] ?? 'Manual' }}
          </span>
        </span>
        <span v-else class="text-sm text-muted-foreground">
          {{ state.resolved ? 'Resolved – no further escalation' : state.level > 0 ? `Not escalated (closed at L${state.level})` : 'Not escalated' }}
        </span>
        <span class="text-xs text-muted-foreground">· row {{ ROW_LABELS[state.rowKey as RowKey] ?? state.rowKey }}</span>
        <span v-if="state.suspended" class="inline-flex items-center gap-1 text-xs text-muted-foreground"><PauseCircle class="size-3.5" /> held while Pending</span>
        <span v-else-if="state.nextLevel && next" class="inline-flex items-center gap-1 text-xs font-medium" :class="next.overdue ? 'text-destructive' : 'text-foreground'" data-testid="escalation-next">
          <AlarmClock class="size-3.5" aria-hidden="true" /> L{{ state.nextLevel }} {{ state.nextLevelName }} {{ next.text }} → {{ state.nextTarget }}
        </span>
        <div class="ml-auto flex items-center gap-2">
          <NuxtLink to="/dashboard/escalations/matrix" class="inline-flex items-center gap-1 text-xs text-muted-foreground hover:text-foreground"><Grid3x3 class="size-3.5" /> Matrix</NuxtLink>
          <button v-if="canAct && canAcknowledge" type="button" class="h-8 px-3 rounded-md border border-orange-600 text-orange-700 dark:text-orange-300 text-xs font-semibold hover:bg-orange-500/10 cursor-pointer disabled:opacity-50" :disabled="busy" data-testid="acknowledge-escalation" @click="acknowledge">Acknowledge</button>
          <button v-if="canAct && state.isEscalated" type="button" class="h-8 px-3 rounded-md border border-border text-xs hover:bg-muted cursor-pointer disabled:opacity-50" :disabled="busy" data-testid="deescalate" @click="deescalate">De-escalate</button>
          <button v-if="canAct && !state.resolved" type="button" class="h-8 px-3 rounded-md bg-orange-600 text-white text-xs font-semibold hover:bg-orange-700 cursor-pointer" data-testid="escalate" @click="openEscalate">
            {{ state.isEscalated ? 'Escalate further' : 'Escalate' }}
          </button>
        </div>
      </template>
    </div>

    <p v-if="error && !state" class="text-xs text-muted-foreground" role="status">{{ error }}</p>
    <div v-else-if="!state" class="space-y-3" data-testid="escalation-panel-skeleton" aria-busy="true">
      <Skeleton class="h-10 w-full rounded-full" />
      <div class="grid gap-2 sm:grid-cols-2 xl:grid-cols-4">
        <Skeleton v-for="i in 4" :key="i" class="h-16 rounded-lg" />
      </div>
    </div>

    <template v-if="state">
      <p v-if="acknowledgedText" class="inline-flex items-center gap-1 text-xs text-muted-foreground" data-testid="escalation-acknowledged">
        <Check class="size-3.5 text-emerald-600 dark:text-emerald-400" aria-hidden="true" />{{ acknowledgedText }} (L{{ state.acknowledgedLevel }})
      </p>
      <p v-else-if="state.isEscalated && !state.resolved" class="text-xs font-medium text-orange-700 dark:text-orange-300" data-testid="escalation-unacknowledged">
        Not acknowledged yet
      </p>
      <p v-if="state.isEscalated && state.reason" class="text-xs"><span class="text-muted-foreground">Reason:</span> {{ state.reason }} <span v-if="state.escalatedBy" class="text-muted-foreground">({{ escalationActorLabel(state.escalatedBy) }})</span></p>
      <EscalationLadder :steps="steps" :created-at="state.resolved ? null : state.createdAt" :now="now" label="Ticket escalation ladder" />
      <ol class="grid gap-2 sm:grid-cols-2 xl:grid-cols-4">
        <li
          v-for="s in visibleLadder"
          :key="s.levelId"
          class="rounded-lg border p-2.5 text-xs space-y-0.5"
          :class="s.current ? 'border-orange-500 bg-orange-500/10' : s.reached ? 'border-border bg-muted/40' : 'border-dashed border-border'"
          :data-step="s.level"
        >
          <span class="flex items-center gap-1.5 font-semibold text-sm">
            <span class="rounded-full border px-1.5 text-xs font-bold" :class="levelTone(s.level)">L{{ s.level }}</span>
            {{ s.name }}
            <span v-if="s.current" class="ml-auto text-xs text-orange-700 dark:text-orange-300">current</span>
            <span v-else-if="s.reached" class="ml-auto text-xs text-muted-foreground">reached</span>
          </span>
          <span class="block text-muted-foreground">
            <template v-if="s.reachedAt">reached {{ when(s.reachedAt) }}</template>
            <template v-else-if="s.reached">passed</template>
            <template v-else-if="s.enabled">after {{ formatMinutes(s.thresholdMinutes) }} · {{ when(s.dueAt) }}</template>
            <template v-else>manual only</template>
          </span>
          <span class="block truncate" :title="s.targetLabel">{{ s.targetLabel }} · {{ HANDOVER_LABELS[s.handover as HandoverMode] ?? s.handover }}</span>
          <span v-if="s.recipients.length" class="block truncate text-muted-foreground" :title="s.recipients.map(r => r.name).join(', ')">{{ s.recipients.map(r => r.name).join(', ') }}</span>
        </li>
      </ol>

      <div v-if="state.history.length">
        <button type="button" class="inline-flex items-center gap-1 text-xs text-muted-foreground hover:text-foreground cursor-pointer" :aria-expanded="historyOpen" @click="historyOpen = !historyOpen">
          <ChevronDown class="size-3.5 transition-transform" :class="historyOpen ? 'rotate-180' : ''" /> History ({{ state.history.length }})
        </button>
        <ol v-if="historyOpen" class="mt-2 space-y-1.5 border-l-2 border-border pl-3" data-testid="escalation-history">
          <li v-for="h in [...state.history].reverse()" :key="h.id" class="text-xs">
            <span class="font-medium">{{ ACTION_LABEL[h.action] ?? h.action }}</span>
            <span v-if="h.action === 'Escalated'"> to L{{ h.level }} {{ h.levelName }}</span>
            · <span class="text-muted-foreground">{{ when(h.occurredAt) }} · {{ SOURCE_LABELS[h.source] ?? h.source }}<template v-if="h.actor"> ({{ escalationActorLabel(h.actor) }})</template></span>
            <span v-if="h.targetLabel" class="block text-muted-foreground">→ {{ h.targetLabel }}<template v-if="h.recipients.length">: {{ h.recipients.map(r => r.name).join(', ') }}</template></span>
            <span v-if="h.reason" class="block">{{ h.reason }}</span>
          </li>
        </ol>
      </div>
    </template>

    <TicketEscalateDialog v-model:open="dialogOpen" :ticket-id="ticketId" :state="state" @escalated="onEscalated" />
  </section>
</template>
