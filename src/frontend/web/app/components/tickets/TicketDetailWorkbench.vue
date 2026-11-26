<script setup lang="ts">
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
import { HANDOVER_LABELS, levelBadge, type HandoverMode, type TicketEscalationState } from '~/utils/escalationMatrix'
import { shortId } from '~/utils/entityLinks'
import TicketLinkedTasksPanel from '~/components/tickets/TicketLinkedTasksPanel.vue'
import { statusChangeErrorMessage } from '~/utils/taskTracking'
import ReadOnlyNotice from '~/components/common/ReadOnlyNotice.vue'
import { useRowWriteAccess } from '~/composables/useRowWriteAccess'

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
    return { text: 'SLA Met', overdue: false }
  }
  if (diff < 0) {
    const mins = Math.abs(Math.floor(diff / 60000))
    const h = Math.floor(mins / 60)
    return { text: `Overdue by ${h > 0 ? `${h}h ` : ''}${mins % 60}m`, overdue: true }
  }
  const mins = Math.floor(diff / 60000)
  const h = Math.floor(mins / 60)
  return { text: `Due in ${h > 0 ? `${h}h ` : ''}${mins % 60}m`, overdue: false }
})

async function onStartWork() {
  if (!props.ticket) return
  try {
    const updated = await updateStatus(props.ticket.id, 'InProgress', currentUser.value)
    toast.success('Investigation started. Status: In Progress.')
    if (updated) emit('updated', updated)
    await fetchTickets()
  } catch {
    toast.error('Failed to update status.')
  }
}

async function onConfirmPending() {
  if (!props.ticket) return
  try {
    const updated = await setPending(props.ticket.id, pendingReason.value, pendingNote.value)
    toast.warning(`Status set to Pending (${pendingReason.value}).`)
    showPendingInput.value = false
    pendingNote.value = ''
    if (updated) emit('updated', updated)
    await fetchTickets()
  } catch {
    toast.error('Failed to update status.')
  }
}

// Resolving needs a closing note: the dialog posts it (POST .../resolve); a bare status change is refused.
const showResolveDialog = ref(false)

async function onResolved() {
  toast.success('Incident resolved.')
  await fetchTickets()
  const updated = props.ticket ? tickets.value.find(t => t.id === props.ticket!.id) : undefined
  if (updated) emit('updated', updated)
}

async function onCloseTicket() {
  if (!props.ticket) return
  try {
    const updated = await updateStatus(props.ticket.id, 'Closed', currentUser.value)
    toast.success('Ticket closed.')
    if (updated) emit('updated', updated)
    await fetchTickets()
  } catch (err) {
    toast.error(statusChangeErrorMessage(err, 'Failed to close the ticket.'))
  }
}

async function onTasksChangedTicket() {
  await fetchTickets()
}

async function onSelfAssign() {
  if (!props.ticket) return
  try {
    const updated = await reserveTicket(props.ticket.id, currentUser.value)
    toast.success(`Assigned to ${currentUser.value}`)
    if (updated) emit('updated', updated)
    await fetchTickets()
  } catch {
    toast.error('Failed to claim ticket.')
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
    toast.success('Escalation resolved.')
    if (updated) emit('updated', updated)
    await fetchTickets()
  } catch {
    toast.error('Failed to resolve escalation.')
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
    toast.success('Comment logged.')
    commentText.value = ''
    await fetchTickets()
  } catch {
    toast.error('Failed to post comment.')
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
    :aria-label="`Ticket ${ticket.ticketNumber}`"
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
            title="Open Dedicated Full Page"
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
            <span>{{ enumLabel(ticket.status) }}</span>
          </Badge>

          <Badge
            variant="outline"
            :class="[
              'text-2xs font-bold px-2 py-0.5',
              getAndonPriorityStyle(ticket.priority).badgeClass
            ]"
          >
            {{ ticket.priority }}
          </Badge>

          <Badge
            v-if="ticket.isLineStop"
            variant="outline"
            class="text-xs bg-rose-600 text-white font-semibold px-2 py-0.5 border-transparent flex items-center gap-1"
          >
            <Flame class="size-2.5" />
            <span>Line Stop ({{ ticket.lineStopDurationMinutes || 0 }}m)</span>
          </Badge>
        </div>

        <h3 class="text-sm font-bold text-foreground truncate">{{ ticket.title }}</h3>
      </div>

      <div class="flex items-center gap-1 shrink-0">
        <NuxtLink :to="`/dashboard/tickets/${ticket.id}`">
          <Button
            variant="ghost"
            size="icon"
            class="size-7 rounded-lg text-muted-foreground hover:text-foreground"
            title="Open Full Page View"
          >
            <ExternalLink class="size-3.5" />
          </Button>
        </NuxtLink>
        <Button
          variant="ghost"
          size="icon"
          class="size-7 rounded-lg text-muted-foreground hover:text-foreground"
          @click="emit('close')"
          aria-label="Close the side panel"
          title="Close (Escape)"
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
                <template v-if="levelBadge(ticket.escalationLevel, ticket.isEscalated) !== 'Esc'">{{ levelBadge(ticket.escalationLevel, ticket.isEscalated) }} · </template>ESCALATED TO {{ ticket.escalationTarget || 'ENGINEERING' }}
              </span>
              <Badge v-if="ticket.escalationHandoverState" variant="outline" class="text-xs border-rose-500/30">
                {{ HANDOVER_LABELS[ticket.escalationHandoverState as HandoverMode] ?? enumLabel(ticket.escalationHandoverState) }}
              </Badge>
            </div>
            <p class="text-xs font-medium text-foreground truncate mt-0.5">
              Reason: {{ ticket.escalationReason || 'Specialist intervention requested' }}
              <span v-if="ticket.escalatedBy" class="text-muted-foreground ml-1">
                (by {{ ticket.escalatedBy }})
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
          De-escalate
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
        <span class="text-xs font-mono font-medium">Target Response</span>
      </div>

      <!-- Quick Action Transitions -->
      <div v-if="!readOnlyReason" class="p-3 bg-muted/20 border border-border rounded-lg space-y-2" data-testid="workbench-actions">
        <span class="text-xs font-medium text-muted-foreground block">
          Investigation Actions
        </span>
        <div class="flex items-center gap-2 flex-wrap">
          <Button
            v-if="ticket.status === 'Open'"
            size="sm"
            @click="onStartWork"
            class="bg-blue-600 hover:bg-blue-700 text-white text-xs h-7 px-3 rounded-lg gap-1 cursor-pointer"
          >
            <Play class="size-3" />
            <span>Start Work</span>
          </Button>

          <Button
            v-if="ticket.status === 'InProgress'"
            size="sm"
            variant="outline"
            @click="showPendingInput = !showPendingInput"
            class="border-amber-500/40 text-amber-800 dark:text-amber-400 hover:bg-amber-500/10 text-xs h-7 px-3 rounded-lg gap-1 cursor-pointer"
          >
            <Clock class="size-3" />
            <span>Hold</span>
          </Button>

          <Button
            v-if="ticket.status === 'Pending'"
            size="sm"
            @click="onStartWork"
            class="bg-blue-600 hover:bg-blue-700 text-white text-xs h-7 px-3 rounded-lg gap-1 cursor-pointer"
          >
            <Play class="size-3" />
            <span>Resume</span>
          </Button>

          <Button
            v-if="ticket.status === 'InProgress' || ticket.status === 'Pending'"
            size="sm"
            data-testid="workbench-resolve-button"
            @click="showResolveDialog = true"
            class="bg-emerald-600 hover:bg-emerald-700 text-white text-xs h-7 px-3 rounded-lg gap-1 cursor-pointer"
          >
            <CheckCircle2 class="size-3" />
            <span>Resolve</span>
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
              <span>Close</span>
            </Button>
          </span>

          <!-- Escalate Action -->
          <Button
            v-if="!ticket.isEscalated && ticket.status !== 'Closed'"
            size="sm"
            variant="outline"
            @click="showEscalateDrawer = true"
            class="border-rose-500/40 text-rose-700 dark:text-rose-400 hover:bg-rose-500/10 text-xs h-7 px-2.5 rounded-lg gap-1 cursor-pointer"
            title="Escalate onto a level of the escalation matrix"
          >
            <AlertTriangle class="size-3 text-rose-500" />
            <span>Escalate</span>
          </Button>

          <NuxtLink :to="`/dashboard/tickets/${ticket.id}`" class="ml-auto">
            <Button variant="outline" size="sm" class="text-xs h-7 px-2.5 rounded-lg border-border">
              Full Page &rsaquo;
            </Button>
          </NuxtLink>
        </div>

        <!-- Pending Form Accordion -->
        <div v-if="showPendingInput" class="pt-2 border-t border-border space-y-2">
          <div class="grid grid-cols-2 gap-2">
            <ChipGroup
              v-model="pendingReason"
              aria-label="Pending reason"
              :options="[{ value: 'Parts', label: 'Parts Required' }, { value: 'ExternalOk', label: 'External Vendor' }, { value: 'Action', label: 'Process Action' }, { value: 'SignOff', label: 'Quality SignOff' }]"
              size="sm"
            />
            <Input
              v-model="pendingNote"
              placeholder="Note / Part #..."
              class="h-7 text-xs bg-background"
            />
          </div>
          <div class="flex justify-end gap-1.5">
            <Button size="sm" variant="ghost" @click="showPendingInput = false" class="h-6 text-xs">Cancel</Button>
            <Button size="sm" @click="onConfirmPending" class="bg-amber-600 hover:bg-amber-500 text-white h-6 text-xs px-2.5">
              Confirm Hold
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
          <span class="font-bold">Station</span>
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
          >id {{ shortId(ticket.stationId) }}</span>
          <span v-else data-testid="workbench-station-name">—</span>
        </div>
        <div class="grid grid-cols-2 gap-2 text-2xs text-muted-foreground pt-1 border-t border-border">
          <div>Controller: <span class="text-foreground font-medium" data-testid="workbench-controller">{{ ticket.controllerName || ticket.controllerId || '—' }}</span></div>
          <div>Machine type: <span class="text-foreground font-medium" data-testid="workbench-machine-type">{{ enumLabel(ticket.machineType) }}</span></div>
        </div>
      </div>

      <!-- Specialist Ownership -->
      <div class="p-3 bg-muted/20 border border-border rounded-lg flex items-center justify-between">
        <div class="flex items-center gap-2 min-w-0">
          <div class="size-7 rounded-lg bg-indigo-500/10 text-indigo-600 dark:text-indigo-400 font-bold flex items-center justify-center shrink-0">
            {{ ticket.assignedTechnicianName ? ticket.assignedTechnicianName.charAt(0).toUpperCase() : '?' }}
          </div>
          <div class="min-w-0">
            <div class="font-bold text-foreground truncate">
              {{ ticket.assignedTechnicianName || 'Unassigned Queue' }}
            </div>
            <div class="text-2xs text-muted-foreground">
              {{ ticket.responsibleDepartment || 'Operations Floor' }}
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
          Claim Ticket
        </Button>
      </div>

      <!-- Description -->
      <div class="space-y-1">
        <span class="text-xs font-medium text-muted-foreground block">
          Failure Description
        </span>
        <p class="text-foreground leading-relaxed whitespace-pre-wrap bg-muted/10 p-2.5 rounded-lg border border-border">
          {{ ticket.description || 'No failure description provided.' }}
        </p>
      </div>

      <!-- Attachments Preview -->
      <div v-if="ticket.attachments && ticket.attachments.length > 0" class="space-y-1.5">
        <span class="text-xs font-medium text-muted-foreground block">
          Attachments ({{ ticket.attachments.length }})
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
          Activity Stream ({{ ticket.comments?.length || 0 }})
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
            placeholder="Quick progress note..."
            class="h-7 text-xs bg-background flex-1"
            @keydown.enter.prevent="onSubmitComment"
          />
          <Button
            size="sm"
            @click="onSubmitComment"
            :disabled="isPostingComment || !commentText.trim()"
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
      :title="`De-escalate ${ticket.ticketNumber}?`"
      description="The ticket's escalation ends. The ticket itself keeps its status and assignee."
      confirm-label="De-escalate"
      @confirm="onResolveEscalation"
    />
  </div>
</template>
