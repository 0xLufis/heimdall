<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { enumLabel } from '~/utils/enumLabels'
import { shortId } from '~/utils/entityLinks'
import { ChipGroup } from '~/components/ui/chip'
import { priorityOptions } from '~/utils/levelOptions'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { uploadTicketAttachment } from '~/utils/ticketAttachmentUpload'
import { NEW_INCIDENT_DRAFT_KEY } from '~/utils/signOutCleanup'
import { ref, computed, watch, onMounted, nextTick, defineAsyncComponent } from 'vue'
import { validateNewTicket, firstInvalidField, type NewTicketErrors, type NewTicketField } from '~/utils/ticketFormValidation'
import { normalizeTicketTag } from '~/utils/ticketTags'
import { useRouter, useRoute } from 'vue-router'
import {
  Wrench,
  Camera,
  Layers,
  Flame,
  Paperclip,
  UserCheck,
  ChevronDown,
  ChevronUp,
  RotateCcw,
  Send,
  ArrowLeft,
  X,
  CheckCircle2,
  Factory
} from 'lucide-vue-next'
import { toast } from 'vue-sonner'
import { fetchErrorMessage, isRequestRefused } from '~/utils/fetchError'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { Badge } from '~/components/ui/badge'
import { Card, CardHeader, CardTitle, CardDescription, CardContent } from '~/components/ui/card'
import MachineSearchCombobox, { type FoundMachine } from '~/components/tickets/MachineSearchCombobox.vue'
import { candidatePickerItems } from '~/utils/technicianCandidates'
import ImageAttachmentUploader from '~/components/tickets/ImageAttachmentUploader.vue'
import SearchableTargetCombobox, { type TargetItem } from '~/components/common/SearchableTargetCombobox.vue'

const QrScanner = defineAsyncComponent(() => import('~/components/ui/qr-scanner/QrScanner.vue'))
import { useOfflineTickets } from '~/composables/useOfflineTickets'
import { useMaintenance } from '~/composables/useMaintenance'
import {
  CATEGORIES,
  getGroupsByCategory,
  getTemplatesByGroup,
  getTemplateById
} from '~/utils/errorTemplateEngine'
import { resolvePreferredTechnician } from '~/utils/technicianInheritance'
import type {
  TicketAttachment,
  TechnicianRule,
  ShiftAbsenceRecord,
  TicketIssueType,
  TicketOriginatorType,
  TicketPriority,
  ResponsibleDepartment
} from '~/types/maintenance'

definePageMeta({
  layout: 'shadcn-dashboard'
})

const router = useRouter()
const route = useRoute()
// No reporter fields: the backend records the signed-in caller as the reporter and ignores a body value.
const { queueOfflineTicket } = useOfflineTickets()
const { fetchTickets } = useMaintenance()

// ── State ───────────────────────────────────────────────────────────────────
const showScanner = ref(false)
const isSubmitting = ref(false)
const hasRestoredDraft = ref(false)
const showTemplateSelector = ref(false)

const form = ref({
  stationId: '',
  stationName: '',
  machineType: '',
  groupId: '',
  /** Display name of the station's line (sub-line first); the id goes to the backend, the name only to the screen. */
  lineName: '',
  controllerId: '',
  title: '',
  description: '',
  priority: 'Medium' as TicketPriority,
  category: 'Error' as 'Prevention' | 'Error' | 'Improvement' | 'ETC',
  errorGroup: '',
  errorCode: '',
  tags: [] as string[],
  sfc: '',
  /** User id of the assignee (the picked candidate); the name is for display only. */
  assignedTechnicianId: '',
  assignedTechnicianName: '',
  isLineStop: false,
  lineStopDurationMinutes: 0,
  responsibleDepartment: '' as ResponsibleDepartment,
  issueType: 'Maintenance' as TicketIssueType,
  originatorType: 'ManualUser' as TicketOriginatorType,
  externalOperatorId: '',
  externalOperatorName: ''
})

const attachments = ref<TicketAttachment[]>([])

// ── 4-Tier Template State ───────────────────────────────────────────────────
const selectedCategory = ref<string>('Error')
const selectedGroup = ref<string>('')
const selectedTemplateId = ref<string>('')

const availableGroups = computed(() => getGroupsByCategory(selectedCategory.value))
const availableTemplates = computed(() => {
  if (!selectedGroup.value) return []
  return getTemplatesByGroup(selectedGroup.value)
})

watch(selectedCategory, (cat) => {
  const groups = getGroupsByCategory(cat)
  selectedGroup.value = groups[0] || ''
  selectedTemplateId.value = ''
})

watch(selectedGroup, (grp) => {
  const tmpls = getTemplatesByGroup(grp)
  selectedTemplateId.value = tmpls[0]?.id || ''
})

function applySelectedTemplate() {
  const tmpl = getTemplateById(selectedTemplateId.value)
  if (!tmpl) return

  form.value.title = `[${tmpl.errorCode}] ${tmpl.shortDescription}`
  form.value.description = tmpl.detailedDescription
  form.value.category = tmpl.category
  form.value.errorGroup = tmpl.errorGroup
  form.value.errorCode = tmpl.errorCode
  form.value.tags = [...tmpl.defaultTags]

  if (tmpl.targetKanbanState === 'Pending') {
    form.value.priority = 'High'
  }

  showTemplateSelector.value = false
  toast.success(`Template ${tmpl.errorCode} applied`)
}

// ── Preferred Technician Suggestion ─────────────────────────────────────────
const rules = ref<TechnicianRule[]>([])
const absences = ref<ShiftAbsenceRecord[]>([])

async function fetchRulesAndAbsences() {
  try {
    const [r, a] = await Promise.all([
      apiV1<TechnicianRule[]>('Technician/rules').catch(() => []),
      apiV1<ShiftAbsenceRecord[]>('Technician/absences').catch(() => [])
    ])
    rules.value = r
    absences.value = a
  } catch (err) {
    console.warn('[tickets/new] technician rules / absences unavailable; suggestions use none:', err)
  }
}

const suggestedTech = computed(() => {
  return resolvePreferredTechnician(
    form.value.stationId,
    form.value.machineType,
    form.value.groupId,
    rules.value,
    absences.value
  )
})

function useSuggestedTechnician() {
  if (suggestedTech.value) {
    const techName = suggestedTech.value.isAbsent && suggestedTech.value.backupTechnicianName
      ? suggestedTech.value.backupTechnicianName
      : suggestedTech.value.technicianName
    form.value.assignedTechnicianName = techName
    form.value.assignedTechnicianId = suggestedTech.value.isAbsent && suggestedTech.value.backupTechnicianName
      ? suggestedTech.value.backupTechnicianId || ''
      : suggestedTech.value.technicianId || ''
    toast.success(`Assigned to ${techName}`)
  }
}

// Technicians and engineers of the caller's organisation (the backend scopes the list); the assignee must be one.
async function queryCandidateTechnicians(_q: string): Promise<TargetItem[]> {
  try {
    return candidatePickerItems(await apiV1<unknown>('Technician/candidates', { query: { role: 'engineer_technician' } }))
  } catch {
    return []
  }
}

/** A picked candidate carries its user id; typed text keeps only the name (the backend resolves or refuses it). */
function onTechnicianPicked(item: { id?: string, isCustom?: boolean }) {
  form.value.assignedTechnicianId = item && !item.isCustom && item.id ? item.id : ''
}

function onTechnicianCleared() {
  form.value.assignedTechnicianId = ''
}

// ── Machine Selection & QR Scans ────────────────────────────────────────────
// `form.stationId` is the station's machine id (what the backend stores and the station page, the overview and the
// escalation matrix look tickets up by); the picker resolves links, QR codes and typed identifiers to it.
function onMachineSelected(m: FoundMachine) {
  form.value.stationId = m.id
  form.value.stationName = m.displayName || m.name || m.customIdentifier || ''
  form.value.machineType = m.machineType || ''
  form.value.groupId = m.subLineGroupId || m.lineGroupId || m.groupId || ''
  form.value.lineName = m.subLineGroupName || m.lineGroupName || ''
  form.value.controllerId = m.controllers?.[0]?.hostname || ''
}

// A cleared station clears what came from it: the station context fields are read-only copies of the station.
watch(() => form.value.stationId, (id) => {
  if (id) return
  form.value.machineType = ''
  form.value.groupId = ''
  form.value.lineName = ''
  form.value.controllerId = ''
})

function onQrScanned(code: string) {
  showScanner.value = false
  // The picker resolves the code (machine id, identifier or floor-plan handle) or says no station matches.
  form.value.stationId = code.trim()
  form.value.stationName = ''
}

// ── Draft Preservation ──────────────────────────────────────────────────────
const DRAFT_KEY = NEW_INCIDENT_DRAFT_KEY

function saveDraft() {
  if (typeof localStorage === 'undefined') return
  try {
    const data = {
      form: form.value,
      attachments: attachments.value,
      savedAt: new Date().toISOString()
    }
    localStorage.setItem(DRAFT_KEY, JSON.stringify(data))
  } catch (e) {
    console.warn('Failed to save draft:', e)
  }
}

function loadDraft() {
  if (typeof localStorage === 'undefined') return
  try {
    const saved = localStorage.getItem(DRAFT_KEY)
    if (saved) {
      const parsed = JSON.parse(saved)
      if (parsed?.form && !route.query.templateId && !route.query.stationId) {
        form.value = { ...form.value, ...parsed.form }
        if (parsed.attachments && Array.isArray(parsed.attachments)) {
          attachments.value = parsed.attachments
        }
        hasRestoredDraft.value = true
      }
    }
  } catch (e) {
    console.warn('Failed to load draft:', e)
  }
}

function clearDraft() {
  if (typeof localStorage === 'undefined') return
  localStorage.removeItem(DRAFT_KEY)
  hasRestoredDraft.value = false
  form.value = {
    stationId: '',
    stationName: '',
    machineType: '',
    groupId: '',
    lineName: '',
    controllerId: '',
    title: '',
    description: '',
    priority: 'Medium',
    category: 'Error',
    errorGroup: '',
    errorCode: '',
    tags: [],
    sfc: '',
    assignedTechnicianId: '',
    assignedTechnicianName: '',
    isLineStop: false,
    lineStopDurationMinutes: 0,
    responsibleDepartment: '',
    issueType: 'Maintenance',
    originatorType: 'ManualUser',
    externalOperatorId: '',
    externalOperatorName: ''
  }
  attachments.value = []
  toast.info('Draft discarded')
}

// Watch form deeply to auto-save draft
watch(
  () => [form.value, attachments.value],
  () => {
    saveDraft()
  },
  { deep: true }
)

// ── Lifecycle & Route Query Prefill ─────────────────────────────────────────
onMounted(async () => {
  await fetchRulesAndAbsences()
  loadDraft()

  const q = route.query
  if (q.stationId) {
    // A machine id, identifier or handle: the station picker resolves it to the machine id (or clears it).
    form.value.stationId = String(q.stationId).trim()
    form.value.stationName = ''
  }
  if (q.machineType) {
    form.value.machineType = q.machineType as string
  }
  if (q.groupId) {
    form.value.groupId = q.groupId as string
  }
  if (q.controllerId) {
    form.value.controllerId = q.controllerId as string
  }
  // `?lineStop=1` (launcher command "Raise a line stop"): a critical incident with the line stop flag.
  if (q.lineStop === '1' || q.lineStop === 'true') {
    form.value.isLineStop = true
    form.value.priority = 'Critical'
  }
  if (q.templateId) {
    const tmpl = getTemplateById(q.templateId as string)
    if (tmpl) {
      selectedCategory.value = tmpl.category
      selectedGroup.value = tmpl.errorGroup
      selectedTemplateId.value = tmpl.id
      applySelectedTemplate()
    }
  }
})

// ── Validation ──────────────────────────────────────────────────────────────
// Every missing required field is marked inline at once (aria-invalid plus the text under it); the
// focus moves to the first one. An error clears as soon as its field is filled in.
const fieldErrors = ref<NewTicketErrors>({})
const FIELD_INPUT_IDS: Record<NewTicketField, string> = {
  stationId: 'new-ticket-station',
  title: 'new-ticket-title',
  description: 'new-ticket-description'
}

watch(
  () => [form.value.stationId, form.value.title, form.value.description],
  () => {
    if (Object.keys(fieldErrors.value).length === 0) return
    const now = validateNewTicket(form.value)
    const kept: NewTicketErrors = {}
    for (const key of Object.keys(fieldErrors.value) as NewTicketField[]) {
      if (now[key]) kept[key] = fieldErrors.value[key]
    }
    fieldErrors.value = kept
  }
)

// ── Submission Handler ──────────────────────────────────────────────────────
async function handleSubmit() {
  fieldErrors.value = validateNewTicket(form.value)
  const firstInvalid = firstInvalidField(fieldErrors.value)
  if (firstInvalid) {
    await nextTick()
    if (typeof document !== 'undefined') document.getElementById(FIELD_INPUT_IDS[firstInvalid])?.focus()
    return
  }

  isSubmitting.value = true

  const payload = {
    stationId: form.value.stationId,
    stationName: form.value.stationName,
    machineType: form.value.machineType || undefined,
    groupId: form.value.groupId || undefined,
    controllerId: form.value.controllerId || undefined,
    title: form.value.title.trim(),
    description: form.value.description.trim(),
    priority: form.value.priority,
    category: form.value.category,
    errorGroup: form.value.errorGroup || undefined,
    errorCode: form.value.errorCode || undefined,
    tags: form.value.tags,
    sfc: form.value.sfc.trim() || undefined,
    assignedTechnicianId: form.value.assignedTechnicianName.trim() ? (form.value.assignedTechnicianId || undefined) : undefined,
    assignedTechnicianName: form.value.assignedTechnicianName.trim() || undefined,
    isLineStop: form.value.isLineStop,
    lineStopDurationMinutes: form.value.isLineStop ? Number(form.value.lineStopDurationMinutes || 0) : 0,
    responsibleDepartment: (form.value.responsibleDepartment as any) || undefined,
    issueType: form.value.issueType,
    originatorType: form.value.originatorType,
    externalOperatorId: form.value.externalOperatorId.trim() || undefined,
    externalOperatorName: form.value.externalOperatorName.trim() || undefined,
    attachments: attachments.value
  }

  try {
    if (typeof navigator !== 'undefined' && !navigator.onLine) {
      await queueOfflineTicket(payload)
      if (typeof localStorage !== 'undefined') localStorage.removeItem(DRAFT_KEY)
      toast.success('Incident saved offline. Will synchronize automatically when connected.')
      await fetchTickets()
      router.push('/dashboard/tickets')
      return
    }

    const res = await $fetch<{ success: boolean; ticket: any }>('/api/tickets', {
      method: 'POST',
      body: payload
    })

    if (res && res.success) {
      const ticketId = res.ticket?.id

      if (attachments.value.length > 0 && ticketId) {
        for (const att of attachments.value) {
          await uploadTicketAttachment(ticketId, att).catch(e => console.warn('Attachment upload failed:', e))
        }
      }

      if (typeof localStorage !== 'undefined') localStorage.removeItem(DRAFT_KEY)
      toast.success('Incident reported successfully')
      await fetchTickets()

      if (ticketId) {
        router.push(`/dashboard/tickets/${ticketId}`)
      } else {
        router.push('/dashboard/tickets')
      }
    } else {
      toast.error('Failed to submit incident ticket.')
    }
  } catch (err) {
    // The backend refused the ticket (unknown assignee, a machine of another organisation, no
    // permission): say why and keep the form; only an unreachable server queues it offline.
    if (isRequestRefused(err)) {
      toast.error(fetchErrorMessage(err, 'The ticket was refused.'))
      return
    }
    console.warn('Network request failed, queueing offline:', err)
    await queueOfflineTicket(payload)
    if (typeof localStorage !== 'undefined') localStorage.removeItem(DRAFT_KEY)
    toast.success('Offline mode: Incident queued for synchronization.')
    await fetchTickets()
    router.push('/dashboard/tickets')
  } finally {
    isSubmitting.value = false
  }
}

/**
 * Adds the tag typed into the tag input (normalised to a `#` prefix) and clears the input.
 * A duplicate is left in the input untouched. Duplicates are checked after normalisation, so `foo` and `#foo` are the same tag.
 */
function addTagFromInput(e: KeyboardEvent) {
  const input = e.target
  if (!(input instanceof HTMLInputElement)) return
  const tag = normalizeTicketTag(input.value)
  if (!tag || form.value.tags.includes(tag)) return
  form.value.tags.push(tag)
  input.value = ''
}
</script>

<template>
  <div class="space-y-6 pb-16">
    <!-- Page Header -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 pb-4 border-b border-border">
      <div class="flex items-center gap-3">
        <Button as-child variant="ghost" size="icon" class="rounded-lg h-9 w-9 text-muted-foreground hover:text-foreground">
          <NuxtLink to="/dashboard/tickets" aria-label="Back to tickets">
            <ArrowLeft class="size-4" aria-hidden="true" />
          </NuxtLink>
        </Button>
        <div>
          <div class="flex items-center gap-2.5">
            <Wrench class="size-5 shrink-0 text-muted-foreground" />
            <h1 class="text-2xl font-bold tracking-tight text-foreground">
              New ticket
            </h1>
          </div>
          <p class="text-xs text-muted-foreground mt-1">
            Report a fault on a station; it is routed to the people on duty.
          </p>
        </div>
      </div>

      <!-- Header Actions -->
      <div class="flex items-center gap-2">
        <Button
          type="button"
          variant="outline"
          size="sm"
          @click="showTemplateSelector = !showTemplateSelector"
          class="border-indigo-500/30 bg-indigo-500/10 text-indigo-600 dark:text-indigo-300 hover:bg-indigo-500/20 rounded-lg text-xs font-medium gap-1.5 h-8"
        >
          <span>{{ showTemplateSelector ? 'Hide Templates' : '4-Tier Templates' }}</span>
          <ChevronDown v-if="!showTemplateSelector" class="size-3" />
          <ChevronUp v-else class="size-3" />
        </Button>

        <NuxtLink to="/dashboard/tickets/templates">
          <Button variant="outline" size="sm" class="border-border text-xs rounded-lg h-8">
            Catalog
          </Button>
        </NuxtLink>
      </div>
    </div>

    <!-- Restored Draft Notice Banner -->
    <div
      v-if="hasRestoredDraft"
      class="flex items-center justify-between p-3 bg-muted/40 border border-border rounded-lg text-xs"
    >
      <div class="flex items-center gap-2 text-foreground font-medium">
        <CheckCircle2 class="size-4 text-emerald-500 shrink-0" />
        <span>Restored unsubmitted draft from your local device session.</span>
      </div>
      <Button
        variant="ghost"
        size="sm"
        @click="clearDraft"
        class="h-7 text-xs text-muted-foreground hover:text-destructive gap-1"
      >
        <RotateCcw class="size-3" />
        <span>Discard Draft</span>
      </Button>
    </div>

    <!-- 4-Tier Template Inline Drawer / Accordion -->
    <Card v-if="showTemplateSelector" class="border-indigo-500/30 bg-indigo-500/5 animate-in fade-in duration-200">
      <CardHeader class="pb-3 pt-4 px-5">
        <div class="flex items-center justify-between">
          <div class="flex items-center gap-2">
            <CardTitle class="text-sm font-bold text-indigo-950 dark:text-indigo-200">
              Standard Error Catalog (4-Level Hierarchy)
            </CardTitle>
          </div>
          <span class="text-2xs text-muted-foreground">Select category, group, and code to auto-populate failure details</span>
        </div>
      </CardHeader>
      <CardContent class="px-5 pb-4 space-y-3">
        <div class="grid grid-cols-1 md:grid-cols-3 gap-3">
          <div>
            <label class="block text-2xs font-bold text-muted-foreground mb-1">1. Category</label>
            <SegmentedControl
              v-model="selectedCategory"
              aria-label="1. Category"
              :options="CATEGORIES.map(c => ({ value: c, label: enumLabel(c) }))"
              block
            />
          </div>

          <div>
            <label class="block text-2xs font-bold text-muted-foreground mb-1">2. Error Group</label>
            <SearchableSelect
              v-model="selectedGroup"
              aria-label="2. Error Group"
              :options="availableGroups.map(g => ({ id: g, label: g }))"
              size="sm"
            />
          </div>

          <div>
            <label class="block text-2xs font-bold text-muted-foreground mb-1">3. Error Code & Template</label>
            <SearchableSelect
              v-model="selectedTemplateId"
              aria-label="3. Error Code & Template"
              :options="availableTemplates.map(t => ({ id: t.id, label: `[${t.errorCode}] ${t.shortDescription}` }))"
              size="sm"
            />
          </div>
        </div>

        <div class="flex justify-end gap-2 pt-1 border-t border-indigo-500/20">
          <Button
            size="sm"
            @click="applySelectedTemplate"
            class="bg-indigo-600 hover:bg-indigo-500 text-white text-xs font-semibold px-4 h-7 cursor-pointer"
          >
            Apply Template & Prefill
          </Button>
        </div>
      </CardContent>
    </Card>

    <!-- Inline QR Scanner Dynamic View -->
    <div v-if="showScanner" class="p-4 bg-card border border-border rounded-lg animate-in fade-in duration-200">
      <div class="flex items-center justify-between pb-3 mb-3 border-b border-border">
        <div class="flex items-center gap-2">
          <Camera class="size-4 text-indigo-500" />
          <span class="text-xs font-bold text-foreground">Scan Equipment / Machine Action QR</span>
        </div>
        <Button variant="ghost" size="sm" aria-label="Close the scanner" @click="showScanner = false" class="size-7 p-0 rounded-lg">
          <X class="size-4" />
        </Button>
      </div>
      <QrScanner @scanned="onQrScanned" @close="showScanner = false" />
    </div>

    <!-- Main Creation Form Grid -->
    <form @submit.prevent="handleSubmit" class="grid grid-cols-1 lg:grid-cols-12 gap-6">

      <!-- Left Column: Core Incident Definition -->
      <div class="lg:col-span-8 space-y-6">

        <!-- 1. Equipment & Station Selection -->
        <Card class="border-border bg-card">
          <CardHeader class="pb-3">
            <div class="flex items-center gap-2">
              <Factory class="size-4 text-indigo-500" />
              <CardTitle class="text-sm font-bold">Equipment & Floor Target</CardTitle>
            </div>
            <CardDescription class="text-xs">
              Select or scan the affected station, machine cluster, and controller node.
            </CardDescription>
          </CardHeader>
          <CardContent class="space-y-4">
            <div>
              <label for="new-ticket-station" class="block text-2xs font-semibold text-muted-foreground mb-1.5">
                Station / Machine Target <span class="text-rose-500" aria-hidden="true">*</span>
              </label>
              <div class="flex gap-2">
                <MachineSearchCombobox
                  v-model="form.stationId"
                  v-model:station-name="form.stationName"
                  input-id="new-ticket-station"
                  :invalid="!!fieldErrors.stationId"
                  :described-by="fieldErrors.stationId ? 'new-ticket-station-error' : undefined"
                  placeholder="Type machine ID, barcode, or search from discovered fleet..."
                  class="flex-1"
                  @select="onMachineSelected"
                />
                <Button
                  type="button"
                  variant="outline"
                  @click="showScanner = !showScanner"
                  class="border-indigo-500/30 bg-indigo-500/10 text-indigo-600 dark:text-indigo-300 hover:bg-indigo-500/20 rounded-lg text-xs font-semibold gap-1.5 shrink-0 h-9"
                >
                  <Camera class="size-4" />
                  <span>Scan QR</span>
                </Button>
              </div>
              <p v-if="fieldErrors.stationId" id="new-ticket-station-error" class="mt-1.5 text-xs text-destructive" data-testid="new-ticket-station-error">
                {{ fieldErrors.stationId }}
              </p>
              <div v-if="form.stationId && form.stationName" class="mt-1.5 text-xs text-muted-foreground flex items-center gap-1.5">
                <span class="text-indigo-600 dark:text-indigo-400 font-semibold">Identified:</span>
                <span class="text-foreground font-medium">{{ form.stationName }}</span>
                <span v-if="form.machineType" class="text-muted-foreground">({{ enumLabel(form.machineType) }})</span>
              </div>
            </div>

            <!-- Station context: read-only, filled from the picked station (names, never raw ids) -->
            <dl class="grid grid-cols-1 sm:grid-cols-3 gap-3 text-xs" data-testid="new-ticket-station-context">
              <div>
                <dt class="text-2xs font-semibold text-muted-foreground mb-1">Controller</dt>
                <dd class="text-foreground font-medium truncate" data-testid="new-ticket-controller">{{ form.controllerId || '—' }}</dd>
              </div>
              <div>
                <dt class="text-2xs font-semibold text-muted-foreground mb-1">Machine type</dt>
                <dd class="text-foreground font-medium truncate" data-testid="new-ticket-machine-type">{{ enumLabel(form.machineType) }}</dd>
              </div>
              <div>
                <dt class="text-2xs font-semibold text-muted-foreground mb-1">Line</dt>
                <dd class="text-foreground font-medium truncate" data-testid="new-ticket-line" :title="form.lineName ? undefined : form.groupId || undefined">
                  {{ form.lineName || (form.groupId ? `id ${shortId(form.groupId)}` : '—') }}
                </dd>
              </div>
            </dl>
          </CardContent>
        </Card>

        <!-- 2. Incident Summary & Failure Description -->
        <Card class="border-border bg-card">
          <CardHeader class="pb-3">
            <CardTitle class="text-sm font-bold">Failure Details & Observed Symptoms</CardTitle>
            <CardDescription class="text-xs">
              Clear title and detailed symptoms help technicians diagnose issues faster.
            </CardDescription>
          </CardHeader>
          <CardContent class="space-y-4">
            <div>
              <label for="new-ticket-title" class="block text-2xs font-semibold text-muted-foreground mb-1.5">
                Incident Title <span class="text-rose-500" aria-hidden="true">*</span>
              </label>
              <Input
                id="new-ticket-title"
                v-model="form.title"
                :aria-invalid="fieldErrors.title ? 'true' : undefined"
                :aria-describedby="fieldErrors.title ? 'new-ticket-title-error' : undefined"
                placeholder="e.g. Spindle Overheating & Abnormal Vibration on Axis 3"
                class="bg-background border-border rounded-lg text-xs font-medium text-foreground"
              />
              <p v-if="fieldErrors.title" id="new-ticket-title-error" class="mt-1.5 text-xs text-destructive" data-testid="new-ticket-title-error">
                {{ fieldErrors.title }}
              </p>
            </div>

            <div>
              <label for="new-ticket-description" class="block text-2xs font-semibold text-muted-foreground mb-1.5">
                Observed Symptoms & Fault Description <span class="text-rose-500" aria-hidden="true">*</span>
              </label>
              <textarea
                id="new-ticket-description"
                v-model="form.description"
                :aria-invalid="fieldErrors.description ? 'true' : undefined"
                :aria-describedby="fieldErrors.description ? 'new-ticket-description-error' : undefined"
                rows="4"
                placeholder="Describe what occurred, any PLC error codes on the HMI, thermal readings, abnormal noise, or cycle interruption..."
                class="w-full bg-background border border-border rounded-lg p-3 text-xs text-foreground placeholder:text-muted-foreground focus:outline-hidden focus:ring-1 focus:ring-primary aria-invalid:border-destructive"
              ></textarea>
              <p v-if="fieldErrors.description" id="new-ticket-description-error" class="mt-1.5 text-xs text-destructive" data-testid="new-ticket-description-error">
                {{ fieldErrors.description }}
              </p>
            </div>

            <!-- SFC Batch Serial Tracking -->
            <div>
              <label class="block text-2xs font-semibold text-muted-foreground mb-1.5 flex items-center gap-1.5">
                <Layers class="size-3.5 text-cyan-600 dark:text-cyan-400" />
                <span>Workpiece SFC Serial Number (Shop Floor Control)</span>
                <span class="text-2xs text-muted-foreground font-normal">(Optional)</span>
              </label>
              <Input
                v-model="form.sfc"
                placeholder="e.g. SFC-BAT-20261015-0941 (Serial active at time of defect)"
                class="bg-background border-border rounded-lg text-xs font-mono text-cyan-700 dark:text-cyan-300"
              />
            </div>

            <!-- Tags -->
            <div>
              <label class="block text-2xs font-semibold text-muted-foreground mb-1.5">
                Contextual Tags
              </label>
              <div class="flex flex-wrap gap-1.5 items-center">
                <Badge
                  v-for="(tag, idx) in form.tags"
                  :key="idx"
                  variant="outline"
                  class="text-xs py-0.5 px-2 font-mono gap-1 bg-muted/30"
                >
                  <span>{{ tag }}</span>
                  <button
                    type="button"
                    @click="form.tags.splice(idx, 1)"
                    class="text-muted-foreground hover:text-foreground"
                    :aria-label="`Remove tag ${tag}`"
                  >
                    <X class="size-3" />
                  </button>
                </Badge>
                <Input
                  placeholder="Type tag and press enter..."
                  class="w-48 h-7 text-xs bg-background"
                  @keydown.enter.prevent="addTagFromInput"
                />
              </div>
            </div>
          </CardContent>
        </Card>

        <!-- 3. Photo & Diagnostic Attachments -->
        <Card class="border-border bg-card">
          <CardHeader class="pb-3">
            <div class="flex items-center gap-2">
              <Paperclip class="size-4 text-muted-foreground" />
              <CardTitle class="text-sm font-bold">Defect Photos & Attachments</CardTitle>
            </div>
            <CardDescription class="text-xs">
              Upload machine photos, error screen captures, or thermal camera frames.
            </CardDescription>
          </CardHeader>
          <CardContent>
            <ImageAttachmentUploader
              v-model="attachments"
              label="Upload machine or defect photos"
              :max-files="5"
            />
          </CardContent>
        </Card>
      </div>

      <!-- Right Column: Priority, Classification, Line Stop, Routing -->
      <div class="lg:col-span-4 space-y-6">

        <!-- 1. Priority Selector -->
        <Card class="border-border bg-card">
          <CardHeader class="pb-3">
            <CardTitle class="text-sm font-bold">Priority Level</CardTitle>
          </CardHeader>
          <CardContent class="space-y-2">
            <SegmentedControl
              v-model="form.priority"
              :options="priorityOptions()"
              block
              aria-label="Priority"
              data-testid="ticket-priority"
            />
          </CardContent>
        </Card>

        <!-- 2. Category Selector -->
        <Card class="border-border bg-card">
          <CardHeader class="pb-3">
            <CardTitle class="text-sm font-bold">Category</CardTitle>
          </CardHeader>
          <CardContent>
            <SegmentedControl
              v-model="form.category"
              :options="CATEGORIES.map(c => ({ value: c, label: enumLabel(c) }))"
              block
              aria-label="Category"
              data-testid="ticket-category"
            />
          </CardContent>
        </Card>

        <!-- 3. Line Stop & Active Plant Downtime -->
        <Card
          class="border-border bg-card transition-colors"
          :class="form.isLineStop ? 'border-rose-500/40 bg-rose-500/5' : ''"
        >
          <CardHeader class="pb-3">
            <div class="flex items-center justify-between">
              <label class="flex items-center gap-2 cursor-pointer font-bold text-xs">
                <input
                  type="checkbox"
                  aria-label="Line stop (active downtime)"
                  v-model="form.isLineStop"
                  class="rounded size-4 text-rose-600 focus:ring-rose-500 cursor-pointer"
                />
                <span class="flex items-center gap-1.5 text-rose-600 dark:text-rose-400">
                  <Flame class="size-4" />
                  Line Stop (Active Downtime)
                </span>
              </label>
            </div>
          </CardHeader>
          <CardContent v-if="form.isLineStop" class="space-y-3 pt-0">
            <div class="flex items-center justify-between gap-2 p-2.5 rounded-lg bg-rose-500/10 border border-rose-500/20 text-xs">
              <span class="text-muted-foreground font-medium">Estimated Stoppage Duration:</span>
              <div class="flex items-center gap-1.5">
                <Input
                  v-model.number="form.lineStopDurationMinutes"
                  type="number"
                  min="0"
                  class="w-20 h-7 text-xs bg-background text-right font-mono"
                  placeholder="0"
                />
                <span class="text-muted-foreground font-mono">min</span>
              </div>
            </div>
          </CardContent>
        </Card>

        <!-- 4. Department & Attribution -->
        <Card class="border-border bg-card">
          <CardHeader class="pb-3">
            <CardTitle class="text-sm font-bold">Ownership & Department</CardTitle>
          </CardHeader>
          <CardContent class="space-y-3.5 text-xs">
            <div>
              <label class="block text-2xs font-semibold text-muted-foreground mb-1">
                Responsible Department
              </label>
              <SearchableSelect
                v-model="form.responsibleDepartment"
                aria-label="Responsible Department"
                :options="[{ id: 'Assy', label: 'Assy (Assembly)' }, { id: 'SMT', label: 'SMT (Surface Mount)' }, { id: 'Test', label: 'Test (End of Line)' }, { id: 'IT', label: 'IT Infrastructure' }, { id: 'MES', label: 'MES Operations' }, { id: 'SAP', label: 'SAP / ERP' }, { id: 'ProcessEngineering', label: 'Process Engineering' }, { id: 'ProductOwner', label: 'Product Owner' }, { id: 'Robotics', label: 'Robotics & Automation' }, { id: 'Vision', label: 'Machine Vision' }]"
                placeholder="Unassigned"
                clearable
                empty-value=""
                size="sm"
              />
            </div>

            <div>
              <label class="block text-2xs font-semibold text-muted-foreground mb-1">
                Issue Type
              </label>
              <ChipGroup
                v-model="form.issueType"
                aria-label="Issue Type"
                :options="[{ value: 'Maintenance', label: 'Maintenance' }, { value: 'Transient', label: 'Transient' }, { value: 'Improvement', label: 'Improvement' }, { value: 'Other', label: 'Other' }]"
              />
            </div>

            <div>
              <label class="block text-2xs font-semibold text-muted-foreground mb-1">
                Originator Type
              </label>
              <ChipGroup
                v-model="form.originatorType"
                aria-label="Originator Type"
                :options="[{ value: 'ManualUser', label: 'Manual user' }, { value: 'MachineAutomatic', label: 'Machine automatic' }, { value: 'ScheduledMaintenance', label: 'Scheduled PM' }]"
              />
            </div>

            <!-- Optional External Operator -->
            <div class="grid grid-cols-2 gap-2 pt-1 border-t border-border">
              <div>
                <label class="block text-2xs font-semibold text-muted-foreground mb-1">
                  Operator Badge ID
                </label>
                <Input
                  v-model="form.externalOperatorId"
                  placeholder="e.g. OP-8821"
                  class="h-7 text-xs bg-background"
                />
              </div>
              <div>
                <label class="block text-2xs font-semibold text-muted-foreground mb-1">
                  Operator Name
                </label>
                <Input
                  v-model="form.externalOperatorName"
                  placeholder="e.g. John Doe"
                  class="h-7 text-xs bg-background"
                />
              </div>
            </div>
          </CardContent>
        </Card>

        <!-- 5. Assigned Technician & Auto-Routing -->
        <Card class="border-border bg-card">
          <CardHeader class="pb-3">
            <CardTitle class="text-sm font-bold">Technician Assignment</CardTitle>
          </CardHeader>
          <CardContent class="space-y-3">
            <!-- Suggested Technician Recommendation -->
            <div
              v-if="suggestedTech"
              class="p-3 rounded-lg bg-indigo-500/10 border border-indigo-500/20 flex items-center justify-between"
            >
              <div class="flex items-center gap-2 min-w-0">
                <UserCheck class="size-4 text-indigo-600 dark:text-indigo-400 shrink-0" />
                <div class="min-w-0">
                  <div class="text-xs font-bold text-foreground truncate">
                    {{ suggestedTech.isAbsent ? (suggestedTech.backupTechnicianName || suggestedTech.technicianName) : suggestedTech.technicianName }}
                  </div>
                  <div class="text-2xs text-muted-foreground">
                    Suggested via {{ suggestedTech.sourceLabel }}
                  </div>
                  <div v-if="suggestedTech.isAbsent" class="text-xs text-amber-600 dark:text-amber-400 font-medium">
                    Primary tech away. Rerouted to backup.
                  </div>
                </div>
              </div>
              <Button
                type="button"
                size="sm"
                @click="useSuggestedTechnician"
                class="h-7 text-xs px-2.5 bg-indigo-600 hover:bg-indigo-500 text-white font-semibold cursor-pointer shrink-0"
              >
                Assign
              </Button>
            </div>

            <!-- Searchable Combobox for Technician -->
            <div>
              <SearchableTargetCombobox
                v-model="form.assignedTechnicianName"
                placeholder="Search a technician or engineer of your organisation..."
                category-label="Floor Technicians & Engineers"
                icon-type="user"
                :query-fn="queryCandidateTechnicians"
                @select="onTechnicianPicked"
                @clear="onTechnicianCleared"
              />
            </div>
          </CardContent>
        </Card>

        <!-- Submit & Navigation Action Card -->
        <Card class="border-border bg-card">
          <CardContent class="pt-6 space-y-3">
            <Button
              type="submit"
              :disabled="isSubmitting"
              class="w-full h-10 text-xs font-bold bg-primary hover:bg-primary/90 text-primary-foreground rounded-lg flex items-center justify-center gap-2 cursor-pointer"
            >
              <Send class="size-4" />
              <span v-if="!isSubmitting">Dispatch Incident Ticket</span>
              <span v-else>Submitting...</span>
            </Button>

            <NuxtLink to="/dashboard/tickets" class="block w-full">
              <Button
                type="button"
                variant="ghost"
                class="w-full h-9 text-xs font-semibold text-muted-foreground hover:text-foreground rounded-lg"
              >
                Cancel & Return
              </Button>
            </NuxtLink>
          </CardContent>
        </Card>

      </div>
    </form>
  </div>
</template>
