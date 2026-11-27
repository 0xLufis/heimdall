<script setup lang="ts">
import { machinePath, shortId } from '~/utils/entityLinks'
import { ref, computed, onMounted, onUnmounted } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import {
  QrCode,
  AlertTriangle,
  Cpu,
  CheckCircle2,
  ArrowRight,
  ExternalLink,
  ShieldCheck,
  Building2
} from 'lucide-vue-next'
import { toast } from 'vue-sonner'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { useMaintenance } from '~/composables/useMaintenance'
import { authClient } from '~/utils/auth-client'
import { isQrAction, type QrAction } from '~/utils/qrActionGenerator'
import { fetchErrorMessage } from '~/utils/fetchError'
import LanguageSwitcher from '~/components/common/LanguageSwitcher.vue'
import { useAppI18n } from '~/composables/useAppI18n'
import { checkInDescription, checkInTitle, ticketTitleText } from '~/utils/ticketGeneratedText'

definePageMeta({
  layout: false // Standalone lightweight mobile layout
})

// i18n: every user-visible text goes through t()
// i18n-allow: HEIMDALL
// A phone at the station, maybe not signed in yet: the page has its own language switch. What a check-in writes to
// the server (ticket title and description) stays English.
const { t, tEnum } = useAppI18n()

const route = useRoute()
const router = useRouter()
const { qrPickup, fetchTickets } = useMaintenance()

// Query params come from an untrusted, scanned QR code: whitelist the action and
// treat every other value strictly as display text / encoded route params.
function queryString(key: string): string {
  const v = route.query[key]
  return typeof v === 'string' ? v : ''
}
const action = computed<QrAction>(() => {
  const raw = queryString('action')
  return isQrAction(raw) ? raw : 'report-incident'
})
const stationId = computed<string>(() => queryString('stationId'))
const machineType = computed<string>(() => queryString('machineType'))
const groupId = computed<string>(() => queryString('groupId'))
const ticketId = computed<string>(() => queryString('ticketId'))
const prefillPriority = computed<string>(() => {
  const p = queryString('prefillPriority') || queryString('priority')
  return ['Low', 'Medium', 'High', 'Critical'].includes(p) ? p : 'High'
})
const prefillTitle = computed<string>(() => (queryString('prefillTitle') || queryString('title')).slice(0, 200))

/** A readable name per QR action (r10: the page printed the raw action id "check-in"); `kiosk.mobile.actions`. */
const actionLabel = computed(() => tEnum('kiosk.mobile.actions', action.value))

/**
 * The ticket the code names, read through the BFF as the signed-in user (number, title, status, station). Null
 * while loading, when the code names none, or when the server refuses or does not know it: the page then shows the
 * shortened id and the check-in still goes to the server, which decides.
 */
const ticket = ref<{ ticketNumber?: string, title?: string, originatorType?: string, status?: string, stationName?: string } | null>(null)
async function loadTicket() {
  if (!ticketId.value) return
  try {
    const res = await $fetch<{ ticket?: Record<string, string | undefined> }>(`/api/tickets/${encodeURIComponent(ticketId.value)}`)
    ticket.value = res?.ticket ? { ticketNumber: res.ticket.ticketNumber, title: res.ticket.title, originatorType: res.ticket.originatorType, status: res.ticket.status, stationName: res.ticket.stationName } : null
  } catch {
    ticket.value = null
  }
}
/** The station as a name: the ticket's station name when the ticket names one, else the scanned identifier. */
const stationLabel = computed(() => ticket.value?.stationName || stationId.value || t('kiosk.mobile.stationNotNamed'))

const isExecuting = ref(false)
const checkInSuccess = ref(false)
const autoRedirectCountdown = ref<number | null>(null)
let countdownTimer: ReturnType<typeof setInterval> | null = null

// Subscribe once at setup; calling useSession() inside a computed re-subscribes on every evaluation.
const session = authClient.useSession?.()
/** Who scanned, as shown; the check-in sends the English placeholder when nobody is signed in (it is stored). */
const signedInName = computed(() => session?.value?.data?.user?.name || '')
const currentUser = computed(() => signedInName.value || 'On-Duty Floor Technician')
const shownUser = computed(() => signedInName.value || t('kiosk.mobile.onDutyTechnician'))

function navigateToReport() {
  if (countdownTimer) clearInterval(countdownTimer)
  router.push({
    path: '/dashboard/tickets/new',
    query: {
      stationId: stationId.value,
      machineType: machineType.value,
      groupId: groupId.value,
      priority: prefillPriority.value,
      title: prefillTitle.value
    }
  })
}

function navigateToTicket() {
  if (countdownTimer) clearInterval(countdownTimer)
  if (ticketId.value) {
    // Encode so a crafted ticketId cannot inject extra path segments / query strings
    router.push(`/dashboard/tickets/${encodeURIComponent(ticketId.value)}`)
  } else {
    router.push('/dashboard/tickets')
  }
}

function navigateToMachine() {
  if (countdownTimer) clearInterval(countdownTimer)
  if (stationId.value) {
    router.push(machinePath(stationId.value))
  } else {
    router.push('/dashboard/machines')
  }
}

async function handleCheckIn() {
  isExecuting.value = true
  try {
    if (ticketId.value) {
      await qrPickup(ticketId.value, currentUser.value)
      await fetchTickets()
    } else {
      // Station physical check-in registration
      await $fetch('/api/tickets', {
        method: 'POST',
        body: {
          // Stored in English, shown in the reader's language (utils/ticketGeneratedText.ts).
          title: checkInTitle(stationId.value || 'Equipment'),
          description: checkInDescription(currentUser.value),
          stationId: stationId.value,
          machineType: machineType.value,
          priority: 'Low',
          category: 'Prevention',
          status: 'InProgress',
          reportedByUserName: currentUser.value,
          assignedTechnicianName: currentUser.value,
          qrScannedAt: new Date().toISOString()
        }
      })
    }
    checkInSuccess.value = true
    toast.success(t('kiosk.mobile.checkInRegistered', { target: ticket.value?.ticketNumber || stationLabel.value }))
  } catch (caught) {
    toast.error(t('kiosk.mobile.checkInFailed', { reason: fetchErrorMessage(caught, t('kiosk.mobile.networkError')) }))
  } finally {
    isExecuting.value = false
  }
}

onMounted(() => {
  void loadTicket()
  // If report-incident or view-ticket, offer smooth auto-redirect countdown with cancel button
  if (action.value === 'report-incident') {
    autoRedirectCountdown.value = 2
    countdownTimer = setInterval(() => {
      if (autoRedirectCountdown.value !== null) {
        autoRedirectCountdown.value -= 1
        if (autoRedirectCountdown.value <= 0) {
          clearInterval(countdownTimer ?? undefined)
          navigateToReport()
        }
      }
    }, 1000)
  } else if (action.value === 'view-ticket' && ticketId.value) {
    autoRedirectCountdown.value = 2
    countdownTimer = setInterval(() => {
      if (autoRedirectCountdown.value !== null) {
        autoRedirectCountdown.value -= 1
        if (autoRedirectCountdown.value <= 0) {
          clearInterval(countdownTimer ?? undefined)
          navigateToTicket()
        }
      }
    }, 1000)
  }
})

function cancelAutoRedirect() {
  autoRedirectCountdown.value = null
  if (countdownTimer) {
    clearInterval(countdownTimer)
    countdownTimer = null
  }
}

onUnmounted(() => {
  if (countdownTimer) {
    clearInterval(countdownTimer)
    countdownTimer = null
  }
})
</script>

<template>
  <div class="min-h-screen bg-slate-950 text-slate-100 flex flex-col justify-between p-4 sm:p-6 font-sans">
    <!-- Top Branding Header -->
    <header class="flex items-center justify-between pb-4 border-b border-slate-800">
      <div class="flex items-center gap-3">
        <div class="size-10 rounded-lg bg-indigo-600 text-white flex items-center justify-center font-semibold">
          <QrCode class="size-6" />
        </div>
        <div>
          <div class="flex items-center gap-2">
            <h1 class="text-base font-semibold tracking-tight text-white">HEIMDALL</h1>
            <Badge class="bg-indigo-500/20 text-indigo-400 border-indigo-500/30 text-2xs font-bold">
              {{ t('kiosk.mobile.qrAction') }}
            </Badge>
          </div>
        </div>
      </div>

      <div class="flex items-center gap-2">
        <LanguageSwitcher variant="kiosk" />
        <NuxtLink to="/dashboard">
          <Button variant="ghost" size="sm" class="text-xs text-slate-400 hover:text-white">
            {{ t('kiosk.mobile.appHome') }}
          </Button>
        </NuxtLink>
      </div>
    </header>

    <!-- Main Action Card Container -->
    <main class="my-auto py-6 max-w-md w-full mx-auto space-y-4">
      <!-- Target Equipment Banner Card -->
      <div class="p-5 rounded-lg bg-slate-900 border border-slate-800 space-y-4">
        <div class="flex items-start justify-between gap-3">
          <div class="space-y-1">
            <span class="text-2xs font-semibold text-indigo-400">
              {{ t('kiosk.mobile.scannedTarget') }}
            </span>
            <h2 class="text-lg font-bold text-white leading-tight">
              {{ stationLabel }}
            </h2>
            <div class="flex items-center gap-2 flex-wrap pt-0.5">
              <Badge v-if="machineType" variant="outline" class="text-2xs border-slate-700 text-slate-300">
                <Cpu class="size-3 mr-1 text-indigo-400" />
                {{ machineType }}
              </Badge>
              <Badge v-if="groupId" variant="outline" class="text-2xs border-slate-700 text-slate-300">
                <Building2 class="size-3 mr-1 text-slate-400" />
                {{ groupId }}
              </Badge>
              <Badge v-if="ticketId" variant="outline" class="text-2xs border-indigo-500/40 text-indigo-300 bg-indigo-500/10" data-testid="mobile-ticket-number">
                {{ ticket?.ticketNumber || t('kiosk.mobile.ticketId', { id: shortId(ticketId) }) }}
              </Badge>
            </div>
          </div>

          <ShieldCheck class="size-5 shrink-0 text-muted-foreground" />
        </div>

        <div v-if="ticket" class="space-y-1" data-testid="mobile-ticket">
          <p class="text-sm font-semibold text-white">{{ ticketTitleText(ticket) }}</p>
          <p class="text-2xs text-slate-400">{{ t('kiosk.mobile.status') }} <span class="text-slate-200 font-medium">{{ tEnum('tickets.status', ticket.status) }}</span></p>
        </div>

        <!-- Intent Breakdown -->
        <div class="p-3.5 rounded-lg bg-slate-950/60 border border-slate-800/80 space-y-2 text-xs">
          <div class="flex items-center justify-between text-2xs">
            <span class="text-slate-400 font-medium">{{ t('kiosk.mobile.action') }}</span>
            <span class="font-bold text-indigo-400" data-testid="mobile-action-label">{{ actionLabel }}</span>
          </div>
          <div v-if="prefillTitle" class="flex items-center justify-between text-2xs">
            <span class="text-slate-400 font-medium">{{ t('kiosk.mobile.presetTitle') }}</span>
            <span class="font-medium text-slate-200 truncate max-w-[200px]">{{ prefillTitle }}</span>
          </div>
          <div class="flex items-center justify-between text-2xs">
            <span class="text-slate-400 font-medium">{{ t('kiosk.mobile.scannedBy') }}</span>
            <span class="font-mono text-slate-300">{{ shownUser }}</span>
          </div>
        </div>

        <!-- Action-Specific Controls -->
        <!-- Case 1: Report Incident -->
        <div v-if="action === 'report-incident'" class="space-y-3 pt-2">
          <Button
            size="lg"
            class="w-full bg-rose-600 hover:bg-rose-500 text-white font-semibold text-sm h-12 rounded-lg gap-2 cursor-pointer"
            @click="navigateToReport"
          >
            <AlertTriangle class="size-4" />
            <span>{{ t('kiosk.mobile.launchReport') }}</span>
            <ArrowRight class="size-4 ml-auto" />
          </Button>

          <p v-if="autoRedirectCountdown !== null" class="text-center text-xs text-slate-400">
            {{ t('kiosk.mobile.autoOpening') }} <strong>{{ t('kiosk.mobile.seconds', { seconds: autoRedirectCountdown }) }}</strong> &bull;
            <button
              type="button"
              @click="cancelAutoRedirect"
              class="underline text-indigo-400 hover:text-white cursor-pointer ml-1"
            >
              {{ t('kiosk.mobile.cancelRedirect') }}
            </button>
          </p>
        </div>

        <!-- Case 2: View Ticket -->
        <div v-else-if="action === 'view-ticket'" class="space-y-3 pt-2">
          <Button
            size="lg"
            class="w-full bg-indigo-600 hover:bg-indigo-500 text-white font-semibold text-sm h-12 rounded-lg gap-2 cursor-pointer"
            @click="navigateToTicket"
          >
            <ExternalLink class="size-4" />
            <span>{{ t('kiosk.mobile.openTicketPage') }}</span>
            <ArrowRight class="size-4 ml-auto" />
          </Button>
        </div>

        <!-- Case 3: Technician Physical Check-In -->
        <div v-else-if="action === 'check-in'" class="space-y-3 pt-2">
          <div v-if="checkInSuccess" class="p-4 rounded-lg bg-emerald-500/15 border border-emerald-500/30 text-emerald-300 text-center space-y-1">
            <CheckCircle2 class="size-8 mx-auto text-emerald-400" />
            <div class="font-bold text-sm">{{ t('kiosk.mobile.checkInVerified') }}</div>
            <div class="text-2xs text-emerald-400/80">{{ t('kiosk.mobile.arrivalLogged') }}</div>
            <Button
              variant="outline"
              size="sm"
              class="mt-2 text-xs border-emerald-500/40 text-emerald-300"
              @click="navigateToTicket"
            >
              {{ t('kiosk.mobile.continueToTicket') }}
            </Button>
          </div>

          <Button
            v-else
            size="lg"
            :disabled="isExecuting"
            class="w-full bg-emerald-600 hover:bg-emerald-500 text-white font-semibold text-sm h-12 rounded-lg gap-2 cursor-pointer"
            @click="handleCheckIn"
          >
            <CheckCircle2 class="size-4" />
            <span>{{ isExecuting ? t('kiosk.mobile.registering') : t('kiosk.mobile.confirmCheckIn') }}</span>
          </Button>
        </div>

        <!-- Case 4: Inspect Machine / View Station -->
        <div v-else class="space-y-3 pt-2">
          <Button
            size="lg"
            class="w-full bg-blue-600 hover:bg-blue-500 text-white font-semibold text-sm h-12 rounded-lg gap-2 cursor-pointer"
            @click="navigateToMachine"
          >
            <Cpu class="size-4" />
            <span>{{ t('kiosk.mobile.inspectMachine') }}</span>
            <ArrowRight class="size-4 ml-auto" />
          </Button>
        </div>
      </div>
    </main>

  </div>
</template>
