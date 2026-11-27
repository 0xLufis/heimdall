<script setup lang="ts">
import { formatDateTime, formatTime } from '~/utils/dateFormat'
import { ticketDescriptionText, ticketTitleText } from '~/utils/ticketGeneratedText'
import { ChipGroup } from '~/components/ui/chip'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { uploadTicketAttachment } from '~/utils/ticketAttachmentUpload'
import { shortId } from '~/utils/entityLinks'
import { enumLabel } from '~/utils/enumLabels'
import { ref, computed, watch, onMounted } from 'vue'
import { useRoute } from 'vue-router'
import SkeletonPanes from '~/components/skeletons/SkeletonPanes.vue'
import {
  ArrowLeft,
  Clock,
  Flame,
  AlertTriangle,
  CheckCircle2,
  User,
  UserCheck,
  Send,
  Paperclip,
  ZoomIn,
  X,
  Play,
  RotateCcw,
  MessageSquare,
  Activity,
  QrCode,
  Factory
} from 'lucide-vue-next'
import { toast } from 'vue-sonner'
import TicketServiceLog from '~/components/tickets/TicketServiceLog.vue'
import TicketErrorDefinitionCard from '~/components/tickets/TicketErrorDefinitionCard.vue'
import TicketLinkedTasksPanel from '~/components/tickets/TicketLinkedTasksPanel.vue'
import MentionedInTasksPanel from '~/components/tasks/MentionedInTasksPanel.vue'
import { statusChangeErrorMessage } from '~/utils/taskTracking'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { Input } from '~/components/ui/input'
import { Card, CardHeader, CardTitle, CardDescription, CardContent } from '~/components/ui/card'
import TicketEscalationPanel from '~/components/escalations/TicketEscalationPanel.vue'
import TicketResolveDialog from '~/components/tickets/TicketResolveDialog.vue'
import TicketClosingNoteCard from '~/components/tickets/TicketClosingNoteCard.vue'
import { useMaintenance } from '~/composables/useMaintenance'
import { authClient } from '~/utils/auth-client'
import { ANDON_STYLES, getAndonColorForStatus, getAndonPriorityStyle } from '~/utils/andonColors'
import type { MaintenanceTicket, PendingReason, TicketAttachment } from '~/types/maintenance'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'
import DynamicUiExtensions from '~/components/lua/DynamicUiExtensions.vue'
import MentionTextarea from '~/components/tasks/MentionTextarea.vue'
import { mentionsAsPlainText } from '~/utils/taskMentions'
import { mergeListRowIntoTicket, ticketTimeline } from '~/utils/ticketHistory'
import { apiV1 } from '~/utils/apiV1'
import ReadOnlyNotice from '~/components/common/ReadOnlyNotice.vue'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import { useRowWriteAccess } from '~/composables/useRowWriteAccess'
import { candidatePickerItems } from '~/utils/technicianCandidates'
import SearchableTargetCombobox, { type TargetItem } from '~/components/common/SearchableTargetCombobox.vue'
import { useAppI18n } from '~/composables/useAppI18n'
import { assigneeName } from '~/utils/ticketAssignee'

definePageMeta({
  layout: 'shadcn-dashboard'
})

// i18n: every user-visible text goes through t()
// i18n-allow: SLA, SFC
const { t, tEnum } = useAppI18n()

const route = useRoute()
const ticketId = computed(() => route.params.id as string)

const {
  tickets,
  updateStatus,
  setPending,
  reserveTicket,
  qrPickup
} = useMaintenance()

// ── State ───────────────────────────────────────────────────────────────────
const isLoading = ref(true)
const localTicket = ref<MaintenanceTicket | null>(null)
usePageBreadcrumb(() => localTicket.value?.ticketNumber ?? '', {
  title: () => (localTicket.value
    ? t('tickets.page.documentTitle', { number: localTicket.value.ticketNumber, title: ticketTitleText(localTicket.value) })
    : t('nav.items.tickets'))
})
const error = ref<string | null>(null)

// Action Panel State
const isChangingStatus = ref(false)
const showPendingForm = ref(false)
const pendingReason = ref<PendingReason>('Parts')
const pendingDetails = ref('')

const escalationPanel = ref<InstanceType<typeof TicketEscalationPanel> | null>(null)
/**
 * What the escalation panel reloads on: the ticket's status, priority, line stop and escalation as the server
 * last answered them. Status actions change the ticket optimistically first; a revision built from that local
 * copy made the panel reload before the server had applied the change and show the previous step (r9 C1).
 */
const serverRevision = ref('')
/** `updatedAt` of the ticket as the server last answered it (the list watch reloads on a newer row). */
const serverUpdatedAt = ref('')

/** The resolve dialog (closing note: Issue and Immediate action required; `TicketResolveDialog`). */
const showResolveDialog = ref(false)

// Comment state
const commentText = ref('')
const isSubmittingComment = ref(false)
const commentAttachments = ref<TicketAttachment[]>([])

// Lightbox state
const previewImage = ref<{ url: string; name: string } | null>(null)

// Current User
// Subscribe once at setup; calling useSession() inside a computed re-subscribes on every evaluation.
const authSession = authClient.useSession?.()
const currentUser = computed(() => authSession?.value?.data?.user?.name || 'On-Duty Specialist')

// ── Fetching Data ───────────────────────────────────────────────────────────
async function loadTicket() {
  isLoading.value = true
  error.value = null

  // 1. Check local cache in useMaintenance
  const cached = tickets.value.find(t => t.id === ticketId.value)
  if (cached) {
    localTicket.value = JSON.parse(JSON.stringify(cached))
  }

  // 2. Fetch fresh from API
  try {
    const res = await $fetch<{ ticket: MaintenanceTicket }>(`/api/tickets/${encodeURIComponent(ticketId.value)}`)
    if (res && res.ticket) {
      localTicket.value = res.ticket
      serverUpdatedAt.value = res.ticket.updatedAt
      serverRevision.value = `${res.ticket.status}|${res.ticket.priority}|${res.ticket.isLineStop}|${res.ticket.isEscalated}|${res.ticket.updatedAt}`
      // Sync into global state if missing
      const idx = tickets.value.findIndex(t => t.id === res.ticket.id)
      if (idx !== -1) {
        tickets.value[idx] = res.ticket
      } else {
        tickets.value.unshift(res.ticket)
      }
    } else if (!localTicket.value) {
      error.value = t('tickets.page.notFound', { id: ticketId.value })
    }
  } catch (caught) {
    const err = asFetchError(caught)
    if (!localTicket.value) {
      error.value = err?.statusMessage || t('tickets.page.loadFailed')
    }
  } finally {
    isLoading.value = false
  }
}

onMounted(() => {
  loadTicket()
})

watch(ticketId, () => {
  loadTicket()
})

// Watch the shared ticket list (SignalR updates, optimistic status changes, list reloads). Its entries are list
// rows: they carry no change history, start time or notes, so copying one over the page's ticket emptied the
// timeline after every list reload (r10: the status changes vanished after a reload). The row's fields are merged
// over the page's copy, the detail-only fields are kept, and a row newer than the server's last answer reloads the
// ticket so the history of a change made elsewhere appears too.
let reloadRequestedFor = ''
watch(
  tickets,
  (list) => {
    const fresh = list.find(t => t.id === ticketId.value)
    if (!fresh || !localTicket.value) return
    localTicket.value = mergeListRowIntoTicket(localTicket.value, JSON.parse(JSON.stringify(fresh)))
    const freshAt = Date.parse(fresh.updatedAt)
    const serverAt = Date.parse(serverUpdatedAt.value)
    if (Number.isFinite(freshAt) && Number.isFinite(serverAt) && freshAt > serverAt && reloadRequestedFor !== fresh.updatedAt) {
      reloadRequestedFor = fresh.updatedAt
      void loadTicket()
    }
  },
  { deep: true }
)

// ── Station facts ───────────────────────────────────────────────────────────
// The ticket carries the station's id and name only; type, line and controller come from the station record
// (r10: the card showed the station's UUID and "—" for a station that has a controller, a type and a line).
const stationRecord = ref<Record<string, any> | null>(null)
watch(() => localTicket.value?.stationId, async (id) => {
  stationRecord.value = null
  if (!id) return
  try {
    const record = await apiV1<Record<string, any>>(`Machine/${encodeURIComponent(id)}`)
    if (localTicket.value?.stationId === id) stationRecord.value = record
  } catch {
    // Not readable (another organisation's station, or gone): the card shows what the ticket itself carries.
  }
}, { immediate: true })
const stationFacts = computed(() => {
  const ticket = localTicket.value
  const record = stationRecord.value
  const controllers: Array<{ id?: string, hostname?: string, name?: string }> = Array.isArray(record?.controllers) ? record!.controllers : []
  const controllerNames = controllers.map(c => c.hostname || c.name).filter(Boolean) as string[]
  const lineName = typeof record?.lineGroup === 'string' ? record.lineGroup : record?.lineGroup?.name
  return {
    name: record?.customIdentifier || record?.name || ticket?.stationName || null,
    controller: ticket?.controllerName || controllerNames.join(', ') || null,
    machineType: record?.machineType || ticket?.machineType || null,
    lineName: lineName || null,
    lineId: record?.lineGroupId || ticket?.groupId || null
  }
})

// ── Activity timeline ───────────────────────────────────────────────────────
const timeline = computed(() => (localTicket.value ? ticketTimeline(localTicket.value) : []))

/** A probe state that is not an alarm (the backend writes `Nominal`, the demo seed `WithinLimits`). */
const probeWithinLimits = (status: string | null | undefined) => status === 'Nominal' || status === 'WithinLimits'

// ── SLA Formatting ──────────────────────────────────────────────────────────
const slaDisplay = computed(() => {
  const span = (h: number, m: number) => (h > 0 ? t('tickets.page.sla.hm', { h, m }) : t('tickets.page.sla.m', { m }))
  if (!localTicket.value) return { text: t('tickets.page.sla.none'), overdue: false, hours: 0, mins: 0 }
  const status = localTicket.value.status
  if (status === 'Closed' || status === 'Resolved') {
    return { text: t('tickets.page.sla.satisfied'), overdue: false, hours: 0, mins: 0 }
  }
  if (!localTicket.value.slaDueAt) {
    return { text: t('tickets.page.sla.notAssigned'), overdue: false, hours: 0, mins: 0 }
  }

  const due = new Date(localTicket.value.slaDueAt).getTime()
  const now = Date.now()
  const diff = due - now

  if (diff < 0) {
    const totalMins = Math.abs(Math.floor(diff / 60000))
    const h = Math.floor(totalMins / 60)
    const m = totalMins % 60
    return {
      text: t('tickets.page.sla.overdue', { duration: span(h, m) }),
      overdue: true,
      hours: h,
      mins: m
    }
  } else {
    const totalMins = Math.floor(diff / 60000)
    const h = Math.floor(totalMins / 60)
    const m = totalMins % 60
    return {
      text: t('tickets.page.sla.dueIn', { duration: span(h, m) }),
      overdue: false,
      hours: h,
      mins: m
    }
  }
})

// ── Status & Workflow Actions ───────────────────────────────────────────────
async function handleStartWork() {
  if (!localTicket.value) return
  isChangingStatus.value = true
  try {
    await updateStatus(localTicket.value.id, 'InProgress', currentUser.value)
    toast.success(t('tickets.toast.started'))
    await loadTicket()
  } catch {
    toast.error(t('tickets.toast.startFailed'))
  } finally {
    isChangingStatus.value = false
  }
}

/**
 * Pending -> In progress. Resume keeps the assignee: a ticket handed over while Pending stays with the person it was
 * handed to (r10: Resume silently took it back). Only an unassigned ticket goes to the caller, as Start does; taking
 * over another person's ticket is the separate "Take over and resume" action.
 */
const isUnassigned = computed(() => {
  const name = localTicket.value?.assignedTechnicianName
  return !name || name === 'Unassigned'
})
const assignedToSomeoneElse = computed(() => !isUnassigned.value && localTicket.value?.assignedTechnicianName !== currentUser.value)

async function handleResume(takeOver = false) {
  if (!localTicket.value) return
  isChangingStatus.value = true
  try {
    await updateStatus(localTicket.value.id, 'InProgress', takeOver || isUnassigned.value ? currentUser.value : undefined)
    toast.success(takeOver ? t('tickets.toast.resumedTakeOver', { name: currentUser.value }) : t('tickets.toast.resumed'))
    await loadTicket()
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tickets.toast.resumeFailed')))
  } finally {
    isChangingStatus.value = false
  }
}

async function handleConfirmPending() {
  if (!localTicket.value) return
  isChangingStatus.value = true
  try {
    await setPending(localTicket.value.id, pendingReason.value, pendingDetails.value)
    toast.warning(t('tickets.toast.pending', { reason: tEnum('tickets.pendingReason', pendingReason.value) }))
    showPendingForm.value = false
    pendingDetails.value = ''
    await loadTicket()
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tickets.toast.pendingFailed')))
  } finally {
    isChangingStatus.value = false
  }
}

/** The dialog resolved the ticket with its closing note (`POST /api/v1/tickets/{id}/resolve`). */
async function onResolved() {
  toast.success(t('tickets.toast.resolved'))
  await loadTicket()
}

// Closure gate reported by the linked tasks panel: Close is disabled while blocking tasks are open.
const closureGateState = ref<{ canClose: boolean; reason: string | null }>({ canClose: true, reason: null })

async function handleCloseTicket() {
  if (!localTicket.value) return
  isChangingStatus.value = true
  try {
    await updateStatus(localTicket.value.id, 'Closed')
    toast.success(t('tickets.toast.closed'))
    await loadTicket()
  } catch (err) {
    toast.error(statusChangeErrorMessage(err, t('tickets.toast.closeFailed')))
  } finally {
    isChangingStatus.value = false
  }
}

async function handleReopenTicket() {
  if (!localTicket.value) return
  isChangingStatus.value = true
  try {
    await updateStatus(localTicket.value.id, 'Open')
    toast.info(t('tickets.toast.reopened'))
    await loadTicket()
  } catch {
    toast.error(t('tickets.toast.reopenFailed'))
  } finally {
    isChangingStatus.value = false
  }
}

async function handleSelfAssign() {
  if (!localTicket.value) return
  try {
    await reserveTicket(localTicket.value.id, currentUser.value)
    toast.success(t('tickets.toast.assigned', { name: currentUser.value }))
    await loadTicket()
  } catch (err) {
    // A Closed ticket answers 409 TicketAlreadyClosed, whose message says to reopen it first.
    toast.error(fetchErrorMessage(err, t('tickets.toast.reserveFailed')))
  }
}

// A shared ticket (no organisation) is read-only for organisation users: the backend answers 403 to its status,
// edit, comment, attachment, escalation, hand-over and task-link writes, so the page leaves those controls out.
const { refusal } = useRowWriteAccess()
const readOnlyReason = computed(() => refusal(localTicket.value, 'ticket'))

// ── Hand-over ───────────────────────────────────────────────────────────────
// The ticket goes to another person of its organisation: PUT through the BFF (assignedTo, checked by the backend
// against the ticket's organisation and recorded in the history with the caller).
const handoverName = ref('')
const isHandingOver = ref(false)

async function queryHandoverCandidates(_q: string): Promise<TargetItem[]> {
  try {
    return candidatePickerItems(await apiV1<unknown>('Technician/candidates'))
  } catch {
    return []
  }
}

/** The colleague picked in "Hand over to", waiting for the confirmation (a mis-tap must not hand the ticket away). */
const pendingHandover = ref<{ id: string, label: string } | null>(null)

function requestHandover(item: TargetItem | { id: string, label: string, isCustom: true }) {
  if (!localTicket.value || ('isCustom' in item && item.isCustom) || !item.id) return
  if (item.label === localTicket.value.assignedTechnicianName) return
  pendingHandover.value = { id: item.id, label: item.label }
}

function cancelHandover(open: boolean) {
  if (open) return
  pendingHandover.value = null
  handoverName.value = ''
}

async function confirmHandover() {
  const item = pendingHandover.value
  if (!item) return
  await handleHandover(item)
  pendingHandover.value = null
}

async function handleHandover(item: { id: string, label: string }) {
  if (!localTicket.value || !item.id) return
  isHandingOver.value = true
  try {
    await $fetch(`/api/tickets/${encodeURIComponent(localTicket.value.id)}`, {
      method: 'PATCH',
      body: { assignedTechnicianName: item.label, assignedTechnicianId: item.id, changeReason: 'Hand-over' }
    })
    toast.success(t('tickets.toast.handedOver', { name: item.label }))
    handoverName.value = ''
    await loadTicket()
  } catch (err) {
    // 400: not a member of the ticket's organisation; 403: a global ticket.
    toast.error(fetchErrorMessage(err, t('tickets.toast.handoverFailed')))
  } finally {
    isHandingOver.value = false
  }
}

async function handleQrPickup() {
  if (!localTicket.value) return
  try {
    await qrPickup(localTicket.value.id, currentUser.value)
    toast.success(t('tickets.toast.qrPickup', { name: currentUser.value }))
    await loadTicket()
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tickets.toast.qrPickupFailed')))
  }
}

// ── Comment & Timeline Handlers ─────────────────────────────────────────────
async function handleAddComment() {
  if (!localTicket.value) return
  const text = commentText.value.trim()
  if (!text && commentAttachments.value.length === 0) return

  isSubmittingComment.value = true
  try {
    const commentRes = await $fetch<{ success: boolean; comment: any }>(`/api/tickets/${localTicket.value.id}/comments`, {
      method: 'POST',
      body: {
        authorName: currentUser.value,
        content: text || 'Uploaded attachments'
      }
    })

    if (commentRes?.comment && commentAttachments.value.length > 0) {
      for (const att of commentAttachments.value) {
        await uploadTicketAttachment(localTicket.value.id, att, commentRes.comment.id).catch(e => console.warn('Comment attachment failed', e))
      }
    }

    toast.success(t('tickets.toast.commentPosted'))
    commentText.value = ''
    commentAttachments.value = []
    await loadTicket()
  } catch {
    toast.error(t('tickets.toast.commentFailed'))
  } finally {
    isSubmittingComment.value = false
  }
}
</script>

<template>
  <div class="space-y-6 pb-20">
    <!-- Loading State (also the server render: the ticket loads on the client) -->
    <SkeletonPanes v-if="isLoading && !localTicket" layout="detail" />

    <!-- Error State -->
    <div v-else-if="error" class="bg-rose-500/10 border border-rose-500/20 p-6 rounded-lg text-center space-y-3">
      <AlertTriangle class="size-5 shrink-0 text-rose-600 dark:text-rose-400" />
      <h3 class="text-base font-bold text-rose-700 dark:text-rose-300">{{ t('tickets.page.notFoundTitle') }}</h3>
      <p class="text-xs text-muted-foreground">{{ error }}</p>
      <NuxtLink to="/dashboard/tickets">
        <Button size="sm" variant="outline" class="text-xs mt-2">
          {{ t('tickets.page.backToList') }}
        </Button>
      </NuxtLink>
    </div>

    <!-- Main Content -->
    <div v-else-if="localTicket" class="space-y-6">

      <!-- Line-Stop Active Alarm Banner -->
      <div
        v-if="localTicket.isLineStop"
        class="p-4 rounded-lg bg-rose-600 text-white flex flex-col sm:flex-row sm:items-center justify-between gap-4 animate-in fade-in duration-200"
      >
        <div class="flex items-center gap-3">
          <Flame class="size-6 shrink-0 text-muted-foreground" />
          <div>
            <div class="flex items-center gap-2">
              <span class="text-xs font-semibold bg-white text-rose-700 px-2 py-0.5 rounded">
                {{ t('tickets.page.lineStop.badge') }}
              </span>
              <span class="text-xs font-mono opacity-90">
                {{ t('tickets.page.lineStop.duration', { minutes: localTicket.lineStopDurationMinutes || 0 }) }}
              </span>
            </div>
            <p class="text-sm font-bold mt-0.5">
              {{ t('tickets.page.lineStop.message', { station: stationFacts.name || shortId(localTicket.stationId) }) }}
            </p>
          </div>
        </div>

        <div class="flex items-center gap-2 shrink-0">
          <Badge variant="outline" class="border-white/40 text-white text-xs bg-white/10">
            {{ localTicket.responsibleDepartment || t('tickets.page.operations') }}
          </Badge>
        </div>
      </div>

      <!-- Lua UI extensions registered for the ticket target -->
      <DynamicUiExtensions
        zone="TicketDetails"
        :context="{ ticket_id: localTicket.id, machine_id: localTicket.stationId }"
        :ticket="localTicket as unknown as Record<string, unknown>"
      />

      <!-- Page Top Header -->
      <div class="flex flex-col lg:flex-row lg:items-center justify-between gap-4 pb-4 border-b border-border">
        <div class="space-y-1.5">
          <div class="flex items-center gap-2.5 flex-wrap">
            <Button as-child variant="ghost" size="icon" class="size-8 rounded-lg text-muted-foreground hover:text-foreground">
              <NuxtLink to="/dashboard/tickets" :aria-label="t('tickets.page.backToTickets')">
                <ArrowLeft class="size-4" aria-hidden="true" />
              </NuxtLink>
            </Button>

            <span class="font-mono text-sm font-bold text-indigo-600 dark:text-indigo-400 bg-indigo-500/10 px-2.5 py-1 rounded-lg border border-indigo-500/20">
              {{ localTicket.ticketNumber }}
            </span>

            <!-- Status Badge -->
            <Badge
              variant="outline"
              :class="[
                'text-xs font-bold px-2.5 py-0.5 flex items-center gap-1.5',
                ANDON_STYLES[getAndonColorForStatus(localTicket.status)].badgeClass
              ]"
            >
              <span
                class="size-2 rounded-full"
                :class="ANDON_STYLES[getAndonColorForStatus(localTicket.status)].dotClass"
              />
              <span>{{ tEnum('tickets.status', localTicket.status) }}</span>
              <span v-if="localTicket.status === 'Pending' && localTicket.pendingReason" class="font-normal opacity-80">
                ({{ tEnum('tickets.pendingReason', localTicket.pendingReason) }})
              </span>
            </Badge>

            <!-- Priority Badge -->
            <Badge
              variant="outline"
              :class="[
                'text-xs font-bold px-2.5 py-0.5',
                getAndonPriorityStyle(localTicket.priority).badgeClass
              ]"
            >
              {{ t('tickets.page.priorityBadge', { priority: tEnum('tickets.priority', localTicket.priority) }) }}
            </Badge>

            <!-- Category -->
            <Badge v-if="localTicket.category" variant="outline" class="text-xs bg-muted/30">
              {{ tEnum('tickets.category', localTicket.category) }}
            </Badge>

            <!-- SLA Timer Pill -->
            <div
              class="flex items-center gap-1.5 text-xs font-mono font-medium px-2.5 py-0.5 rounded-lg border"
              :class="slaDisplay.overdue ? 'bg-rose-500/10 text-rose-600 dark:text-rose-400 border-rose-500/30' : 'bg-muted/40 text-muted-foreground border-border'"
            >
              <Clock class="size-3.5" />
              <span>{{ slaDisplay.text }}</span>
            </div>
          </div>

          <h1 class="text-2xl font-bold tracking-tight text-foreground">
            {{ ticketTitleText(localTicket) }}
          </h1>

          <p
            v-if="localTicket.status === 'Pending' && localTicket.pendingDetails"
            class="text-xs text-amber-800 dark:text-amber-300"
            data-testid="ticket-pending-details"
          >
            {{ t('tickets.page.pendingDetails', { details: localTicket.pendingDetails }) }}
          </p>

          <div class="flex items-center gap-3 text-xs text-muted-foreground flex-wrap">
            <span>{{ t('tickets.page.reportedBy') }} <strong class="text-foreground">{{ localTicket.reportedByUserName || t('tickets.page.operator') }}</strong></span>
            <span>•</span>
            <span>{{ t('tickets.page.created', { time: formatDateTime(localTicket.createdAt) }) }}</span>
            <span v-if="localTicket.updatedAt && localTicket.updatedAt !== localTicket.createdAt">
              {{ t('tickets.page.updated', { time: formatTime(localTicket.updatedAt) }) }}
            </span>
          </div>
        </div>

        <!-- Primary Action Transition Bar -->
        <div v-if="!readOnlyReason" class="flex items-center gap-2 flex-wrap" data-testid="ticket-actions">
          <!-- Start Work (Open -> InProgress) -->
          <Button
            v-if="localTicket.status === 'Open'"
            size="sm"
            @click="handleStartWork"
            :disabled="isChangingStatus"
            class="bg-blue-600 hover:bg-blue-700 text-white font-semibold text-xs h-9 px-3.5 rounded-lg gap-1.5 cursor-pointer"
          >
            <Play class="size-3.5" />
            <span>{{ t('tickets.actions.startWork') }}</span>
          </Button>

          <!-- Put on Hold (InProgress -> Pending) -->
          <Button
            v-if="localTicket.status === 'InProgress'"
            size="sm"
            variant="outline"
            @click="showPendingForm = !showPendingForm"
            class="border-amber-500/40 text-amber-800 dark:text-amber-400 hover:bg-amber-500/10 font-semibold text-xs h-9 px-3.5 rounded-lg gap-1.5 cursor-pointer"
          >
            <Clock class="size-3.5" />
            <span>{{ t('tickets.actions.hold') }}</span>
          </Button>

          <!-- Resume Work (Pending -> InProgress) -->
          <Button
            v-if="localTicket.status === 'Pending'"
            size="sm"
            @click="handleResume(false)"
            :disabled="isChangingStatus"
            data-testid="ticket-resume-button"
            :title="assignedToSomeoneElse ? t('tickets.actions.keepsWith', { name: localTicket.assignedTechnicianName }) : undefined"
            class="bg-blue-600 hover:bg-blue-700 text-white font-semibold text-xs h-9 px-3.5 rounded-lg gap-1.5 cursor-pointer"
          >
            <Play class="size-3.5" />
            <span>{{ t('tickets.actions.resume') }}</span>
          </Button>
          <Button
            v-if="localTicket.status === 'Pending' && assignedToSomeoneElse"
            size="sm"
            variant="outline"
            @click="handleResume(true)"
            :disabled="isChangingStatus"
            data-testid="ticket-takeover-resume-button"
            class="text-xs h-9 px-3.5 rounded-lg gap-1.5 cursor-pointer"
          >
            <span>{{ t('tickets.actions.takeOverResume') }}</span>
          </Button>

          <!-- Resolve Incident -->
          <Button
            v-if="localTicket.status === 'InProgress' || localTicket.status === 'Pending'"
            size="sm"
            data-testid="ticket-resolve-button"
            @click="showResolveDialog = true"
            class="bg-emerald-600 hover:bg-emerald-700 text-white font-semibold text-xs h-9 px-3.5 rounded-lg gap-1.5 cursor-pointer"
          >
            <CheckCircle2 class="size-3.5" />
            <span>{{ t('tickets.actions.resolve') }}</span>
          </Button>

          <!-- Close Ticket -->
          <span v-if="localTicket.status === 'Resolved'" :title="closureGateState.reason ?? undefined">
            <Button
              size="sm"
              @click="handleCloseTicket"
              :disabled="isChangingStatus || !closureGateState.canClose"
              data-testid="ticket-close-button"
              class="bg-slate-700 hover:bg-slate-800 text-white font-semibold text-xs h-9 px-3.5 rounded-lg gap-1.5 cursor-pointer"
            >
              <span>{{ t('tickets.actions.close') }}</span>
            </Button>
          </span>

          <!-- Reopen -->
          <Button
            v-if="localTicket.status === 'Closed' || localTicket.status === 'Resolved'"
            size="sm"
            variant="outline"
            @click="handleReopenTicket"
            :disabled="isChangingStatus"
            class="border-border text-xs h-9 px-3 rounded-lg gap-1.5 cursor-pointer"
          >
            <RotateCcw class="size-3.5" />
            <span>{{ t('tickets.actions.reopen') }}</span>
          </Button>

          <!-- Escalate Trigger -->
          <Button
            v-if="!localTicket.isEscalated && localTicket.status !== 'Closed'"
            size="sm"
            variant="outline"
            @click="escalationPanel?.openEscalate()"
            class="border-rose-500/30 text-rose-700 dark:text-rose-400 hover:bg-rose-500/10 font-semibold text-xs h-9 px-3 rounded-lg gap-1.5 cursor-pointer"
          >
            <AlertTriangle class="size-3.5" />
            <span>{{ t('tickets.actions.escalate') }}</span>
          </Button>
        </div>
      </div>

      <ReadOnlyNotice v-if="readOnlyReason" :message="readOnlyReason" />

      <!-- Escalation: below the ticket's title (r9 G5): matrix ladder, current level, countdown to the next level, history, actions -->
      <TicketEscalationPanel
        ref="escalationPanel"
        :ticket-id="localTicket.id"
        :revision="serverRevision"
        :can-act="localTicket.status !== 'Closed' && !readOnlyReason"
        @changed="loadTicket()"
      />

      <!-- Closing note: the structured block of a resolved or closed ticket (or of a reopened one that has a note) -->
      <TicketClosingNoteCard
        v-if="localTicket.closingNote || localTicket.status === 'Resolved' || localTicket.status === 'Closed'"
        :ticket-id="localTicket.id"
        :note="localTicket.closingNote"
        :can-edit="!readOnlyReason"
        @changed="loadTicket()"
      />
      <TicketResolveDialog
        v-model:open="showResolveDialog"
        :ticket="localTicket"
        @resolved="onResolved"
      />

      <!-- Critical Line-Stop Production Stoppage Banner -->
      <div
        v-if="localTicket.isLineStop"
        class="p-4 rounded-lg border-2 border-rose-500/60 bg-rose-950/40 text-rose-300 flex items-center justify-between gap-4"
      >
        <div class="flex items-center gap-3">
          <Flame class="size-6 shrink-0 text-rose-400" />
          <div>
            <div class="font-semibold text-sm text-rose-400 flex items-center gap-2">
              <span>{{ t('tickets.page.lineStop.alarmTitle') }}</span>
            </div>
            <div class="text-xs text-rose-300/80 font-mono mt-0.5">
              {{ t('tickets.page.lineStop.alarmStation', { station: stationFacts.name || shortId(localTicket.stationId) }) }}
            </div>
          </div>
        </div>
        <Badge variant="outline" class="border-rose-500/50 text-rose-400 bg-rose-500/20 text-xs font-mono font-bold px-3 py-1">
          {{ t('tickets.page.lineStop.active') }}
        </Badge>
      </div>

      <!-- Collapsible Pending Dialog Inline Form -->
      <Card v-if="showPendingForm" class="border-amber-500/30 bg-amber-500/5 animate-in fade-in duration-200">
        <CardHeader class="pb-3 pt-4 px-5">
          <div class="flex items-center justify-between">
            <div class="flex items-center gap-2 text-amber-800 dark:text-amber-400 font-bold text-sm">
              <Clock class="size-4" />
              <span>{{ t('tickets.pending.formTitle') }}</span>
            </div>
            <Button variant="ghost" size="sm" @click="showPendingForm = false" class="size-7 p-0" :aria-label="t('common.actions.close')">
              <X class="size-4" />
            </Button>
          </div>
        </CardHeader>
        <CardContent class="px-5 pb-4 space-y-3">
          <div class="grid grid-cols-1 sm:grid-cols-2 gap-3 text-xs">
            <div>
              <label class="block text-2xs font-bold text-muted-foreground mb-1">
                {{ t('tickets.pending.reason') }}
              </label>
              <ChipGroup
                v-model="pendingReason"
                :aria-label="t('tickets.pending.reason')"
                :options="(['Parts', 'ExternalOk', 'Action', 'SignOff', 'Custom'] as const).map(value => ({ value, label: t(`tickets.pending.option.${value}`) }))"
              />
            </div>
            <div>
              <label class="block text-2xs font-bold text-muted-foreground mb-1">
                {{ t('tickets.pending.details') }}
              </label>
              <Input
                v-model="pendingDetails"
                :placeholder="t('tickets.pending.detailsPlaceholder')"
                class="h-8 text-xs bg-background"
              />
            </div>
          </div>
          <div class="flex justify-end gap-2 pt-2 border-t border-amber-500/20">
            <Button size="sm" variant="ghost" @click="showPendingForm = false" class="text-xs h-7">{{ t('common.actions.cancel') }}</Button>
            <Button
              size="sm"
              @click="handleConfirmPending"
              :disabled="isChangingStatus"
              class="bg-amber-600 hover:bg-amber-500 text-white font-bold text-xs h-7 px-4 cursor-pointer"
            >
              {{ t('tickets.pending.confirm') }}
            </Button>
          </div>
        </CardContent>
      </Card>

      <!-- Detail Grid -->
      <div class="grid grid-cols-1 lg:grid-cols-12 gap-6 items-start">

        <!-- Left: Incident Narrative, Timeline & Activity -->
        <div class="lg:col-span-8 space-y-6">

          <!-- Description Card -->
          <Card class="border-border bg-card">
            <CardHeader class="pb-3">
              <CardTitle class="text-sm font-bold">{{ t('tickets.page.description.title') }}</CardTitle>
            </CardHeader>
            <CardContent class="space-y-4">
              <p class="text-xs text-foreground leading-relaxed whitespace-pre-wrap">
                {{ ticketDescriptionText(localTicket) || t('tickets.page.description.empty') }}
              </p>

              <!-- SFC Serial & Error Code Tagging -->
              <div class="flex items-center gap-3 pt-3 border-t border-border flex-wrap text-xs">
                <div v-if="localTicket.errorCode" class="flex items-center gap-1.5 font-mono">
                  <span class="text-muted-foreground font-semibold">{{ t('tickets.page.description.errorCode') }}</span>
                  <Badge variant="outline" class="font-bold border-indigo-500/30 text-indigo-600 dark:text-indigo-400 bg-indigo-500/10">
                    {{ localTicket.errorCode }}
                  </Badge>
                </div>

                <div v-if="localTicket.errorGroup" class="flex items-center gap-1.5 font-mono">
                  <span class="text-muted-foreground font-semibold">{{ t('tickets.page.description.group') }}</span>
                  <span class="text-foreground font-medium">{{ localTicket.errorGroup }}</span>
                </div>

                <div v-if="localTicket.sfc" class="flex items-center gap-1.5 font-mono">
                  <span class="text-muted-foreground font-semibold">{{ t('tickets.page.description.sfc') }}</span>
                  <Badge variant="outline" class="border-cyan-500/30 text-cyan-600 dark:text-cyan-400 bg-cyan-500/10">
                    {{ localTicket.sfc }}
                  </Badge>
                </div>

                <div v-if="localTicket.tags && localTicket.tags.length > 0" class="flex items-center gap-1.5 flex-wrap">
                  <span class="text-muted-foreground font-semibold">{{ t('tickets.page.description.tags') }}</span>
                  <Badge
                    v-for="tg in localTicket.tags"
                    :key="tg"
                    variant="outline"
                    class="text-xs font-mono py-0 px-2 bg-muted/40"
                  >
                    {{ tg }}
                  </Badge>
                </div>
              </div>
            </CardContent>
          </Card>

          <!-- Attachments Gallery Card -->
          <Card class="border-border bg-card">
            <CardHeader class="pb-3 flex flex-row items-center justify-between">
              <div>
                <CardTitle class="text-sm font-bold flex items-center gap-2">
                  <Paperclip class="size-4 text-muted-foreground" />
                  <span>{{ t('tickets.page.attachments.title') }}</span>
                  <Badge variant="outline" class="text-xs ml-1 font-mono">
                    {{ localTicket.attachments?.length || 0 }}
                  </Badge>
                </CardTitle>
                <CardDescription class="text-xs">
                  {{ t('tickets.page.attachments.description') }}
                </CardDescription>
              </div>
            </CardHeader>
            <CardContent>
              <div v-if="!localTicket.attachments || localTicket.attachments.length === 0" class="text-xs text-muted-foreground italic py-3">
                {{ t('tickets.page.attachments.empty') }}
              </div>
              <div v-else class="grid grid-cols-2 sm:grid-cols-4 gap-3">
                <div
                  v-for="att in localTicket.attachments"
                  :key="att.id"
                  class="group relative border border-border rounded-lg overflow-hidden bg-muted/20 hover:border-primary transition-colors cursor-pointer"
                  @click="previewImage = { url: att.url, name: att.fileName }"
                >
                  <img
                    :src="att.url"
                    :alt="att.fileName"
                    class="w-full h-28 object-cover transition-transform duration-200"
                  />
                  <div class="p-2 bg-card border-t border-border text-xs truncate font-medium">
                    {{ att.fileName }}
                  </div>
                  <div class="absolute inset-0 bg-black/40 opacity-0 group-hover:opacity-100 transition-opacity flex items-center justify-center text-white">
                    <ZoomIn class="size-5" />
                  </div>
                </div>
              </div>

              <!-- Inline Lightbox / Expanded Preview (Zero Blocking Backdrop) -->
              <div
                v-if="previewImage"
                class="mt-4 p-4 border border-border rounded-lg bg-muted/30 relative animate-in fade-in duration-200"
              >
                <div class="flex items-center justify-between pb-2 mb-3 border-b border-border">
                  <span class="text-xs font-bold text-foreground truncate">{{ previewImage.name }}</span>
                  <Button variant="ghost" size="sm" @click="previewImage = null" class="size-6 p-0" :aria-label="t('tickets.page.attachments.closePreview')">
                    <X class="size-3.5" />
                  </Button>
                </div>
                <div class="flex justify-center bg-black/10 dark:bg-black/40 rounded-lg p-2 overflow-hidden max-h-96">
                  <img :src="previewImage.url" :alt="previewImage.name" class="max-h-88 object-contain rounded-lg" />
                </div>
              </div>
            </CardContent>
          </Card>

          <!-- Timeline & Comments Feed Card -->
          <Card class="border-border bg-card">
            <CardHeader class="pb-3">
              <CardTitle class="text-sm font-bold flex items-center gap-2">
                <MessageSquare class="size-4 text-indigo-500" />
                <span>{{ t('tickets.page.timeline.title') }}</span>
              </CardTitle>
              <CardDescription class="text-xs">
                {{ t('tickets.page.timeline.description') }}
              </CardDescription>
            </CardHeader>
            <CardContent class="space-y-4">
              <!-- Notes and the events the ticket records (reported, started, resolved, escalation, history), oldest first -->
              <div class="space-y-3" data-testid="ticket-timeline">
                <div
                  v-if="!localTicket.comments || localTicket.comments.length === 0"
                  class="text-xs text-muted-foreground italic py-2"
                >
                  {{ t('tickets.page.timeline.empty') }}
                </div>

                <template v-for="entry in timeline" :key="entry.id">
                  <div
                    v-if="entry.kind === 'event'"
                    class="flex items-baseline justify-between gap-3 px-3.5 py-1.5 text-xs text-muted-foreground border-l-2 border-border"
                    data-testid="ticket-timeline-event"
                  >
                    <span class="min-w-0">
                      <strong class="text-foreground font-semibold">{{ entry.title }}</strong>
                      <span v-if="entry.by"> · {{ entry.by }}</span>
                      <span v-if="entry.detail" class="block truncate" :title="entry.detail">{{ entry.detail }}</span>
                    </span>
                    <span class="shrink-0 text-2xs font-mono">{{ formatDateTime(entry.at) }}</span>
                  </div>
                  <div
                    v-else
                    class="p-3.5 rounded-lg border border-border bg-muted/20 space-y-1.5"
                  >
                    <div class="flex items-center justify-between text-xs">
                      <div class="flex items-center gap-2">
                        <div class="size-6 rounded-full bg-indigo-500/10 text-indigo-600 dark:text-indigo-400 flex items-center justify-center font-bold text-xs">
                          {{ entry.comment.authorName ? entry.comment.authorName.charAt(0).toUpperCase() : 'U' }}
                        </div>
                        <span class="font-bold text-foreground">{{ entry.comment.authorName }}</span>
                        <Badge v-if="entry.comment.transition" variant="outline" class="text-xs font-mono">
                          {{ tEnum('tickets.status', entry.comment.transition.fromStatus) }} → {{ tEnum('tickets.status', entry.comment.transition.toStatus) }}
                        </Badge>
                      </div>
                      <span class="text-muted-foreground text-2xs font-mono">
                        {{ formatDateTime(entry.comment.createdAt) }}
                      </span>
                    </div>
                    <!-- Mentions are kept as written but not resolved for ticket notes: shown as plain @name -->
                    <p class="text-xs text-foreground whitespace-pre-wrap pl-8" data-testid="ticket-comment-text">
                      {{ mentionsAsPlainText(entry.comment.content) }}
                    </p>
                  </div>
                </template>
              </div>

              <!-- New Comment Box -->
              <div v-if="!readOnlyReason" class="pt-3 border-t border-border space-y-3" data-testid="ticket-comment-box">
                <label for="ticket-note" class="block text-2xs font-semibold text-muted-foreground">
                  {{ t('tickets.page.comment.label') }}
                </label>
                <MentionTextarea
                  id="ticket-note"
                  v-model="commentText"
                  :rows="3"
                  :disabled="isSubmittingComment"
                  :placeholder="t('tickets.page.comment.placeholder')"
                  class="text-xs"
                  data-testid="ticket-note-input"
                  @submit="handleAddComment"
                />

                <div class="flex items-center justify-between">
                  <div class="flex items-center gap-2 text-xs text-muted-foreground">
                    <User class="size-3.5" />
                    <span>{{ t('tickets.page.comment.postingAs') }} <strong class="text-foreground">{{ currentUser }}</strong></span>
                  </div>

                  <Button
                    size="sm"
                    @click="handleAddComment"
                    :disabled="isSubmittingComment || (!commentText.trim() && commentAttachments.length === 0)"
                    class="bg-primary hover:bg-primary/90 text-primary-foreground font-semibold text-xs h-8 px-4 rounded-lg gap-1.5 cursor-pointer"
                  >
                    <Send class="size-3.5" />
                    <span>{{ isSubmittingComment ? t('tickets.page.comment.posting') : t('tickets.page.comment.post') }}</span>
                  </Button>
                </div>
              </div>
            </CardContent>
          </Card>

          <TicketServiceLog v-if="localTicket.id" :ticket-id="localTicket.id" />
        </div>

        <!-- Right: Equipment, Ownership & Live Telemetry -->
        <div class="lg:col-span-4 space-y-6">

          <!-- Equipment & Physical Cell Details -->
          <Card class="border-border bg-card">
            <CardHeader class="pb-3">
              <CardTitle class="text-sm font-bold flex items-center gap-2">
                <Factory class="size-4 text-indigo-500" />
                <span>{{ t('tickets.page.equipment.title') }}</span>
              </CardTitle>
            </CardHeader>
            <CardContent class="space-y-3 text-xs">
              <div class="flex justify-between items-center py-1 border-b border-border">
                <span class="text-muted-foreground">{{ t('tickets.page.equipment.station') }}</span>
                <NuxtLink
                  v-if="localTicket.stationId"
                  :to="`/dashboard/machines/${encodeURIComponent(localTicket.stationId)}`"
                  class="font-medium text-indigo-600 dark:text-indigo-400 hover:underline text-right truncate max-w-44"
                  data-testid="ticket-station-link"
                >{{ stationFacts.name || shortId(localTicket.stationId) }}</NuxtLink>
                <span v-else class="text-muted-foreground">—</span>
              </div>
              <div class="flex justify-between items-center py-1 border-b border-border">
                <span class="text-muted-foreground">{{ t('tickets.page.equipment.controller') }}</span>
                <span class="font-mono text-foreground text-right truncate max-w-44">{{ stationFacts.controller || (localTicket.controllerId ? shortId(localTicket.controllerId) : '—') }}</span>
              </div>
              <div class="flex justify-between items-center py-1 border-b border-border">
                <span class="text-muted-foreground">{{ t('tickets.page.equipment.machineType') }}</span>
                <span class="text-foreground">{{ stationFacts.machineType ? enumLabel(stationFacts.machineType) : '—' }}</span>
              </div>
              <div class="flex justify-between items-center py-1">
                <span class="text-muted-foreground">{{ t('tickets.page.equipment.line') }}</span>
                <span v-if="stationFacts.lineName" class="text-foreground text-right truncate max-w-44">{{ stationFacts.lineName }}</span>
                <span v-else-if="stationFacts.lineId" class="font-mono text-muted-foreground" :title="stationFacts.lineId">{{ shortId(stationFacts.lineId) }}</span>
                <span v-else class="text-muted-foreground">—</span>
              </div>
            </CardContent>
          </Card>

          <!-- Assigned Specialist & Ownership -->
          <Card class="border-border bg-card">
            <CardHeader class="pb-3">
              <CardTitle class="text-sm font-bold flex items-center gap-2">
                <UserCheck class="size-4 text-indigo-500" />
                <span>{{ t('tickets.page.assignee.title') }}</span>
              </CardTitle>
            </CardHeader>
            <CardContent class="space-y-3.5 text-xs">
              <div class="flex items-center gap-3 p-3 rounded-lg bg-muted/30 border border-border">
                <div class="size-10 rounded-lg bg-indigo-500/10 text-indigo-600 dark:text-indigo-400 border border-indigo-500/20 flex items-center justify-center font-bold text-sm shrink-0">
                  {{ assigneeName(localTicket.assignedTechnicianName) ? assigneeName(localTicket.assignedTechnicianName).charAt(0).toUpperCase() : '?' }}
                </div>
                <div class="min-w-0 flex-1">
                  <div class="font-bold text-foreground truncate">
                    {{ assigneeName(localTicket.assignedTechnicianName) || t('tickets.page.assignee.unassigned') }}
                  </div>
                  <div class="text-2xs text-muted-foreground">
                    {{ localTicket.responsibleDepartment || t('tickets.page.operationsFloor') }}
                  </div>
                </div>
              </div>

              <!-- Quick Assignment Actions: a Closed ticket is reopened first (the backend refuses them, 409 TicketAlreadyClosed). -->
              <p v-if="localTicket.status === 'Closed'" class="text-xs text-muted-foreground" data-testid="ticket-closed-actions-note">
                {{ t('tickets.page.assignee.closedNote') }}
              </p>
              <div v-else-if="!readOnlyReason" class="space-y-2">
                <Button
                  v-if="!localTicket.assignedTechnicianName || localTicket.assignedTechnicianName !== currentUser"
                  size="sm"
                  variant="outline"
                  @click="handleSelfAssign"
                  class="w-full text-xs font-semibold h-8 rounded-lg gap-1.5 cursor-pointer"
                >
                  <UserCheck class="size-3.5 text-indigo-500" />
                  <span>{{ t('tickets.page.assignee.claim', { name: currentUser }) }}</span>
                </Button>

                <Button
                  size="sm"
                  variant="outline"
                  @click="handleQrPickup"
                  class="w-full text-xs font-semibold h-8 rounded-lg gap-1.5 border-indigo-500/30 text-indigo-600 dark:text-indigo-400 hover:bg-indigo-500/10 cursor-pointer"
                >
                  <QrCode class="size-3.5" />
                  <span>{{ t('tickets.page.assignee.qrPickup') }}</span>
                </Button>

                <div data-testid="ticket-handover">
                  <label class="block text-2xs font-semibold text-muted-foreground mb-1">{{ t('tickets.page.handover.label') }}</label>
                  <SearchableTargetCombobox
                    v-model="handoverName"
                    :placeholder="t('tickets.page.handover.placeholder')"
                    :category-label="t('tickets.page.handover.people')"
                    icon-type="user"
                    :allow-custom="false"
                    :disabled="isHandingOver"
                    :query-fn="queryHandoverCandidates"
                    @select="requestHandover"
                  />
                  <ConfirmActionDialog
                    :open="!!pendingHandover"
                    :title="t('tickets.page.handover.confirmTitle', { number: localTicket.ticketNumber, name: pendingHandover?.label ?? '' })"
                    :description="t('tickets.page.handover.confirmDescription', { name: pendingHandover?.label ?? '', current: isUnassigned ? t('tickets.page.handover.nobody') : localTicket.assignedTechnicianName })"
                    :confirm-label="t('tickets.page.handover.confirm')"
                    confirm-variant="default"
                    :busy="isHandingOver"
                    @update:open="cancelHandover"
                    @confirm="confirmHandover"
                  />
                </div>
              </div>
            </CardContent>
          </Card>

          <TicketLinkedTasksPanel
            :ticket-id="localTicket.id"
            :ticket-status="localTicket.status"
            :ticket-priority="localTicket.priority"
            :readonly="!!readOnlyReason"
            @gate="closureGateState = $event"
            @ticket-changed="loadTicket"
          />

          <MentionedInTasksPanel kind="ticket" :id="localTicket.id" />

          <!-- Machine-raised alarm context (PLC / controller) -->
          <Card
            v-if="localTicket.alarmCode || localTicket.errorResolution || localTicket.controllerSource || localTicket.telemetryProbes?.length"
            class="border-border bg-card"
          >
            <CardHeader class="pb-3">
              <CardTitle class="text-sm font-bold flex items-center gap-2">
                <Activity class="size-4 text-rose-500" />
                <span>{{ t('tickets.page.alarm.title') }}</span>
              </CardTitle>
            </CardHeader>
            <CardContent class="space-y-3 font-mono text-xs">
              <TicketErrorDefinitionCard :ticket="localTicket" />
              <dl class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
                <template v-if="localTicket.alarmCode">
                  <dt class="text-muted-foreground">{{ t('tickets.page.alarm.code') }}</dt>
                  <dd class="text-foreground font-semibold">{{ localTicket.alarmCode }}</dd>
                </template>
                <template v-if="localTicket.plcErrorId">
                  <dt class="text-muted-foreground">{{ t('tickets.page.alarm.plcError') }}</dt>
                  <dd class="text-foreground">{{ localTicket.plcErrorId }}</dd>
                </template>
                <template v-if="localTicket.controllerSource">
                  <dt class="text-muted-foreground">{{ t('tickets.page.alarm.controller') }}</dt>
                  <dd class="text-foreground break-all">{{ localTicket.controllerSource }}</dd>
                </template>
                <template v-if="localTicket.targetComponentBmk">
                  <dt class="text-muted-foreground">{{ t('tickets.page.alarm.component') }}</dt>
                  <dd class="text-foreground">{{ localTicket.targetComponentBmk }}</dd>
                </template>
              </dl>
              <!-- Cells keep a gap and the numbers stay on one line; the probe name and the state wrap in a narrow card. -->
              <table v-if="localTicket.telemetryProbes?.length" class="w-full text-xs">
                <caption class="sr-only">{{ t('tickets.page.alarm.probesCaption') }}</caption>
                <thead>
                  <tr class="text-muted-foreground text-left border-b border-border">
                    <th scope="col" class="py-1 pr-2 font-semibold">{{ t('tickets.page.alarm.probe') }}</th>
                    <th scope="col" class="py-1 px-2 font-semibold text-right">{{ t('tickets.page.alarm.value') }}</th>
                    <th scope="col" class="py-1 px-2 font-semibold text-right">{{ t('tickets.page.alarm.nominal') }}</th>
                    <th scope="col" class="py-1 pl-2 font-semibold text-right">{{ t('tickets.page.alarm.status') }}</th>
                  </tr>
                </thead>
                <tbody>
                  <tr v-for="probe in localTicket.telemetryProbes" :key="probe.probeId || probe.datapointKey" class="border-b border-border">
                    <td class="py-1 pr-2 break-words" :title="probe.datapointKey">{{ probe.metricName || probe.datapointKey }}</td>
                    <td class="py-1 px-2 text-right text-foreground font-semibold whitespace-nowrap">
                      {{ probe.numericValue ?? probe.stringValue ?? '-' }}<span v-if="probe.unit"> {{ probe.unit }}</span>
                    </td>
                    <td class="py-1 px-2 text-right text-muted-foreground whitespace-nowrap">
                      <template v-if="probe.nominalLow != null || probe.nominalHigh != null">{{ probe.nominalLow ?? '-' }} .. {{ probe.nominalHigh ?? '-' }}</template>
                      <template v-else>-</template>
                    </td>
                    <td class="py-1 pl-2 text-right" :class="probeWithinLimits(probe.triggerStatus) ? 'text-emerald-600 dark:text-emerald-400' : 'text-rose-600 dark:text-rose-400'">
                      {{ tEnum('tickets.page.alarm.triggerStatus', probe.triggerStatus) }}
                    </td>
                  </tr>
                </tbody>
              </table>
            </CardContent>
          </Card>

          <!-- Telemetry & Diagnostic Snapshot -->
          <Card v-if="localTicket.telemetrySnapshot" class="border-border bg-card">
            <CardHeader class="pb-3">
              <CardTitle class="text-sm font-bold flex items-center gap-2">
                <Activity class="size-4 text-cyan-500" />
                <span>{{ t('tickets.page.telemetry.title') }}</span>
              </CardTitle>
            </CardHeader>
            <CardContent class="space-y-2 font-mono text-xs">
              <div
                v-for="(val, key) in (localTicket.telemetrySnapshot.metrics || localTicket.telemetrySnapshot)"
                :key="key"
                class="flex justify-between items-center py-1 border-b border-border"
              >
                <span class="text-muted-foreground text-2xs">{{ key }}:</span>
                <span class="text-foreground font-semibold">{{ val }}</span>
              </div>
            </CardContent>
          </Card>

        </div>
      </div>

    </div>
  </div>
</template>
