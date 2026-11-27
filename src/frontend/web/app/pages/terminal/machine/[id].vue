<script setup lang="ts">
import { ref, computed, watch, onMounted, onUnmounted } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import {
  ShieldAlert,
  AlertTriangle,
  Flame,
  Cpu,
  Activity,
  Radio,
  Clock,
  Wrench,
  Gauge,
  Thermometer,
  Layers,
  Lock,
  KeyRound,
  Send,
  Zap,
  Check,
  Server,
  Maximize2,
  Minimize2,
  QrCode
} from 'lucide-vue-next'
import TerminalAckModal from '~/components/terminal/TerminalAckModal.vue'
import LanguageSwitcher from '~/components/common/LanguageSwitcher.vue'
import { useAppI18n, type MessageKey } from '~/composables/useAppI18n'
import TerminalQrCard from '~/components/terminal/TerminalQrCard.vue'
import TerminalTicketDetail from '~/components/terminal/TerminalTicketDetail.vue'
import type { TerminalTicket } from '~/utils/terminalTicketView'
import { toast } from 'vue-sonner'
import { resolveTerminalLayout } from '~/utils/terminalLayout'
import { describeTerminalLoadError, isDevBypass, needsTerminalPairing, terminalRetryDelayMs } from '~/utils/terminalAccess'
import { ticketIsOpen } from '~/utils/stationStatus'
import {
  formatTelemetryValue,
  mergeStreamTelemetry,
  parseTerminalTelemetry,
  terminalStateClass,
  terminalStateDisplay,
  terminalTelemetryFreshness,
  terminalValueClass,
  terminalNoDataReason,
  type TerminalTelemetry
} from '~/utils/terminalTelemetry'

definePageMeta({
  layout: false
})

// i18n: every user-visible text goes through t()
// i18n-allow: PLC, ID, ms, mm, rpm, RMS
// The kiosk often runs without a signed-in user: its own language switch is in the header (LanguageSwitcher kiosk).
// What the dispatch sends (preset title, description, category, priority) stays English: it is stored on the ticket.
const { t, tEnum } = useAppI18n()

const route = useRoute()
const router = useRouter()
const machineId = computed(() => (route.params.id as string) || '')
const queryToken = computed(() => (route.query.token as string) || '')

// Terminal Authentication State
const authToken = ref('')
const isAuthenticated = ref(false)
const authError = ref('')
/** 403: the workstation authenticated (certificate) but is bound to other stations. */
const notAssigned = ref(false)
/** The BFF let this terminal in without authentication (development only). */
const devBypass = ref(false)
/**
 * The BFF refused the credentials (401 / 403): show the pairing form. Any other failure (station not
 * found, backend restarting) shows the error and keeps polling: it is not an authentication problem.
 */
const needsPairing = ref(false)
const pairingInput = ref('')

// Machine & Telemetry Data
const loading = ref(true)
const machineData = ref<any>(null)
/** Hostname of the workstation this kiosk runs on, from the backend's station view (workstation kiosks). */
const workstationHostname = ref<string | null>(null)
/** How the last poll ended: null before the first answer, true with data, false when it failed. */
const lastPollOk = ref<boolean | null>(null)
/** When the last poll with data arrived (epoch ms); null before the first one. */
const lastPollOkAt = ref<number | null>(null)
/** The page asks the BFF for the station every POLL_INTERVAL_MS. */
const POLL_INTERVAL_MS = 4000
/**
 * The station's latest real telemetry snapshot from the poll (workstation kiosks: the backend's kiosk
 * station view). Null when the backend has none, and always for sessions and dev kiosks, which read
 * the live stream instead. Values are null until the station reported them; nothing is generated.
 */
const telemetrySnapshot = ref<TerminalTelemetry | null>(null)
import { useTelemetryStream } from '~/composables/useTelemetryStream'
import { asFetchError, fetchErrorStatus } from '~/utils/fetchError'

// The route id may be the machine id or its identifier; follow whichever the backend publishes under.
const stream = useTelemetryStream({
  target: () => ({
    stationId: machineData.value?.id || machineId.value,
    handle: machineData.value?.pinnedObjectHandle || machineData.value?.customIdentifier || machineId.value
  })
})

/** What the tiles show: the snapshot, with the live stream's values on top while it reports (0 included). */
const liveTelemetry = computed<TerminalTelemetry>(() => mergeStreamTelemetry(telemetrySnapshot.value, {
  values: stream.latestValues.value,
  plcState: stream.latestPlcState.value,
  live: stream.signalState.value === 'live',
  lastSampleAt: stream.lastHeartbeat.value ? stream.lastHeartbeat.value.toISOString() : null,
  cleared: stream.clearedMetrics.value
}))
const telemetryState = computed(() => terminalStateDisplay(liveTelemetry.value.state))
const telemetryStateClass = computed(() => terminalStateClass(telemetryState.value.tone))
const telemetryFreshness = computed(() => terminalTelemetryFreshness(liveTelemetry.value))
const noDataReason = computed(() => terminalNoDataReason(liveTelemetry.value, controllerHostname.value))

const recentTickets = ref<TerminalTicket[]>([])
/** Open tickets are the station's active dispatches; the closed ones the BFF lists after them are history. */
const isOpenTicket = (t: TerminalTicket) => t.isOpen ?? ticketIsOpen(t.status)
const openTickets = computed(() => recentTickets.value.filter(isOpenTicket))
/** The full view's list: the open tickets, then the recently closed ones, marked as such. */
const listedTickets = computed(() => [...openTickets.value, ...recentTickets.value.filter(t => !isOpenTicket(t))])

// Read-only ticket view and QR codes: panels in the page like the dispatch acknowledgement (no modal
// overlays). The selected ticket follows the 4 s refresh; if it drops out of the station's list, the
// last copy stays on screen until the operator goes back.
const selectedTicketId = ref<string | null>(null)
const lastSelectedTicket = ref<TerminalTicket | null>(null)
const selectedTicket = computed<TerminalTicket | null>(() => {
  if (!selectedTicketId.value) return null
  return recentTickets.value.find(t => t.id === selectedTicketId.value) ?? lastSelectedTicket.value
})
watch(selectedTicket, (t) => { if (t) lastSelectedTicket.value = t })
const showStationQr = ref(false)

function openTicket(ticket: TerminalTicket) {
  selectedTicketId.value = ticket.id
  lastSelectedTicket.value = ticket
  showStationQr.value = false
}

function closeTicket() {
  selectedTicketId.value = null
  lastSelectedTicket.value = null
}

function toggleStationQr() {
  showStationQr.value = !showStationQr.value
}

// Real-time clock & heartbeat
const currentTime = ref('')
let clockTimer: ReturnType<typeof setInterval> | null = null
let pollTimer: ReturnType<typeof setInterval> | null = null

function updateClock() {
  const now = new Date()
  currentTime.value = now.toLocaleTimeString('en-US', { hour12: false })
}

// ---------------------------------------------------------------------------------------------
// Layout: full view, or the compact overlay for a small always-on-top window over the machine HMI
// (?overlay=1, or a window narrower than 640 px; see utils/terminalLayout.ts and the IPC launcher
// infra/windows/tray/Start-HeimdallTerminal.ps1).
// ---------------------------------------------------------------------------------------------
const viewportWidth = ref<number | null>(null)
const isOverlay = computed(() => resolveTerminalLayout(route.query.overlay, viewportWidth.value) === 'overlay')
/** Window bounds of the overlay before it was expanded, so "Overlay" can shrink the window back. */
const OVERLAY_BOUNDS_KEY = 'heimdall_terminal_overlay_bounds'
const canCollapse = ref(false)

const stationTitle = computed(() => machineData.value?.displayName || machineData.value?.name || t('kiosk.station.fallbackTitle'))
/** The station's lifecycle status as the BFF reports it; null when unknown (never assumed active). */
const stationStatus = computed<string | null>(() => {
  const status = machineData.value?.status
  return typeof status === 'string' && status.trim() ? status.trim().toLowerCase() : null
})
const stationStatusLabel = computed(() =>
  stationStatus.value ? tEnum('kiosk.station.lifecycle', stationStatus.value) : t('kiosk.station.noData')
)
const stationDotClass = computed(() =>
  stationStatus.value === 'active' ? 'bg-emerald-400' : stationStatus.value === 'maintenance' ? 'bg-amber-400' : 'bg-slate-500'
)
/** A controller of the station, else the workstation the kiosk runs on (station view); none: not shown. */
const controllerHostname = computed<string | null>(() =>
  machineData.value?.controllers?.[0]?.hostname || workstationHostname.value || null
)
/**
 * The link indicator: the last poll's outcome (no answer yet, data, failed) and, on top, whether the live
 * stream delivers. Never a fixed "LINK OK".
 */
const linkStatus = computed<{ label: string; tone: 'ok' | 'bad' | 'neutral' }>(() => {
  if (lastPollOk.value === null) return { label: t('kiosk.link.connecting'), tone: 'neutral' }
  if (!lastPollOk.value) return { label: t('kiosk.link.lost'), tone: 'bad' }
  return { label: stream.signalState.value === 'live' ? t('kiosk.link.okLive') : t('kiosk.link.ok'), tone: 'ok' }
})
/**
 * Polls fail after the station was shown (backend down, 404, 5xx, 429): the screen keeps the last data,
 * says how old it is and that the connection is lost, instead of looking current.
 */
const connectionLost = computed(() => lastPollOk.value === false && isAuthenticated.value && !!machineData.value)
const lastDataTime = computed(() => lastPollOkAt.value === null
  ? ''
  : new Date(lastPollOkAt.value).toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit', hour12: false }))
const linkClass = computed(() => linkStatus.value.tone === 'ok'
  ? 'text-emerald-400 bg-emerald-950/30 border-emerald-500/30'
  : linkStatus.value.tone === 'bad' ? 'text-red-300 bg-red-950/40 border-red-500/50' : 'text-slate-400 bg-slate-900 border-slate-700')
const dispatchLabel = computed(() =>
  submitting.value
    ? t('kiosk.report.dispatching')
    : selectedPreset.value ? t('kiosk.report.dispatchCode', { code: selectedPreset.value.code }) : t('kiosk.report.selectFirst')
)
const fullDispatchLabel = computed(() =>
  submitting.value
    ? t('kiosk.report.fullDispatching')
    : selectedPreset.value ? t('kiosk.report.fullDispatch', { code: selectedPreset.value.code }) : t('kiosk.report.fullSelect')
)

useHead({
  // The IPC launcher finds the app window by this title prefix.
  title: computed(() => `Heimdall Terminal - ${machineData.value?.customIdentifier || machineId.value}`)
})

function updateViewport() {
  viewportWidth.value = window.innerWidth
}

function setLayoutQuery(overlay: boolean) {
  return router.replace({ query: { ...route.query, overlay: overlay ? '1' : '0' } })
}

/**
 * Overlay -> full view. The launcher's app window (Chromium --app) may resize itself, so the window
 * also grows to the whole work area and stays on top of the HMI; in a normal browser tab the resize
 * is ignored and only the layout changes.
 */
async function expandToFullView() {
  try {
    sessionStorage.setItem(OVERLAY_BOUNDS_KEY, JSON.stringify({
      x: window.screenX, y: window.screenY, w: window.outerWidth, h: window.outerHeight
    }))
    canCollapse.value = true
  } catch { /* storage unavailable: no way back to the old size, the layout still switches */ }
  await setLayoutQuery(false)
  try {
    const screen = window.screen as Screen & { availLeft?: number, availTop?: number }
    window.moveTo(screen.availLeft ?? 0, screen.availTop ?? 0)
    window.resizeTo(screen.availWidth, screen.availHeight)
  } catch { /* not resizable here */ }
}

/** Full view -> overlay, restoring the overlay window bounds saved by expandToFullView(). */
async function collapseToOverlay() {
  await setLayoutQuery(true)
  try {
    const saved = JSON.parse(sessionStorage.getItem(OVERLAY_BOUNDS_KEY) || 'null')
    if (saved && saved.w > 0 && saved.h > 0) {
      window.resizeTo(saved.w, saved.h)
      window.moveTo(saved.x, saved.y)
    }
  } catch { /* not resizable here */ }
}

function toggleLineStop() {
  isLineStopOverride.value = !isLineStopOverride.value
}

// 2-Click Issue Reporting State
interface FaultPreset {
  code: string
  label: string
  category: string
  priority: 'Critical' | 'High' | 'Medium' | 'Low'
  isLineStop: boolean
  description: string
  icon: any
  colorClass: string
}

const faultPresets: FaultPreset[] = [
  {
    code: 'ERR-SAFETY-01',
    label: 'E-STOP / Safety Interlock',
    category: 'Safety',
    priority: 'Critical',
    isLineStop: true,
    description: 'Emergency stop circuit engaged or safety door interlock tripped on cell.',
    icon: ShieldAlert,
    colorClass: 'border-red-500/40 bg-red-950/30 text-red-400 hover:bg-red-900/40 hover:border-red-500'
  },
  {
    code: 'ERR-MECH-02',
    label: 'Mechanical Jam / Feeder Error',
    category: 'Mechanical',
    priority: 'High',
    isLineStop: true,
    description: 'Part jammed in pneumatic feeder track or indexing nest stalled.',
    icon: Wrench,
    colorClass: 'border-amber-500/40 bg-amber-950/30 text-amber-400 hover:bg-amber-900/40 hover:border-amber-500'
  },
  {
    code: 'ERR-THERM-03',
    label: 'Spindle Overheat / Cooling Fault',
    category: 'Thermal',
    priority: 'High',
    isLineStop: false,
    description: 'Spindle or drive thermal limit warning. Chiller loop pressure low.',
    icon: Flame,
    colorClass: 'border-orange-500/40 bg-orange-950/30 text-orange-400 hover:bg-orange-900/40 hover:border-orange-500'
  },
  {
    code: 'ERR-QUAL-04',
    label: 'Part Quality / Tolerance Drift',
    category: 'Quality',
    priority: 'Medium',
    isLineStop: false,
    description: 'Consecutive vision inspection rejects or dimensional tolerance drift.',
    icon: AlertTriangle,
    colorClass: 'border-yellow-500/40 bg-yellow-950/30 text-yellow-400 hover:bg-yellow-900/40 hover:border-yellow-500'
  },
  {
    code: 'ERR-COMM-05',
    label: 'PLC / Fieldbus Comm Loss',
    category: 'Communication',
    priority: 'Critical',
    isLineStop: true,
    description: 'EtherCAT / PROFINET remote I/O node timeout or drop on industrial bus.',
    icon: Cpu,
    colorClass: 'border-border bg-muted text-muted-foreground hover:bg-muted hover:border-border'
  },
  {
    code: 'ERR-FEED-06',
    label: 'Material Starvation / Tool Wear',
    category: 'Tooling',
    priority: 'Medium',
    isLineStop: false,
    description: 'Raw material buffer empty or cutting tool insert wear count reached limit.',
    icon: Layers,
    colorClass: 'border-blue-500/40 bg-blue-950/30 text-blue-400 hover:bg-blue-900/40 hover:border-blue-500'
  }
]

/** A preset's label or description on screen, in the app's language (the English text is what the ticket stores). */
const presetText = (preset: FaultPreset, part: 'label' | 'description') => t(`kiosk.faults.${preset.code}.${part}` as MessageKey)
const presetCategory = (preset: FaultPreset) => tEnum('kiosk.faults.category', preset.category)
const priorityLabel = (priority: string | null | undefined) => tEnum('tickets.priority', priority)
const statusLabel = (status: string | null | undefined) => tEnum('tickets.status', status)

// Click 1 selection
const selectedPreset = ref<FaultPreset | null>(null)
const customNote = ref('')
const isLineStopOverride = ref<boolean | null>(null)
const submitting = ref(false)
const dispatchError = ref('')

// Click 2 Acknowledgment Modal
const showAckModal = ref(false)
const ackData = ref<any>(null)
const ackCountdown = ref(6)
let ackInterval: ReturnType<typeof setInterval> | null = null

function selectPreset(preset: FaultPreset) {
  selectedPreset.value = preset
  isLineStopOverride.value = preset.isLineStop
}

/** The poll stays quiet until then: after a 429 (the server's Retry-After) or refused credentials. */
let quietUntil = 0
/** True while that wait comes from a 429: a pairing attempt does not cut it short either. */
let rateLimited = false

/**
 * The workstation token travels in the `X-Terminal-Token` header, never in a URL: reverse proxies and
 * load balancers log request lines, and a URL token there could be replayed until it is rotated.
 */
function terminalAuthHeaders(): Record<string, string> | undefined {
  const token = authToken.value || queryToken.value
  return token ? { 'X-Terminal-Token': token } : undefined
}

// Site storage may be blocked by the kiosk browser's policy, and then every access throws: the token is
// kept in memory only, and polling and pairing go on.

/** Keeps the token for this station across reloads; false when the browser refuses site storage. */
function storeTerminalToken(token: string): boolean {
  try {
    localStorage.setItem(`terminal_token_${machineId.value}`, token)
    return true
  } catch {
    return false
  }
}

/** The token stored when this kiosk was paired, if storage can be read. */
function readStoredTerminalToken(): string | null {
  try {
    return localStorage.getItem(`terminal_token_${machineId.value}`)
  } catch {
    return null
  }
}

/** Drops `?token=` from the address bar once the token is stored: reloads and the history entry no longer carry it. */
function removeTokenFromUrl() {
  const query = { ...route.query }
  delete query.token
  return router.replace({ query })
}

/** A poll the server has not answered within this time is given up (and counts as failed). */
const POLL_TIMEOUT_MS = 10_000
/** The request in flight, if any; at most one at a time. */
let pollController: AbortController | null = null
/** Number of the latest request: only its answer is applied, an older one that arrives late is dropped. */
let pollSeq = 0
/** The page is gone: nothing is requested or applied any more. */
let disposed = false

/**
 * One poll of the station. `byUser`: a pairing attempt, which asks at once unless the server said to wait
 * (429). `force`: the refresh after a dispatch. Both replace a request still in flight (its answer would
 * be older); a timer tick while one is in flight is skipped, so a slow backend gets no pile of requests.
 */
async function fetchTerminalData(byUser = false, force = false) {
  if (!machineId.value || disposed) return
  if (Date.now() < quietUntil && (rateLimited || !byUser)) return
  if (pollController && !byUser && !force) return

  pollController?.abort()
  const controller = new AbortController()
  pollController = controller
  const seq = ++pollSeq
  let timedOut = false
  const timeout = setTimeout(() => {
    timedOut = true
    controller.abort()
  }, POLL_TIMEOUT_MS)

  try {
    const res: any = await $fetch(`/api/terminal/machine/${encodeURIComponent(machineId.value)}`, {
      headers: terminalAuthHeaders(),
      signal: controller.signal,
      // The poll is the retry: ofetch's own (once, at once, on 429 / 5xx) doubled every refused lookup.
      retry: 0
    })
    // Superseded by a newer request, or the page left: this answer is older than what counts.
    if (seq !== pollSeq || disposed) return

    if (res && res.machine) {
      machineData.value = res.machine
      telemetrySnapshot.value = parseTerminalTelemetry(res.telemetry)
      recentTickets.value = res.recentTickets || []
      workstationHostname.value = typeof res.workstation?.workstationHostname === 'string' && res.workstation.workstationHostname
        ? res.workstation.workstationHostname
        : null
      lastPollOk.value = true
      lastPollOkAt.value = Date.now()
      isAuthenticated.value = true
      needsPairing.value = false
      quietUntil = 0
      rateLimited = false
      authError.value = ''
      notAssigned.value = false
      devBypass.value = isDevBypass(res)
    }
  } catch (err) {
    if (seq !== pollSeq || disposed) return
    const failure = timedOut
      ? { message: t('kiosk.connection.timeout', { seconds: POLL_TIMEOUT_MS / 1000 }), notAssigned: false }
      : describeTerminalLoadError(err, machineData.value?.customIdentifier || machineId.value)
    lastPollOk.value = false
    authError.value = failure.message
    notAssigned.value = failure.notAssigned
    const status = fetchErrorStatus(err)
    quietUntil = Date.now() + terminalRetryDelayMs(err)
    rateLimited = status === 429
    if (needsTerminalPairing(status)) {
      isAuthenticated.value = false
      needsPairing.value = true
      devBypass.value = false
    }
  } finally {
    clearTimeout(timeout)
    if (pollController === controller) pollController = null
    if (seq === pollSeq && !disposed) loading.value = false
  }
}

function handlePairTerminal() {
  if (!pairingInput.value.trim()) return
  authToken.value = pairingInput.value.trim()
  // Stored when the browser allows it; the attempt goes ahead with the token in memory either way.
  if (typeof window !== 'undefined') storeTerminalToken(authToken.value)
  fetchTerminalData(true)
}

// Click 2: Submit ticket
/**
 * The dispatch being sent: its Idempotency-Key and what it sends. A retry of the same dispatch (after a
 * failure the operator cannot see the outcome of) sends the same key, so the backend creates one ticket
 * however often it arrives; a changed selection or note is a new dispatch with a new key.
 */
let pendingDispatch: { key: string, fingerprint: string } | null = null

/** A random UUID; `crypto.randomUUID` exists only on HTTPS (or localhost), a kiosk may use plain HTTP. */
function newIdempotencyKey(): string {
  if (typeof crypto.randomUUID === 'function') return crypto.randomUUID()
  const b = crypto.getRandomValues(new Uint8Array(16))
  b[6] = (b[6]! & 0x0f) | 0x40
  b[8] = (b[8]! & 0x3f) | 0x80
  const hex = Array.from(b, x => x.toString(16).padStart(2, '0')).join('')
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`
}

async function submitIssue() {
  if (!selectedPreset.value || submitting.value) return

  submitting.value = true
  try {
    const isLineStop = isLineStopOverride.value ?? selectedPreset.value.isLineStop
    const body = {
      // The station's id as loaded (backend GUID), and the key this kiosk was opened with.
      stationId: machineData.value?.id || machineId.value,
      stationKey: machineId.value,
      errorCode: selectedPreset.value.code,
      category: selectedPreset.value.category,
      priority: selectedPreset.value.priority,
      isLineStop,
      title: `[${selectedPreset.value.code}] ${selectedPreset.value.label}`,
      description: selectedPreset.value.description,
      operatorNote: customNote.value.trim() || undefined
    }
    const fingerprint = JSON.stringify(body)
    const dispatch = pendingDispatch?.fingerprint === fingerprint ? pendingDispatch : { key: newIdempotencyKey(), fingerprint }
    pendingDispatch = dispatch

    const res: any = await $fetch('/api/terminal/ticket', {
      method: 'POST',
      // JSON only: the route refuses form posts (cross-site request forgery with the client certificate).
      headers: { 'Content-Type': 'application/json', 'Idempotency-Key': dispatch.key, ...terminalAuthHeaders() },
      body
    })

    if (res && res.success) {
      pendingDispatch = null
      dispatchError.value = ''
      ackData.value = res
      showAckModal.value = true
      startAckCountdown()
      // Refresh station tickets (replaces a poll still in flight, whose answer predates the ticket)
      fetchTerminalData(false, true)
      // Reset selection
      selectedPreset.value = null
      customNote.value = ''
      isLineStopOverride.value = null
    }
  } catch (caught) {
    const err = asFetchError(caught)
    const status = fetchErrorStatus(caught)
    // No answer at all (connection dropped), or an answer the BFF marks as "may have been created": a timeout, an
    // unconfirmed ticket, or a repeat of this dispatch the backend is still processing (409). Not a refusal: the
    // ticket may exist. Active Dispatches is refreshed at once; a retry of this dispatch sends the same
    // Idempotency-Key (kept until it succeeds), so it cannot create a second ticket.
    const mayExist = status === undefined || (err?.data?.data as { mayHaveBeenCreated?: unknown } | undefined)?.mayHaveBeenCreated === true
    const msg = status === undefined
      ? t('kiosk.report.noAnswer')
      : err?.statusMessage || err?.data?.message || err?.message || t('kiosk.report.failed')
    dispatchError.value = msg
    if (mayExist) {
      toast.warning(msg)
      fetchTerminalData(false, true)
    } else {
      toast.error(msg)
    }
  } finally {
    submitting.value = false
  }
}

function startAckCountdown() {
  ackCountdown.value = 6
  if (ackInterval) clearInterval(ackInterval)
  ackInterval = setInterval(() => {
    ackCountdown.value -= 1
    if (ackCountdown.value <= 0) {
      closeAckModal()
    }
  }, 1000)
}

function closeAckModal() {
  if (ackInterval) clearInterval(ackInterval)
  showAckModal.value = false
  ackData.value = null
}

onMounted(() => {
  updateClock()
  clockTimer = setInterval(updateClock, 1000)

  updateViewport()
  window.addEventListener('resize', updateViewport)
  try {
    canCollapse.value = sessionStorage.getItem(OVERLAY_BOUNDS_KEY) !== null
  } catch { /* storage unavailable */ }

  // The token from the page URL (launcher, agent kiosk browser) or the one stored when the kiosk was
  // paired. A URL token is stored and then removed from the address bar; when the browser refuses
  // storage it stays there, so a reload still finds it (it is never sent to the API in a URL).
  if (queryToken.value) {
    authToken.value = queryToken.value
    if (storeTerminalToken(authToken.value)) void removeTokenFromUrl()
  } else if (typeof window !== 'undefined') {
    const stored = readStoredTerminalToken()
    if (stored) authToken.value = stored
  }

  fetchTerminalData()
  pollTimer = setInterval(() => { void fetchTerminalData() }, POLL_INTERVAL_MS)
})

onUnmounted(() => {
  disposed = true
  pollController?.abort()
  if (clockTimer) clearInterval(clockTimer)
  if (pollTimer) clearInterval(pollTimer)
  if (ackInterval) clearInterval(ackInterval)
  window.removeEventListener('resize', updateViewport)
})
</script>

<template>
  <!-- COMPACT OVERLAY: small always-on-top window next to / over the machine HMI -->
  <div
    v-if="isOverlay"
    data-testid="terminal-overlay"
    class="h-screen bg-slate-950 text-slate-100 flex flex-col select-none font-sans antialiased overflow-hidden"
  >
    <header class="shrink-0 flex items-center gap-3 px-3 py-2 bg-slate-900 border-b border-slate-800">
      <span class="w-3 h-3 rounded-full shrink-0" :class="stationDotClass" />
      <div class="min-w-0 flex-1">
        <div class="text-base font-semibold text-white truncate leading-tight">{{ stationTitle }}</div>
        <div class="text-2xs font-mono text-slate-400 truncate">
          {{ machineData?.customIdentifier || machineId }} &bull; <span data-testid="terminal-station-status">{{ stationStatusLabel }}</span>
        </div>
        <span
          v-if="devBypass"
          data-testid="terminal-dev-bypass"
          class="inline-block mt-0.5 px-1.5 py-px rounded border border-amber-500/50 bg-amber-500/10 text-amber-300 text-2xs font-bold"
          :title="t('kiosk.header.devBypassTitle')"
        >{{ t('kiosk.header.devBypass') }}</span>
      </div>
      <div class="shrink-0 text-lg font-semibold font-mono tabular-nums text-cyan-400">{{ currentTime || '00:00:00' }}</div>
      <button
        v-if="isAuthenticated && machineData"
        type="button"
        data-testid="terminal-station-qr"
        class="shrink-0 w-12 h-12 rounded-lg border flex items-center justify-center cursor-pointer"
        :class="showStationQr ? 'bg-cyan-500/20 border-cyan-400 text-cyan-100' : 'bg-slate-800 border-slate-700 text-slate-100'"
        :aria-pressed="showStationQr"
        :aria-label="t('kiosk.header.showQrLabel')"
        :title="t('kiosk.header.showQrLabel')"
        @click="toggleStationQr"
      >
        <QrCode class="w-6 h-6" />
      </button>
      <LanguageSwitcher variant="kiosk" />
      <button
        type="button"
        data-testid="terminal-expand"
        class="shrink-0 w-12 h-12 rounded-lg bg-slate-800 border border-slate-700 text-slate-100 flex items-center justify-center cursor-pointer"
        :aria-label="t('kiosk.header.expand')"
        :title="t('kiosk.header.expand')"
        @click="expandToFullView"
      >
        <Maximize2 class="w-6 h-6" />
      </button>
    </header>

    <!-- Pairing (not authenticated) -->
    <div v-if="needsPairing && !isAuthenticated && !loading" class="flex-1 overflow-y-auto p-4 flex flex-col gap-3">
      <div class="flex items-center gap-3">
        <Lock class="w-6 h-6 shrink-0 text-amber-400" />
        <div>
          <h2 class="text-lg font-bold text-white leading-tight">{{ t('kiosk.pairing.title') }}</h2>
          <p class="text-xs text-slate-400">{{ t('kiosk.pairing.hint') }}</p>
        </div>
      </div>
      <label for="terminal-token-overlay" class="text-xs font-medium text-slate-400">{{ t('kiosk.pairing.tokenLabel') }}</label>
      <input
        id="terminal-token-overlay"
        v-model="pairingInput"
        type="text"
        inputmode="text"
        autocomplete="off"
        autocapitalize="off"
        spellcheck="false"
        enterkeyhint="go"
        :placeholder="t('kiosk.pairing.tokenPlaceholder')"
        class="w-full h-14 bg-slate-900 border border-slate-700 rounded-lg px-4 text-lg text-white font-mono focus:outline-none focus:border-cyan-500"
        @keyup.enter="handlePairTerminal"
      />
      <div v-if="authError" data-testid="terminal-auth-error" class="text-sm font-mono" :class="notAssigned ? 'text-amber-300 font-bold' : 'text-red-400'">{{ authError }}</div>
      <button
        type="button"
        class="w-full h-14 bg-cyan-600 hover:bg-cyan-500 text-white text-base font-bold rounded-lg flex items-center justify-center gap-2 cursor-pointer"
        @click="handlePairTerminal"
      >
        <Check class="w-5 h-5" />
        <span>{{ t('kiosk.pairing.submit') }}</span>
      </button>
    </div>

    <!-- The station, only once it has loaded for this terminal -->
    <template v-else-if="isAuthenticated && machineData">
      <main class="flex-1 min-h-0 overflow-y-auto p-3 space-y-3">
        <div
          v-if="connectionLost"
          data-testid="terminal-connection-lost"
          class="p-3 bg-red-950/80 border border-red-500/60 rounded-lg text-red-200 text-sm"
        >
          <div class="font-bold">{{ t('kiosk.connection.lostAt', { time: lastDataTime }) }}</div>
          <div class="text-xs font-mono text-red-300/90">{{ authError || t('kiosk.connection.loadFailed') }} {{ t('kiosk.connection.retrying') }}</div>
        </div>

        <TerminalQrCard
          v-if="showStationQr && machineData"
          :station="machineData"
          compact
          @close="showStationQr = false"
        />

        <TerminalAckModal
          :open="showAckModal"
          :ack-data="ackData"
          :countdown="ackCountdown"
          @close="closeAckModal"
        />

        <div v-if="dispatchError" class="p-3 bg-rose-950/80 border border-rose-500/50 rounded-lg flex items-center justify-between gap-3 text-rose-300 text-sm">
          <span class="min-w-0">{{ dispatchError }}</span>
          <button type="button" class="shrink-0 h-10 px-3 rounded-lg border border-rose-500/50 text-rose-200 text-xs font-bold cursor-pointer" @click="dispatchError = ''">{{ t('kiosk.report.dismiss') }}</button>
        </div>

        <!-- Key values: the station's real readings, "No data" until reported -->
        <div
          v-if="telemetryFreshness.stale"
          data-testid="terminal-telemetry-freshness"
          class="text-xs font-mono text-amber-300"
        >{{ telemetryFreshness.text }}</div>
        <!-- Two columns on a phone: four tiles cut "Nincs adat" / "KARBANTARTÁS" to a few letters at 420 px. -->
        <div class="grid grid-cols-2 sm:grid-cols-4 gap-2" data-testid="terminal-telemetry-tiles" :class="{ 'opacity-60': telemetryFreshness.stale }">
          <div class="bg-slate-900/80 border border-slate-800 rounded-lg p-2 min-w-0">
            <div class="text-2xs font-bold text-slate-400">{{ t('kiosk.telemetry.plc') }}</div>
            <div class="text-sm font-semibold font-mono truncate" :class="telemetryStateClass" data-testid="terminal-telemetry-state">{{ telemetryState.label }}</div>
          </div>
          <div class="bg-slate-900/80 border border-slate-800 rounded-lg p-2 min-w-0">
            <div class="text-2xs font-bold text-slate-400">{{ t('kiosk.telemetry.cycleShort') }}</div>
            <div class="text-sm font-semibold font-mono truncate" :class="terminalValueClass(liveTelemetry.cycleTimeMs, 'text-cyan-400')" data-testid="terminal-telemetry-cycle">{{ formatTelemetryValue(liveTelemetry.cycleTimeMs, 1) }}</div>
          </div>
          <div class="bg-slate-900/80 border border-slate-800 rounded-lg p-2 min-w-0">
            <div class="text-2xs font-bold text-slate-400">{{ t('kiosk.telemetry.temperatureShort') }}</div>
            <div class="text-sm font-semibold font-mono truncate" :class="terminalValueClass(liveTelemetry.temperatureC, 'text-orange-400')" data-testid="terminal-telemetry-temperature">{{ formatTelemetryValue(liveTelemetry.temperatureC, 1) }}</div>
          </div>
          <div class="bg-slate-900/80 border border-slate-800 rounded-lg p-2 min-w-0">
            <div class="text-2xs font-bold text-slate-400">{{ t('kiosk.telemetry.vibrationShort') }}</div>
            <div class="text-sm font-semibold font-mono truncate" :class="terminalValueClass(liveTelemetry.vibrationMmS, 'text-yellow-400')" data-testid="terminal-telemetry-vibration">{{ formatTelemetryValue(liveTelemetry.vibrationMmS, 2) }}</div>
          </div>
        </div>

        <!-- Click 1: fault preset -->
        <div class="text-xs font-bold text-slate-400">{{ t('kiosk.report.selectFault') }}</div>
        <div class="grid grid-cols-2 gap-2">
          <button
            v-for="preset in faultPresets"
            :key="preset.code"
            type="button"
            class="min-h-[84px] p-3 rounded-lg border text-left flex flex-col justify-between gap-1 transition-colors duration-150 cursor-pointer relative"
            :class="[
              preset.colorClass,
              selectedPreset?.code === preset.code ? 'ring-4 ring-cyan-500 border-cyan-400' : ''
            ]"
            @click="selectPreset(preset)"
          >
            <div class="flex items-center justify-between w-full">
              <component :is="preset.icon" class="w-5 h-5" />
              <span class="text-2xs font-mono font-bold px-1.5 py-0.5 rounded bg-black/40">{{ preset.code }}</span>
            </div>
            <div class="text-sm font-semibold leading-tight text-white">{{ presetText(preset, 'label') }}</div>
            <div v-if="selectedPreset?.code === preset.code" class="absolute -top-1.5 -right-1.5 w-6 h-6 bg-cyan-500 rounded-full flex items-center justify-center text-slate-950">
              <Check class="w-4 h-4 stroke-[3]" />
            </div>
          </button>
        </div>

        <button
          type="button"
          class="w-full h-12 rounded-lg border text-sm font-bold font-mono transition-colors cursor-pointer"
          :class="isLineStopOverride ? 'bg-red-950 border-red-500 text-red-400' : 'bg-slate-900 border-slate-700 text-slate-300'"
          @click="toggleLineStop"
        >
          {{ isLineStopOverride ? t('kiosk.report.lineStopYes') : t('kiosk.report.lineStopNo') }}
        </button>
        <input
          v-model="customNote"
          type="text"
          inputmode="text"
          enterkeyhint="done"
          :placeholder="t('kiosk.report.noteCompact')"
          class="w-full h-12 bg-slate-900 border border-slate-700 rounded-lg px-3 text-sm text-white placeholder-slate-500 focus:outline-none focus:border-cyan-500"
        />

        <!-- Open tickets of this station; tapping one shows it read-only in place of the list -->
        <div class="bg-slate-900/80 border border-slate-800 rounded-lg p-3">
          <TerminalTicketDetail
            v-if="selectedTicket"
            :ticket="selectedTicket"
            :station="machineData || { id: machineId }"
            compact
            @close="closeTicket"
          />
          <template v-else>
            <div class="text-xs font-bold text-slate-400 mb-2" data-testid="terminal-active-count">{{ t('kiosk.tickets.activeCompact', { count: openTickets.length }) }}</div>
            <div v-if="openTickets.length === 0" class="text-xs text-slate-500 font-mono">{{ t('kiosk.tickets.none') }}</div>
            <button
              v-for="ticket in openTickets.slice(0, 3)"
              :key="ticket.id"
              type="button"
              data-testid="terminal-ticket-row"
              class="w-full text-left flex items-center justify-between gap-2 py-2 border-t border-slate-800 first:border-t-0 cursor-pointer active:bg-slate-800/60"
              :aria-label="t('kiosk.tickets.openTicket', { number: ticket.ticketNumber })"
              @click="openTicket(ticket)"
            >
              <div class="min-w-0">
                <div class="text-xs font-mono font-bold text-cyan-400">{{ ticket.ticketNumber }}</div>
                <div class="text-xs text-slate-300 truncate">{{ ticket.title }}</div>
              </div>
              <span class="shrink-0 text-2xs font-mono font-semibold px-2 py-1 rounded bg-slate-800 text-slate-300">{{ statusLabel(ticket.status) }}</span>
            </button>
          </template>
        </div>
      </main>

      <!-- Click 2: dispatch, always visible -->
      <footer class="shrink-0 p-3 border-t border-slate-800 bg-slate-950">
        <button
          type="button"
          data-testid="terminal-dispatch"
          :disabled="!selectedPreset || submitting"
          class="w-full min-h-[64px] rounded-lg font-semibold text-base flex items-center justify-center gap-3 transition-colors duration-200 cursor-pointer"
          :class="selectedPreset
            ? 'text-white bg-muted'
            : 'bg-slate-800 text-slate-500 cursor-not-allowed border border-slate-700'"
          @click="submitIssue"
        >
          <Send class="w-6 h-6" :class="{ 'animate-spin': submitting }" />
          <span>{{ dispatchLabel }}</span>
        </button>
      </footer>
    </template>

    <!-- Load failure that is not about credentials (station not found, backend unavailable): keeps polling -->
    <div v-else-if="!isAuthenticated && !needsPairing && !loading" data-testid="terminal-load-error" class="flex-1 flex flex-col items-center justify-center gap-2 p-4 text-center">
      <p class="text-sm font-mono text-red-400">{{ authError || t('kiosk.connection.loadFailed') }}</p>
      <p class="text-xs text-slate-500">{{ t('kiosk.connection.retrying') }}</p>
    </div>

    <!-- First load still running (also the server-rendered page): no station panel with empty values yet -->
    <div v-else data-testid="terminal-loading" class="flex-1 flex items-center justify-center p-4 text-sm font-mono text-slate-400">
      {{ t('kiosk.connection.loading') }}
    </div>
  </div>

  <!-- FULL VIEW -->
  <div v-else class="min-h-screen bg-slate-950 text-slate-100 flex flex-col select-none font-sans antialiased overflow-x-hidden">
    <!-- TOP STATUS BAR -->
    <header class="bg-slate-900/90 border-b border-slate-800 px-6 py-4 flex items-center justify-between sticky top-0 z-30">
      <div class="flex items-center gap-4">
        <Cpu class="w-7 h-7 shrink-0 text-muted-foreground" />
        <div>
          <div class="flex items-center gap-2">
            <span class="text-xs font-bold px-2 py-0.5 rounded bg-slate-800 text-cyan-400 border border-slate-700">
              {{ t('kiosk.header.stationTerminal') }}
            </span>
            <span class="text-xs text-slate-400 font-mono">
              {{ t('kiosk.header.id', { id: machineData?.customIdentifier || machineId }) }}
            </span>
            <span
              v-if="devBypass"
              data-testid="terminal-dev-bypass"
              class="text-2xs font-bold px-2 py-0.5 rounded border border-amber-500/50 bg-amber-500/10 text-amber-300"
              :title="t('kiosk.header.devBypassTitle')"
            >{{ t('kiosk.header.devBypass') }}</span>
          </div>
          <h1 class="text-2xl font-semibold tracking-tight text-white mt-0.5">
            {{ stationTitle }}
          </h1>
        </div>
      </div>

      <!-- Center Machine Operational Badge -->
      <div class="flex items-center gap-3">
        <div
          class="flex items-center gap-2 px-4 py-2 rounded-lg border text-sm font-semibold transition-colors"
          :class="[
            stationStatus === 'active' ? 'bg-emerald-950/60 border-emerald-500/50 text-emerald-400'
            : stationStatus === 'maintenance' ? 'bg-amber-950/60 border-amber-500/50 text-amber-400'
              : 'bg-slate-800 border-slate-700 text-slate-300'
          ]"
        >
          <span class="w-3 h-3 rounded-full" :class="stationDotClass" />
          <span data-testid="terminal-station-status">{{ t('kiosk.header.status', { status: stationStatusLabel }) }}</span>
        </div>

        <div
          v-if="controllerHostname"
          data-testid="terminal-controller-hostname"
          class="px-3 py-2 rounded-lg bg-slate-900 border border-slate-800 text-xs text-slate-400 font-mono flex items-center gap-2"
        >
          <Server class="w-4 h-4 text-cyan-400" />
          <span>{{ controllerHostname }}</span>
        </div>
      </div>

      <!-- Right Heartbeat & Time -->
      <div class="flex items-center gap-6">
        <div data-testid="terminal-link" class="flex items-center gap-2 text-xs font-mono px-3 py-1.5 rounded-lg border" :class="linkClass">
          <Radio class="w-4 h-4" />
          <span>{{ linkStatus.label }}</span>
        </div>
        <div class="text-right">
          <div class="text-xs font-mono text-slate-400">{{ t('kiosk.header.stationClock') }}</div>
          <div class="text-2xl font-semibold font-mono text-cyan-400">{{ currentTime || '00:00:00' }}</div>
        </div>
        <button
          v-if="isAuthenticated && machineData"
          type="button"
          data-testid="terminal-station-qr"
          class="h-12 px-4 rounded-lg border text-sm font-bold flex items-center gap-2 cursor-pointer"
          :class="showStationQr ? 'bg-cyan-500/20 border-cyan-400 text-cyan-100' : 'bg-slate-800 border-slate-700 text-slate-100'"
          :aria-pressed="showStationQr"
          :title="t('kiosk.header.showQrLabel')"
          @click="toggleStationQr"
        >
          <QrCode class="w-5 h-5" />
          <span>{{ showStationQr ? t('kiosk.header.hideQr') : t('kiosk.header.showQr') }}</span>
        </button>
        <LanguageSwitcher variant="kiosk" />
        <button
          v-if="canCollapse"
          type="button"
          data-testid="terminal-collapse"
          class="h-12 px-4 rounded-lg bg-slate-800 border border-slate-700 text-slate-100 text-sm font-bold flex items-center gap-2 cursor-pointer"
          :aria-label="t('kiosk.header.collapse')"
          :title="t('kiosk.header.collapse')"
          @click="collapseToOverlay"
        >
          <Minimize2 class="w-5 h-5" />
          <span>{{ t('kiosk.header.overlay') }}</span>
        </button>
      </div>
    </header>

    <!-- AUTHENTICATION REQUIRED (Dedicated Page View, Zero Popups) -->
    <div v-if="needsPairing && !isAuthenticated && !loading" class="flex-1 flex items-center justify-center p-6 min-h-[70vh]">
      <div class="max-w-md w-full bg-slate-900 border border-slate-800 rounded-lg p-8 text-center">
        <div class="w-16 h-16 rounded-lg bg-amber-500/10 border border-amber-500/20 text-amber-400 flex items-center justify-center mx-auto mb-4">
          <Lock class="w-8 h-8" />
        </div>
        <h2 class="text-2xl font-bold text-white mb-2">{{ t('kiosk.pairing.fullTitle') }}</h2>
        <p class="text-sm text-slate-400 mb-6">
          {{ t('kiosk.pairing.fullHint') }}
        </p>

        <div class="text-left mb-6">
          <label for="terminal-token-full" class="text-xs font-medium text-slate-400 mb-2 block">{{ t('kiosk.pairing.tokenLabel') }}</label>
          <div class="relative">
            <KeyRound class="w-5 h-5 text-slate-500 absolute left-3 top-4" />
            <input
              id="terminal-token-full"
              v-model="pairingInput"
              type="text"
              inputmode="text"
              autocomplete="off"
              autocapitalize="off"
              spellcheck="false"
              enterkeyhint="go"
              :placeholder="t('kiosk.pairing.tokenExample')"
              class="w-full h-14 bg-slate-950 border border-slate-700 rounded-lg pl-11 pr-4 text-white font-mono text-base focus:outline-none focus:border-cyan-500"
              @keyup.enter="handlePairTerminal"
            />
          </div>

          <div v-if="authError" data-testid="terminal-auth-error" class="text-xs mt-2 font-mono text-center" :class="notAssigned ? 'text-amber-300 font-bold' : 'text-red-400'">
            {{ authError }}
          </div>
        </div>

        <button
          type="button"
          @click="handlePairTerminal"
          class="w-full py-3.5 bg-cyan-600 hover:bg-cyan-500 text-white font-bold rounded-lg transition-colors flex items-center justify-center gap-2 cursor-pointer"
        >
          <Check class="w-5 h-5" />
          <span>{{ t('kiosk.pairing.submit') }}</span>
        </button>
      </div>
    </div>
    <!-- MAIN TERMINAL CONTENT (READ-ONLY TELEMETRY + 2-CLICK REPORTING), only once the station has loaded -->
    <main v-else-if="isAuthenticated && machineData" class="flex-1 flex flex-col p-6 overflow-y-auto">
      <!-- Polls fail after the station was shown: the data below is as old as this says -->
      <div
        v-if="connectionLost"
        data-testid="terminal-connection-lost"
        class="p-4 mb-4 bg-red-950/80 border border-red-500/60 rounded-lg text-red-200"
      >
        <div class="text-base font-bold">{{ t('kiosk.connection.lostAt', { time: lastDataTime }) }}</div>
        <div class="text-sm font-mono text-red-300/90">{{ authError || t('kiosk.connection.loadFailed') }} {{ t('kiosk.connection.retrying') }}</div>
      </div>

      <!-- STATION QR CODE (IN-PAGE PANEL, ZERO POPUPS) -->
      <TerminalQrCard
        v-if="showStationQr && machineData"
        class="mb-4 max-w-xl self-end"
        :station="machineData"
        @close="showStationQr = false"
      />

      <!-- HIGH-CONTRAST VISUAL ACKNOWLEDGMENT BANNER (IN-PAGE WORKBENCH, ZERO POPUPS) -->
      <TerminalAckModal
        :open="showAckModal"
        :ack-data="ackData"
        :countdown="ackCountdown"
        @close="closeAckModal"
      />

      <!-- In-Page Error Banner if Dispatch Fails -->
      <div v-if="dispatchError" class="p-4 mb-4 bg-rose-950/80 border border-rose-500/50 rounded-lg flex items-center justify-between text-rose-300 text-sm">
        <span>{{ dispatchError }}</span>
        <button @click="dispatchError = ''" class="text-rose-400 hover:text-white text-xs underline cursor-pointer">{{ t('kiosk.report.dismiss') }}</button>
      </div>

      <div class="grid grid-cols-12 gap-6 flex-1">
        <!-- LEFT COLUMN: READ-ONLY LIVE TELEMETRY (5 COLS) -->
        <section class="col-span-12 lg:col-span-5 flex flex-col gap-5">
          <div class="flex items-center justify-between">
            <h2 class="text-sm font-semibold text-slate-400 flex items-center gap-2">
              <Gauge class="w-4 h-4 text-cyan-400" />
              <span>{{ t('kiosk.telemetry.title') }}</span>
            </h2>
            <span class="text-xs font-mono text-slate-500">{{ t('kiosk.telemetry.polled', { seconds: POLL_INTERVAL_MS / 1000 }) }}</span>
          </div>
          <div
            v-if="telemetryFreshness.text"
            data-testid="terminal-telemetry-freshness"
            class="-mt-3 text-xs font-mono"
            :class="telemetryFreshness.stale ? 'text-amber-300' : 'text-slate-500'"
          >{{ telemetryFreshness.text }}</div>

          <p v-if="noDataReason" class="-mt-2 text-xs text-slate-500" data-testid="terminal-no-data-reason">{{ noDataReason }}</p>
          <!-- Telemetry Metrics Grid: the station's real readings, "No data" until reported -->
          <div class="grid grid-cols-2 gap-3.5" :class="{ 'opacity-60': telemetryFreshness.stale }">
            <!-- Metric 1: PLC State -->
            <div class="bg-slate-900/80 border border-slate-800 rounded-lg p-4 flex flex-col justify-between">
              <div class="flex items-center justify-between text-xs text-slate-400">
                <span class="font-bold">{{ t('kiosk.telemetry.plcState') }}</span>
                <Activity class="w-4 h-4 text-cyan-400" />
              </div>
              <div class="text-3xl font-semibold font-mono mt-2" :class="telemetryStateClass" data-testid="terminal-telemetry-state">
                {{ telemetryState.label }}
              </div>
            </div>

            <!-- Metric 2: Cycle Time -->
            <div class="bg-slate-900/80 border border-slate-800 rounded-lg p-4 flex flex-col justify-between">
              <div class="flex items-center justify-between text-xs text-slate-400">
                <span class="font-bold">{{ t('kiosk.telemetry.cycleTime') }}</span>
                <Clock class="w-4 h-4 text-cyan-400" />
              </div>
              <div class="text-3xl font-semibold font-mono mt-2" :class="terminalValueClass(liveTelemetry.cycleTimeMs, 'text-cyan-400')" data-testid="terminal-telemetry-cycle">
                {{ formatTelemetryValue(liveTelemetry.cycleTimeMs, 1) }} <span v-if="liveTelemetry.cycleTimeMs !== null" class="text-sm text-slate-400">ms</span>
              </div>
            </div>

            <!-- Metric 3: Temperature -->
            <div class="bg-slate-900/80 border border-slate-800 rounded-lg p-4 flex flex-col justify-between">
              <div class="flex items-center justify-between text-xs text-slate-400">
                <span class="font-bold">{{ t('kiosk.telemetry.temperature') }}</span>
                <Thermometer class="w-4 h-4 text-orange-400" />
              </div>
              <div class="text-3xl font-semibold font-mono mt-2" :class="terminalValueClass(liveTelemetry.temperatureC, 'text-orange-400')" data-testid="terminal-telemetry-temperature">
                {{ formatTelemetryValue(liveTelemetry.temperatureC, 1) }} <span v-if="liveTelemetry.temperatureC !== null" class="text-sm text-slate-400">°C</span>
              </div>
            </div>

            <!-- Metric 4: Vibration -->
            <div class="bg-slate-900/80 border border-slate-800 rounded-lg p-4 flex flex-col justify-between">
              <div class="flex items-center justify-between text-xs text-slate-400">
                <span class="font-bold">{{ t('kiosk.telemetry.vibration') }}</span>
                <Zap class="w-4 h-4 text-yellow-400" />
              </div>
              <div class="text-3xl font-semibold font-mono mt-2" :class="terminalValueClass(liveTelemetry.vibrationMmS, 'text-yellow-400')" data-testid="terminal-telemetry-vibration">
                {{ formatTelemetryValue(liveTelemetry.vibrationMmS, 2) }} <span v-if="liveTelemetry.vibrationMmS !== null" class="text-sm text-slate-400">mm/s</span>
              </div>
            </div>

            <!-- Metric 5: Spindle Speed -->
            <div class="bg-slate-900/80 border border-slate-800 rounded-lg p-4 flex flex-col justify-between">
              <div class="flex items-center justify-between text-xs text-slate-400">
                <span class="font-bold">{{ t('kiosk.telemetry.spindleSpeed') }}</span>
                <Gauge class="w-4 h-4 text-cyan-400" />
              </div>
              <div class="text-3xl font-semibold font-mono mt-2" :class="terminalValueClass(liveTelemetry.spindleRpm, 'text-cyan-400')" data-testid="terminal-telemetry-rpm">
                {{ formatTelemetryValue(liveTelemetry.spindleRpm, 0) }} <span v-if="liveTelemetry.spindleRpm !== null" class="text-sm text-slate-400">rpm</span>
              </div>
            </div>

            <!-- Metric 6: Production Count -->
            <div class="bg-slate-900/80 border border-slate-800 rounded-lg p-4 flex flex-col justify-between">
              <div class="flex items-center justify-between text-xs text-slate-400">
                <span class="font-bold">{{ t('kiosk.telemetry.partsProduced') }}</span>
                <Layers class="w-4 h-4 text-cyan-400" />
              </div>
              <div class="text-3xl font-semibold font-mono mt-2" :class="terminalValueClass(liveTelemetry.totalPartsProduced, 'text-white')" data-testid="terminal-telemetry-parts">
                {{ formatTelemetryValue(liveTelemetry.totalPartsProduced, 0) }}
              </div>
              <div class="text-2xs text-slate-500 mt-1 font-mono" data-testid="terminal-telemetry-scrap">{{ t('kiosk.telemetry.scrap', { count: formatTelemetryValue(liveTelemetry.scrapParts, 0) }) }}</div>
            </div>
          </div>

          <!-- RECENT TICKETS SUMMARY (READ-ONLY); tapping a ticket shows it in place of the list -->
          <div class="bg-slate-900/80 border border-slate-800 rounded-lg p-4 flex-1 flex flex-col">
            <TerminalTicketDetail
              v-if="selectedTicket"
              :ticket="selectedTicket"
              :station="machineData || { id: machineId }"
              @close="closeTicket"
            />
            <template v-else>
              <div class="flex items-center justify-between mb-3">
                <h3 class="text-xs font-bold text-slate-400 flex items-center gap-2">
                  <Clock class="w-4 h-4 text-slate-400" />
                  <span data-testid="terminal-active-count">{{ t('kiosk.tickets.activeFull', { count: openTickets.length }) }}</span>
                </h3>
                <span class="text-2xs text-slate-500 font-mono">{{ t('kiosk.tickets.readOnlyView') }}</span>
              </div>

              <div v-if="openTickets.length === 0" class="text-center py-6 text-slate-500 text-xs font-mono">
                {{ t('kiosk.tickets.none') }}
              </div>
              <div v-if="listedTickets.length > 0" class="space-y-2 overflow-y-auto max-h-48 pr-1">
                <template v-for="(ticket, i) in listedTickets" :key="ticket.id">
                  <div
                    v-if="!isOpenTicket(ticket) && (i === 0 || isOpenTicket(listedTickets[i - 1]!))"
                    data-testid="terminal-recently-closed"
                    class="pt-2 text-2xs font-bold text-slate-500"
                  >{{ t('kiosk.tickets.recentlyClosed') }}</div>
                  <button
                    type="button"
                    data-testid="terminal-ticket-row"
                    class="w-full text-left bg-slate-950/60 border border-slate-800/80 rounded-lg p-3 flex items-center justify-between cursor-pointer hover:border-cyan-500/50 transition-colors"
                    :class="{ 'opacity-60': !isOpenTicket(ticket) }"
                    :aria-label="t('kiosk.tickets.openTicket', { number: ticket.ticketNumber })"
                    @click="openTicket(ticket)"
                  >
                    <div>
                      <div class="flex items-center gap-2">
                        <span class="text-xs font-mono font-bold text-cyan-400">{{ ticket.ticketNumber }}</span>
                        <span
                          class="text-2xs px-1.5 py-0.5 rounded font-bold"
                          :class="ticket.priority === 'Critical' ? 'bg-red-950 text-red-400' : 'bg-amber-950 text-amber-400'"
                        >
                          {{ priorityLabel(ticket.priority) }}
                        </span>
                      </div>
                      <div class="text-xs text-slate-300 font-medium truncate max-w-[280px] mt-0.5">
                        {{ ticket.title }}
                      </div>
                    </div>
                    <span class="text-2xs font-mono font-semibold px-2 py-1 rounded bg-slate-800 text-slate-300">
                      {{ statusLabel(ticket.status) }}
                    </span>
                  </button>
                </template>
              </div>
            </template>
          </div>
        </section>

        <!-- RIGHT COLUMN: 2-CLICK ISSUE REPORTING INTERFACE (7 COLS) -->
        <section class="col-span-12 lg:col-span-7 flex flex-col gap-4 bg-slate-900/50 border border-slate-800/80 rounded-lg p-6">
          <div class="flex items-center justify-between border-b border-slate-800 pb-4">
            <div>
              <div class="flex items-center gap-2">
                <span class="w-2.5 h-2.5 rounded-full bg-red-500" />
                <h2 class="text-lg font-semibold text-white">
                  {{ t('kiosk.report.title') }}
                </h2>
              </div>
              <p class="text-xs text-slate-400 mt-0.5">
                {{ t('kiosk.report.steps') }}
              </p>
            </div>

            <div class="text-right">
              <span class="text-xs font-mono font-semibold text-slate-400">{{ t('kiosk.report.stepOf') }}</span>
            </div>
          </div>

          <!-- CLICK 1: PRESET FAULT CATEGORY CARDS (GRID) -->
          <div class="grid grid-cols-2 sm:grid-cols-3 gap-3.5 my-auto">
            <button
              v-for="preset in faultPresets"
              :key="preset.code"
              type="button"
              @click="selectPreset(preset)"
              class="min-h-[110px] p-4 rounded-lg border text-left flex flex-col justify-between transition-colors duration-150 cursor-pointer relative overflow-hidden"
              :class="[
                preset.colorClass,
                selectedPreset?.code === preset.code ? 'ring-4 ring-cyan-500 border-cyan-400 scale-[1.02]' : 'opacity-85 hover:opacity-100'
              ]"
            >
              <div class="flex items-center justify-between w-full">
                <component :is="preset.icon" class="w-6 h-6" />
                <span class="text-2xs font-mono font-bold px-2 py-0.5 rounded bg-black/40">
                  {{ preset.code }}
                </span>
              </div>
              <div>
                <div class="text-sm font-semibold leading-tight mt-2 text-white">
                  {{ presetText(preset, 'label') }}
                </div>
                <div class="text-2xs opacity-75 font-mono mt-0.5">
                  {{ t('kiosk.report.priority', { priority: priorityLabel(preset.priority) }) }}
                </div>
              </div>

              <!-- Active check badge -->
              <div v-if="selectedPreset?.code === preset.code" class="absolute top-2 right-2 w-5 h-5 bg-cyan-500 rounded-full flex items-center justify-center text-slate-950">
                <Check class="w-3.5 h-3.5 stroke-[3]" />
              </div>
            </button>
          </div>

          <!-- SELECTION DETAILS & QUICK CONTROLS -->
          <div class="bg-slate-950/80 border border-slate-800 rounded-lg p-4 mt-auto">
            <div class="flex items-center justify-between mb-2">
              <div class="text-xs font-bold text-slate-400">
                {{ t('kiosk.report.selectedPreset') }}
              </div>
              <div v-if="selectedPreset" class="text-xs font-mono text-cyan-400 font-bold">
                {{ selectedPreset.code }} &bull; {{ presetCategory(selectedPreset) }}
              </div>
            </div>

            <div v-if="selectedPreset" class="text-sm text-slate-200 font-medium mb-3">
              {{ presetText(selectedPreset, 'description') }}
            </div>
            <div v-else class="text-sm text-slate-500 italic mb-3">
              {{ t('kiosk.report.touchHint') }}
            </div>

            <!-- Quick Touch Line-Stop Toggle -->
            <div class="flex items-center justify-between pt-3 border-t border-slate-800/80">
              <div class="flex items-center gap-3">
                <button
                  type="button"
                  @click="isLineStopOverride = !isLineStopOverride"
                  class="px-3 py-1.5 rounded-lg border text-xs font-bold font-mono transition-colors"
                  :class="isLineStopOverride ? 'bg-red-950 border-red-500 text-red-400' : 'bg-slate-900 border-slate-700 text-slate-400'"
                >
                  {{ isLineStopOverride ? t('kiosk.report.lineStopYes') : t('kiosk.report.lineStopNo') }}
                </button>
              </div>

              <input
                v-model="customNote"
                type="text"
                :placeholder="t('kiosk.report.noteFull')"
                class="flex-1 ml-4 bg-slate-900 border border-slate-700 rounded-lg px-3 py-2 text-xs text-white placeholder-slate-500 focus:outline-none focus:border-cyan-500"
              />
            </div>
          </div>

          <!-- CLICK 2: SUBMIT ISSUE BUTTON (LARGE TOUCH TARGET) -->
          <button
            type="button"
            :disabled="!selectedPreset || submitting"
            @click="submitIssue"
            class="w-full min-h-[64px] rounded-lg font-semibold text-lg flex items-center justify-center gap-3 transition-colors duration-200 cursor-pointer"
            :class="[
              selectedPreset
                ? 'text-white bg-muted'
                : 'bg-slate-800 text-slate-500 cursor-not-allowed border border-slate-700'
            ]"
          >
            <Send class="w-6 h-6" :class="{ 'animate-spin': submitting }" />
            <span>{{ fullDispatchLabel }}</span>
          </button>
        </section>
      </div>
    </main>

    <!-- Load failure that is not about credentials (station not found, backend unavailable): keeps polling -->
    <div v-else-if="!isAuthenticated && !needsPairing && !loading" data-testid="terminal-load-error" class="flex-1 flex flex-col items-center justify-center gap-2 p-6 min-h-[70vh] text-center">
      <p class="text-base font-mono text-red-400">{{ authError || t('kiosk.connection.loadFailed') }}</p>
      <p class="text-sm text-slate-500">{{ t('kiosk.connection.retrying') }}</p>
    </div>

    <!-- First load still running (also the server-rendered page): no station panel with empty values yet -->
    <div v-else data-testid="terminal-loading" class="flex-1 flex items-center justify-center p-6 min-h-[70vh] text-base font-mono text-slate-400">
      {{ t('kiosk.connection.loading') }}
    </div>
  </div>
</template>
