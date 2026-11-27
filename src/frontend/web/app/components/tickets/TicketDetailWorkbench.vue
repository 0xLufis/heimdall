<script setup lang="ts">
import { assigneeName } from '~/utils/ticketAssignee'
import { ticketDescriptionText, ticketTitleText } from '~/utils/ticketGeneratedText'
import { formatTime } from '~/utils/dateFormat'
import { ChipGroup } from '~/components/ui/chip'
import { ref, computed } from 'vue'
import { enumLabel } from '~/utils/enumLabels'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import {
  X,
  ExternalLink,
  Flame,
  AlertTriangle,
  Clock,
  Play,
  CheckCircle2,
  ShieldAlert,
  Send,
  Archive
} from 'lucide-vue-next'
import { toast } from 'vue-sonner'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { Input } from '~/components/ui/input'
import { useMaintenance } from '~/composables/useMaintenance'
import { authClient } from '~/utils/auth-client'
import { ANDON_STYLES, getAndonColorForStatus, getAndonPriorityStyle } from '~/utils/andonColors'
import type { MaintenanceTicket, PendingReason } from '~/types/maintenance'
import TicketEscalateDialog from '~/components/escalations/TicketEscalateDialog.vue'
import TicketResolveDialog from '~/components/tickets/TicketResolveDialog.vue'
import { escalationActorLabel, handoverLabel, levelBadge, localizedStoredTargetLabel, type TicketEscalationState } from '~/utils/escalationMatrix'
import { shortId } from '~/utils/entityLinks'
import TicketLinkedTasksPanel from '~/components/tickets/TicketLinkedTasksPanel.vue'
import { statusChangeErrorMessage } from '~/utils/taskTracking'
import ReadOnlyNotice from '~/components/common/ReadOnlyNotice.vue'
import { useRowWriteAccess } from '~/composables/useRowWriteAccess'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
// i18n-allow: SLA
const { t, tEnum } = useAppI18n()

const props = defineProps<{
  ticket: MaintenanceTicket | null
}>()

const emit = defineEmits<{
  'close': []
  'updated': [ticket: MaintenanceTicket]
}>()

const {
  tickets,
  updateStatus,
  setPending,
  resolveEscalation,
  reserveTicket,
  fetchTickets
} = useMaintenance()

const commentText = ref('')
const isPostingComment = ref(false)
const showPendingInput = ref(false)
const pendingReason = ref<PendingReason>('Parts')
const pendingNote = ref('')
const showEscalateDrawer = ref(false)
// Closure gate reported by the linked tasks panel.
const closureGateState = ref<{ canClose: boolean; reason: string | null }>({ canClose: true, reason: null })

// A shared ticket (no organisation) is read-only for organisation users (403 from the backend): no actions.
const { refusal } = useRowWriteAccess()
const readOnlyReason = computed(() => refusal(props.ticket, 'ticket'))

// Subscribe once at setup; calling useSession() inside a computed re-subscribes on every evaluation.
const authSession = authClient.useSession?.()
const currentUser = computed(() => authSession?.value?.data?.user?.name || 'On-Duty Specialist')

const slaText = computed(() => {
  if (!props.ticket?.slaDueAt) return null
  const due = new Date(props.ticket.slaDueAt).getTime()
  const now = Date.now()
  const diff = due - now
  if (props.ticket.status === 'Resolved' || props.ticket.status === 'Closed') {
    return { text: t('tickets.workbench.slaMet'), overdue: false }
  }
  if (diff < 0) {
    const mins = Math.abs(Math.floor(diff / 60000))
    const h = Math.floor(mins / 60)
    return { text: t('tickets.table.overdueBy', { duration: h > 0 ? t('tickets.metrics.hm', { h, m: mins % 60 }) : t('tickets.metrics.m', { m: mins % 60 }) }), overdue: true }
  }
  const mins = Math.floor(diff / 60000)
  const h = Math.floor(mins / 60)
  return { text: t('tickets.table.dueIn', { duration: h > 0 ? t('tickets.metrics.hm', { h, m: mins % 60 }) : t('tickets.metrics.m', { m: mins % 60 }) }), overdue: false }
})

async function onStartWork() {
  if (!props.ticket) return
  try {
    const updated = await updateStatus(props.ticket.id, 'InProgress', currentUser.value)
    toast.success(t('tickets.workbench.started'))
    if (updated) emit('updated', updated)
    await fetchTickets()
  } catch {
    toast.error(t('tickets.workbench.statusFailed'))
  }
}

async function onConfirmPending() {
  if (!props.ticket) return
  try {
    const updated = await setPending(props.ticket.id, pendingReason.value, pendingNote.value)
    toast.warning(t('tickets.workbench.pending', { reason: tEnum('tickets.pendingReason', pendingReason.value) }))
    showPendingInput.value = false
    pendingNote.value = ''
    if (updated) emit('updated', updated)
    await fetchTickets()
  } catch {
    toast.error(t('tickets.workbench.statusFailed'))
  }
}

// Resolving needs a closing note: the dialog posts it (POST .../resolve); a bare status change is refused.
const showResolveDialog = ref(false)

async function onResolved() {
  toast.success(t('tickets.list.resolved'))
  await fetchTickets()
  const updated = props.ticket ? tickets.value.find(t => t.id === props.ticket!.id) : undefined
  if (updated) emit('updated', updated)
}

async function onCloseTicket() {
  if (!props.ticket) return
  try {
    const updated = await updateStatus(props.ticket.id, 'Closed', currentUser.value)
    toast.success(t('tickets.toast.closed'))
    if (updated) emit('updated', updated)
    await fetchTickets()
  } catch (err) {
    toast.error(statusChangeErrorMessage(err, t('tickets.workbench.closeFailed')))
  }
}

async function onTasksChangedTicket() {
  await fetchTickets()
}

async function onSelfAssign() {
  if (!props.ticket) return
  try {
    const updated = await reserveTicket(props.ticket.id, currentUser.value)
    toast.success(t('tickets.toast.assigned', { name: currentUser.value }))
    if (updated) emit('updated', updated)
    await fetchTickets()
  } catch {
    toast.error(t('tickets.workbench.claimFailed'))
  }
}

// Ending an escalation asks first (no one-click de-escalation).
const confirmDeescalate = ref(false)

// ── Panel keyboard: the page focuses the panel when it opens; Escape closes it ──
const rootRef = ref<HTMLElement | null>(null)
defineExpose({ focus: () => rootRef.value?.focus() })

function onPanelEscape(event: KeyboardEvent) {
  // A dialog or a dropdown inside the panel handles its own Escape first.
  if (event.defaultPrevented) return
  emit('close')
}

async function onResolveEscalation() {
  confirmDeescalate.value = false
  if (!props.ticket) return
  try {
    const updated = await resolveEscalation(props.ticket.id, currentUser.value)
    toast.success(t('tickets.workbench.escalationResolved'))
    if (updated) emit('updated', updated)
    await fetchTickets()
  } catch {
    toast.error(t('tickets.workbench.escalationResolveFailed'))
  }
}

function handleEscalated(state: TicketEscalationState) {
  showEscalateDrawer.value = false
  if (!props.ticket) return
  emit('updated', {
    ...props.ticket,
    isEscalated: true,
    escalationLevel: state.level,
    escalationTarget: state.target ?? null,
    escalationReason: state.reason ?? null,
    escalationHandoverState: state.handover as MaintenanceTicket['escalationHandoverState'],
    escalatedBy: state.escalatedBy ?? null,
    escalatedAt: state.escalatedAt ?? null
  })
}

async function onSubmitComment() {
  if (!props.ticket || !commentText.value.trim()) return
  isPostingComment.value = true
  try {
    await $fetch(`/api/tickets/${props.ticket.id}/comments`, {
      method: 'POST',
      body: {
        authorName: currentUser.value,
        content: commentText.value.trim()
      }
    })
    toast.success(t('tickets.workbench.commentLogged'))
    commentText.value = ''
    await fetchTickets()
  } catch {
    toast.error(t('tickets.toast.commentFailed'))
  } finally {
    isPostingComment.value = false
  }
}
</script>

<template>
  <div
    v-if="ticket"
    ref="rootRef"
    role="region"
    tabindex="-1"
    :aria-label="t('tickets.workbench.panelLabel', { number: ticket.ticketNumber })"
    data-testid="ticket-workbench"
    @keydown.esc="onPanelEscape"
    class="flex flex-col h-full outline-none focus-visible:ring-2 focus-visible:ring-ring bg-card border border-border rounded-lg overflow-hidden animate-in fade-in duration-200">
    <!-- Header -->
    <div class="p-4 border-b border-border bg-muted/30 flex items-center justify-between gap-3">
      <div class="space-y-1 min-w-0">
        <div class="flex items-center gap-2 flex-wrap">
          <NuxtLink
            :to="`/dashboard/tickets/${ticket.id}`"
            class="font-mono text-xs font-bold text-indigo-600 dark:text-indigo-400 bg-indigo-500/10 hover:bg-indigo-500/20 px-2 py-0.5 rounded-md border border-indigo-500/20 transition-colors flex items-center gap-1"
            :title="t('tickets.workbench.openPageTitle')"
          >
            <span>{{ ticket.ticketNumber }}</span>
            <ExternalLink class="size-3" />
          </NuxtLink>

          <Badge
            variant="outline"
            :class="[
              'text-2xs font-bold px-2 py-0.5 flex items-center gap-1',
              ANDON_STYLES[getAndonColorForStatus(ticket.status)].badgeClass
            ]"
          >
            <span class="size-1.5 rounded-full" :class="ANDON_STYLES[getAndonColorForStatus(ticket.status)].dotClass" />
            <span>{{ tEnum('tickets.status', ticket.status) }}</span>
          </Badge>

          <Badge
            variant="outline"
            :class="[
              'text-2xs font-bold px-2 py-0.5',
              getAndonPriorityStyle(ticket.priority).badgeClass
            ]"
          >
            {{ tEnum('tickets.priority', ticket.priority) }}
          </Badge>

          <Badge
            v-if="ticket.isLineStop"
            variant="outline"
            class="text-xs bg-rose-600 text-white font-semibold px-2 py-0.5 border-transparent flex items-center gap-1"
          >
            <Flame class="size-2.5" />
            <span>{{ t('tickets.workbench.lineStop', { minutes: ticket.lineStopDurationMinutes || 0 }) }}</span>
          </Badge>
        </div>

        <h3 class="text-sm font-bold text-foreground truncate">{{ ticketTitleText(ticket) }}</h3>
      </div>

      <div class="flex items-center gap-1 shrink-0">
        <NuxtLink :to="`/dashboard/tickets/${ticket.id}`">
          <Button
            variant="ghost"
            size="icon"
            class="size-7 rounded-lg text-muted-foreground hover:text-foreground"
            :title="t('tickets.workbench.openPageTitle')" :aria-label="t('tickets.workbench.openPageTitle')"
          >
            <ExternalLink class="size-3.5" />
          </Button>
        </NuxtLink>
        <Button
          variant="ghost"
          size="icon"
          class="size-7 rounded-lg text-muted-foreground hover:text-foreground"
          @click="emit('close')"
          :aria-label="t('tickets.workbench.closePanel')"
          :title="t('tickets.workbench.closeTitle')"
        >
          <X class="size-3.5" />
        </Button>
      </div>
    </div>

    <!-- Scrollable Body -->
    <div class="flex-1 overflow-y-auto p-4 space-y-4 text-xs">
      <ReadOnlyNotice v-if="readOnlyReason" :message="readOnlyReason" />

      <!-- Active Escalation Banner -->
      <div
        v-if="ticket.isEscalated"
        class="p-3 rounded-lg bg-rose-500/10 border border-rose-500/40 text-rose-800 dark:text-rose-300 flex items-center justify-between gap-3 animate-in fade-in duration-150"
      >
        <div class="flex items-center gap-2.5 min-w-0">
          <ShieldAlert class="size-5 text-rose-600 dark:text-rose-400 shrink-0" />
          <div class="min-w-0">
            <div class="flex items-center gap-1.5 flex-wrap">
              <span class="text-xs font-semibold text-rose-700 dark:text-rose-400">
                <template v-if="levelBadge(ticket.escalationLevel, ticket.isEscalated) !== 'Esc'">{{ levelBadge(ticket.escalationLevel, ticket.isEscalated) }} · </template>{{ t('tickets.workbench.escalatedTo', { target: localizedStoredTargetLabel(ticket.escalationTarget) || t('tickets.workbench.engineering') }) }}
              </span>
              <Badge v-if="ticket.escalationHandoverState" variant="outline" class="text-xs border-rose-500/30">
                {{ handoverLabel(ticket.escalationHandoverState) }}
              </Badge>
            </div>
            <p class="text-xs font-medium text-foreground truncate mt-0.5">
              {{ t('tickets.workbench.reason', { reason: ticket.escalationReason || t('tickets.workbench.defaultReason') }) }}
              <span v-if="ticket.escalatedBy" class="text-muted-foreground ml-1">
                {{ t('tickets.workbench.by', { name: escalationActorLabel(ticket.escalatedBy) }) }}
              </span>
            </p>
          </div>
        </div>

        <Button
          v-if="!readOnlyReason"
          size="sm"
          variant="outline"
          @click="confirmDeescalate = true"
          data-testid="workbench-deescalate"
          class="border-rose-500/40 text-rose-700 dark:text-rose-300 hover:bg-rose-500/20 text-xs font-semibold h-7 px-2 shrink-0 cursor-pointer"
        >
          {{ t('tickets.kanban.deescalate') }}
        </Button>
      </div>

      <!-- SLA Alert Bar -->
      <div
        v-if="slaText"
        class="flex items-center justify-between px-3 py-1.5 rounded-lg border"
        :class="slaText.overdue ? 'bg-rose-500/10 text-rose-600 dark:text-rose-400 border-rose-500/20 font-semibold' : 'bg-muted/40 text-muted-foreground border-border'"
      >
        <div class="flex items-center gap-1.5">
          <Clock class="size-3.5" />
          <span>{{ slaText.text }}</span>
        </div>
        <span class="text-xs font-mono font-medium">{{ t('tickets.workbench.targetResponse') }}</span>
      </div>

      <!-- Quick Action Transitions -->
      <div v-if="!readOnlyReason" class="p-3 bg-muted/20 border border-border rounded-lg space-y-2" data-testid="workbench-actions">
        <span class="text-xs font-medium text-muted-foreground block">
          {{ t('tickets.workbench.actionsTitle') }}
        </span>
        <div class="flex items-center gap-2 flex-wrap">
          <Button
            v-if="ticket.status === 'Open'"
            size="sm"
            @click="onStartWork"
            class="bg-blue-600 hover:bg-blue-700 text-white text-xs h-7 px-3 rounded-lg gap-1 cursor-pointer"
          >
            <Play class="size-3" />
            <span>{{ t('tickets.workbench.startWork') }}</span>
          </Button>

          <Button
            v-if="ticket.status === 'InProgress'"
            size="sm"
            variant="outline"
            :aria-label="t('tickets.workbench.hold')"
            :title="t('tickets.workbench.hold')"
            data-testid="workbench-hold"
            @click="showPendingInput = !showPendingInput"
            class="border-amber-500/40 text-amber-800 dark:text-amber-400 hover:bg-amber-500/10 text-xs h-7 px-3 rounded-lg gap-1 cursor-pointer"
          >
            <Clock class="size-3" />
            <span>{{ t('tickets.workbench.hold') }}</span>
          </Button>

          <Button
            v-if="ticket.status === 'Pending'"
            size="sm"
            @click="onStartWork"
            class="bg-blue-600 hover:bg-blue-700 text-white text-xs h-7 px-3 rounded-lg gap-1 cursor-pointer"
          >
            <Play class="size-3" />
            <span>{{ t('tickets.workbench.resume') }}</span>
          </Button>

          <Button
            v-if="ticket.status === 'InProgress' || ticket.status === 'Pending'"
            size="sm"
            data-testid="workbench-resolve-button"
            @click="showResolveDialog = true"
            class="bg-emerald-600 hover:bg-emerald-700 text-white text-xs h-7 px-3 rounded-lg gap-1 cursor-pointer"
          >
            <CheckCircle2 class="size-3" />
            <span>{{ t('tickets.workbench.resolve') }}</span>
          </Button>

          <span v-if="ticket.status === 'Resolved'" :title="closureGateState.reason ?? undefined">
            <Button
              size="sm"
              variant="outline"
              :disabled="!closureGateState.canClose"
              data-testid="ticket-close-button"
              @click="onCloseTicket"
              class="text-xs h-7 px-3 rounded-lg gap-1 cursor-pointer"
            >
              <Archive class="size-3" />
              <span>{{ t('tickets.workbench.close') }}</span>
            </Button>
          </span>

          <!-- Escalate Action -->
          <Button
            v-if="!ticket.isEscalated && ticket.status !== 'Closed'"
            size="sm"
            variant="outline"
            @click="showEscalateDrawer = true"
            class="border-rose-500/40 text-rose-700 dark:text-rose-400 hover:bg-rose-500/10 text-xs h-7 px-2.5 rounded-lg gap-1 cursor-pointer"
            :title="t('tickets.workbench.escalateTitle')"
          >
            <AlertTriangle class="size-3 text-rose-500" />
            <span>{{ t('tickets.workbench.escalate') }}</span>
          </Button>

          <NuxtLink :to="`/dashboard/tickets/${ticket.id}`" class="ml-auto">
            <Button variant="outline" size="sm" class="text-xs h-7 px-2.5 rounded-lg border-border">
              {{ t('tickets.workbench.fullPage') }}
            </Button>
          </NuxtLink>
        </div>

        <!-- Pending Form Accordion -->
        <div v-if="showPendingInput" class="pt-2 border-t border-border space-y-2">
          <div class="grid grid-cols-2 gap-2">
            <ChipGroup
              v-model="pendingReason"
              :aria-label="t('tickets.workbench.pendingReason')"
              :options="(['Parts', 'ExternalOk', 'Action', 'SignOff'] as const).map(value => ({ value, label: t(`tickets.workbench.pendingOption.${value}`) }))"
              size="sm"
            />
            <Input
              v-model="pendingNote"
              :placeholder="t('tickets.workbench.notePlaceholder')"
              class="h-7 text-xs bg-background"
            />
          </div>
          <div class="flex justify-end gap-1.5">
            <Button size="sm" variant="ghost" @click="showPendingInput = false" class="h-6 text-xs">{{ t('common.actions.cancel') }}</Button>
            <Button size="sm" @click="onConfirmPending" class="bg-amber-600 hover:bg-amber-500 text-white h-6 text-xs px-2.5">
              {{ t('tickets.workbench.confirmHold') }}
            </Button>
          </div>
        </div>
      </div>

      <TicketLinkedTasksPanel
        :ticket-id="ticket.id"
        :ticket-status="ticket.status"
        :ticket-priority="ticket.priority"
        :readonly="!!readOnlyReason"
        @gate="closureGateState = $event"
        @ticket-changed="onTasksChangedTicket"
      />

      <!-- Station & Machine Metadata: names only; an unknown value is a dash, never a placeholder -->
      <div class="p-3 bg-muted/20 border border-border rounded-lg space-y-2">
        <div class="flex items-center justify-between gap-2 text-muted-foreground text-2xs">
          <span class="font-bold">{{ t('tickets.workbench.station') }}</span>
          <span
            v-if="ticket.stationName"
            class="text-foreground font-medium truncate"
            data-testid="workbench-station-name"
          >{{ ticket.stationName }}</span>
          <span
            v-else-if="ticket.stationId"
            class="font-mono text-foreground"
            :title="ticket.stationId"
            data-testid="workbench-station-name"
          >{{ t('tickets.workbench.stationId', { id: shortId(ticket.stationId) }) }}</span>
          <span v-else data-testid="workbench-station-name">—</span>
        </div>
        <div class="grid grid-cols-2 gap-2 text-2xs text-muted-foreground pt-1 border-t border-border">
          <div>{{ t('tickets.workbench.controller') }} <span class="text-foreground font-medium" data-testid="workbench-controller">{{ ticket.controllerName || ticket.controllerId || '—' }}</span></div>
          <div>{{ t('tickets.workbench.machineType') }} <span class="text-foreground font-medium" data-testid="workbench-machine-type">{{ enumLabel(ticket.machineType) }}</span></div>
        </div>
      </div>

      <!-- Specialist Ownership -->
      <div class="p-3 bg-muted/20 border border-border rounded-lg flex items-center justify-between">
        <div class="flex items-center gap-2 min-w-0">
          <div class="size-7 rounded-lg bg-indigo-500/10 text-indigo-600 dark:text-indigo-400 font-bold flex items-center justify-center shrink-0">
            {{ assigneeName(ticket.assignedTechnicianName) ? assigneeName(ticket.assignedTechnicianName).charAt(0).toUpperCase() : '?' }}
          </div>
          <div class="min-w-0">
            <div class="font-bold text-foreground truncate">
              {{ assigneeName(ticket.assignedTechnicianName) || t('tickets.page.assignee.unassigned') }}
            </div>
            <div class="text-2xs text-muted-foreground">
              {{ ticket.responsibleDepartment || t('tickets.page.operationsFloor') }}
            </div>
          </div>
        </div>

        <Button
          v-if="ticket.assignedTechnicianName !== currentUser && !readOnlyReason"
          size="sm"
          variant="outline"
          @click="onSelfAssign"
          class="h-7 text-xs px-2.5 rounded-lg border-indigo-500/30 text-indigo-600 dark:text-indigo-400 hover:bg-indigo-500/10"
        >
          {{ t('tickets.workbench.claim') }}
        </Button>
      </div>

      <!-- Description -->
      <div class="space-y-1">
        <span class="text-xs font-medium text-muted-foreground block">
          {{ t('tickets.workbench.description') }}
        </span>
        <p class="text-foreground leading-relaxed whitespace-pre-wrap bg-muted/10 p-2.5 rounded-lg border border-border">
          {{ ticketDescriptionText(ticket) || t('tickets.workbench.noDescription') }}
        </p>
      </div>

      <!-- Attachments Preview -->
      <div v-if="ticket.attachments && ticket.attachments.length > 0" class="space-y-1.5">
        <span class="text-xs font-medium text-muted-foreground block">
          {{ t('tickets.workbench.attachments', { count: ticket.attachments.length }) }}
        </span>
        <div class="grid grid-cols-3 gap-2">
          <div
            v-for="att in ticket.attachments"
            :key="att.id"
            class="border border-border rounded-lg overflow-hidden bg-muted/30 group relative"
          >
            <img :src="att.url" :alt="att.fileName" class="w-full h-16 object-cover" />
            <div class="p-1 text-xs truncate bg-card border-t border-border">
              {{ att.fileName }}
            </div>
          </div>
        </div>
      </div>

      <!-- Recent Comments Stream -->
      <div class="space-y-2 pt-2 border-t border-border">
        <span class="text-xs font-medium text-muted-foreground block">
          {{ t('tickets.workbench.activity', { count: ticket.comments?.length || 0 }) }}
        </span>
        <div class="space-y-2 max-h-40 overflow-y-auto">
          <div
            v-for="cmt in ticket.comments"
            :key="cmt.id"
            class="p-2 rounded-lg bg-muted/30 border border-border space-y-1 text-xs"
          >
            <div class="flex justify-between font-medium">
              <span class="font-bold text-foreground">{{ cmt.authorName }}</span>
              <span class="text-muted-foreground text-2xs font-mono">
                {{ formatTime(cmt.createdAt) }}
              </span>
            </div>
            <p class="text-muted-foreground">{{ cmt.content }}</p>
          </div>
        </div>

        <!-- Quick Post -->
        <div v-if="!readOnlyReason" class="flex gap-1.5 pt-1">
          <Input
            v-model="commentText"
            :placeholder="t('tickets.workbench.quickNote')"
            class="h-7 text-xs bg-background flex-1"
            @keydown.enter.prevent="onSubmitComment"
          />
          <Button
            size="sm"
            @click="onSubmitComment"
            :disabled="isPostingComment || !commentText.trim()"
            :aria-label="t('tickets.workbench.postNote')"
            class="h-7 px-2.5 text-xs bg-primary text-primary-foreground rounded-lg"
          >
            <Send class="size-3" />
          </Button>
        </div>
      </div>
    </div>

    <!-- Manual escalation onto a matrix level -->
    <TicketEscalateDialog v-model:open="showEscalateDrawer" :ticket-id="ticket?.id ?? null" @escalated="handleEscalated" />
    <TicketResolveDialog v-model:open="showResolveDialog" :ticket="ticket ?? null" @resolved="onResolved" />

    <ConfirmActionDialog
      v-model:open="confirmDeescalate"
      :title="t('tickets.kanban.deescalateTitle', { number: ticket.ticketNumber })"
      :description="t('tickets.kanban.deescalateDescription')"
      :confirm-label="t('tickets.kanban.deescalate')"
      @confirm="onResolveEscalation"
    />
  </div>
</template>
