<script setup lang="ts">
/**
 * Read-only view of one of the station's tickets on the kiosk. Rendered inline in place of the ticket
 * list (the app has no modal overlays); the kiosk cannot change a ticket, only show it and its QR code.
 */
import { computed, ref, watch } from 'vue'
import { ArrowLeft, Lock, QrCode, Zap } from 'lucide-vue-next'
import TerminalQrCard from '~/components/terminal/TerminalQrCard.vue'
import {
  formatTerminalTime,
  terminalCheckInLabel,
  terminalPriorityClass,
  type TerminalStation,
  type TerminalTicket
} from '~/utils/terminalTicketView'
import { useAppI18n } from '~/composables/useAppI18n'
import { ticketDescriptionText, ticketTitleText } from '~/utils/ticketGeneratedText'

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

const props = defineProps<{
  ticket: TerminalTicket
  station: TerminalStation
  /** Tighter spacing and a smaller QR code for the compact overlay window. */
  compact?: boolean
}>()

const emit = defineEmits<{ (e: 'close'): void }>()

const showQr = ref(false)
watch(() => props.ticket.id, () => { showQr.value = false })

const facts = computed(() => {
  const tk = props.ticket
  const rows: { label: string; value: string }[] = [
    { label: t('kiosk.detail.reported'), value: formatTerminalTime(tk.createdAt) || '—' },
    { label: t('kiosk.detail.assignedTo'), value: tk.assignedTechnicianName || t('kiosk.detail.notAssigned') },
    { label: t('kiosk.detail.technicianOnSite'), value: terminalCheckInLabel(tk.qrScannedAt) }
  ]
  // Shown only when the server sent them (the station view has no update time).
  if (tk.updatedAt) rows.splice(1, 0, { label: t('kiosk.detail.updated'), value: formatTerminalTime(tk.updatedAt) || '—' })
  if (tk.startedAt) rows.push({ label: t('kiosk.detail.workStarted'), value: formatTerminalTime(tk.startedAt) || '—' })
  if (tk.resolvedAt) rows.push({ label: t('kiosk.detail.resolved'), value: formatTerminalTime(tk.resolvedAt) || '—' })
  if (tk.errorCode) rows.push({ label: t('kiosk.detail.alarm'), value: tk.errorCode })
  if (tk.category) rows.push({ label: t('kiosk.detail.category'), value: tEnum('tickets.category', tk.category) })
  if (tk.issueType) rows.push({ label: t('kiosk.detail.type'), value: tEnum('tickets.issueType', tk.issueType) })
  if (tk.reportedByUserName) rows.push({ label: t('kiosk.detail.reportedBy'), value: tk.reportedByUserName })
  if (tk.pendingReason) rows.push({ label: t('kiosk.detail.waitingFor'), value: tEnum('tickets.pendingReason', tk.pendingReason) })
  return rows
})
</script>

<template>
  <section
    data-testid="terminal-ticket-detail"
    class="w-full"
    :aria-label="t('kiosk.detail.label', { number: ticket.ticketNumber })"
  >
    <div class="flex items-center justify-between gap-2">
      <button
        type="button"
        data-testid="terminal-ticket-back"
        class="h-10 px-3 rounded-lg border border-slate-700 text-slate-200 text-xs font-bold flex items-center gap-1.5 cursor-pointer hover:border-slate-500"
        @click="emit('close')"
      >
        <ArrowLeft class="w-4 h-4" />
        {{ t('kiosk.detail.back') }}
      </button>
      <span class="text-2xs font-mono text-slate-500 flex items-center gap-1">
        <Lock class="w-3 h-3" />
        {{ t('kiosk.detail.readOnly') }}
      </span>
    </div>

    <div class="mt-3">
      <div class="flex flex-wrap items-center gap-2">
        <span class="text-xs font-mono font-bold text-cyan-400">{{ ticket.ticketNumber }}</span>
        <span class="text-2xs px-1.5 py-0.5 rounded border font-bold" :class="terminalPriorityClass(ticket.priority)">
          {{ tEnum('tickets.priority', ticket.priority) }}
        </span>
        <span class="text-2xs font-mono font-semibold px-2 py-0.5 rounded bg-slate-800 text-slate-200" data-testid="terminal-ticket-status">
          {{ tEnum('tickets.status', ticket.status) }}
        </span>
        <span
          v-if="ticket.isLineStop"
          class="text-2xs px-1.5 py-0.5 rounded border border-red-500/50 bg-red-500/10 text-red-300 font-bold flex items-center gap-1"
        >
          <Zap class="w-3 h-3" />
          {{ t('kiosk.detail.lineStop') }}
        </span>
      </div>
      <h3 class="font-semibold text-white mt-1 leading-snug" :class="compact ? 'text-sm' : 'text-base'">{{ ticketTitleText(ticket) }}</h3>
    </div>

    <dl class="mt-3 grid grid-cols-2 gap-x-3 gap-y-2">
      <div v-for="f in facts" :key="f.label" class="min-w-0">
        <dt class="text-xs font-medium text-slate-500">{{ f.label }}</dt>
        <dd class="text-xs text-slate-200 font-mono truncate">{{ f.value }}</dd>
      </div>
    </dl>

    <p
      v-if="ticket.description"
      data-testid="terminal-ticket-description"
      class="mt-3 text-sm text-slate-300 whitespace-pre-line"
    >{{ ticketDescriptionText(ticket) }}</p>

    <div v-if="ticket.comments?.length" class="mt-3">
      <div class="text-2xs font-bold text-slate-500 mb-1">{{ t('kiosk.detail.latestNotes') }}</div>
      <ul class="space-y-1.5">
        <li
          v-for="(c, i) in ticket.comments"
          :key="`${c.createdAt}-${i}`"
          class="bg-slate-950/60 border border-slate-800 rounded-lg px-2.5 py-1.5"
        >
          <div class="text-2xs font-mono text-slate-500">{{ c.authorName }} · {{ formatTerminalTime(c.createdAt) }}</div>
          <div class="text-xs text-slate-300 whitespace-pre-line">{{ c.content }}</div>
        </li>
      </ul>
    </div>

    <button
      type="button"
      data-testid="terminal-ticket-qr"
      :aria-pressed="showQr"
      class="mt-4 w-full min-h-[52px] rounded-lg border-2 border-cyan-500/60 bg-cyan-500/10 text-cyan-100 font-semibold flex items-center justify-center gap-2 cursor-pointer hover:bg-cyan-500/20"
      @click="showQr = !showQr"
    >
      <QrCode class="w-5 h-5" />
      {{ showQr ? t('kiosk.detail.hideQr') : t('kiosk.detail.showQr') }}
    </button>
    <TerminalQrCard
      v-if="showQr"
      class="mt-3"
      :station="station"
      :ticket="ticket"
      :compact="compact"
      @close="showQr = false"
    />
  </section>
</template>
