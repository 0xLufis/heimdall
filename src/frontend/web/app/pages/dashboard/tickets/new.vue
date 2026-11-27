<script setup lang="ts">
import { useAppI18n } from '~/composables/useAppI18n'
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

// i18n: every user-visible text goes through t()
// i18n-allow: SFC
const { t, tEnum } = useAppI18n()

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
  toast.success(t('tickets.new.templateApplied', { code: tmpl.errorCode }))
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
    toast.success(t('tickets.new.assigned', { name: techName }))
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
  toast.info(t('tickets.new.draftDiscarded'))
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
      toast.success(t('tickets.new.savedOffline'))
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
      toast.success(t('tickets.new.reported'))
      await fetchTickets()

      if (ticketId) {
        router.push(`/dashboard/tickets/${ticketId}`)
      } else {
        router.push('/dashboard/tickets')
      }
    } else {
      toast.error(t('tickets.new.submitFailed'))
    }
  } catch (err) {
    // The backend refused the ticket (unknown assignee, a machine of another organisation, no
    // permission): say why and keep the form; only an unreachable server queues it offline.
    if (isRequestRefused(err)) {
      toast.error(fetchErrorMessage(err, t('tickets.new.refused')))
      return
    }
    console.warn('Network request failed, queueing offline:', err)
    await queueOfflineTicket(payload)
    if (typeof localStorage !== 'undefined') localStorage.removeItem(DRAFT_KEY)
    toast.success(t('tickets.new.queuedOffline'))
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
          <NuxtLink to="/dashboard/tickets" :aria-label="t('tickets.new.backToTickets')">
            <ArrowLeft class="size-4" aria-hidden="true" />
          </NuxtLink>
        </Button>
        <div>
          <div class="flex items-center gap-2.5">
            <Wrench class="size-5 shrink-0 text-muted-foreground" />
            <h1 class="text-2xl font-bold tracking-tight text-foreground">
              {{ t('tickets.new.title') }}
            </h1>
          </div>
          <p class="text-xs text-muted-foreground mt-1">
            {{ t('tickets.new.subtitle') }}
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
          <span>{{ showTemplateSelector ? t('tickets.new.hideTemplates') : t('tickets.new.showTemplates') }}</span>
          <ChevronDown v-if="!showTemplateSelector" class="size-3" />
          <ChevronUp v-else class="size-3" />
        </Button>

        <NuxtLink to="/dashboard/tickets/templates">
          <Button variant="outline" size="sm" class="border-border text-xs rounded-lg h-8">
            {{ t('tickets.new.catalog') }}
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
        <span>{{ t('tickets.new.draftRestored') }}</span>
      </div>
      <Button
        variant="ghost"
        size="sm"
        @click="clearDraft"
        class="h-7 text-xs text-muted-foreground hover:text-destructive gap-1"
      >
        <RotateCcw class="size-3" />
        <span>{{ t('tickets.new.discardDraft') }}</span>
      </Button>
    </div>

    <!-- 4-Tier Template Inline Drawer / Accordion -->
    <Card v-if="showTemplateSelector" class="border-indigo-500/30 bg-indigo-500/5 animate-in fade-in duration-200">
      <CardHeader class="pb-3 pt-4 px-5">
        <div class="flex items-center justify-between">
          <div class="flex items-center gap-2">
            <CardTitle class="text-sm font-bold text-indigo-950 dark:text-indigo-200">
              {{ t('tickets.new.catalogTitle') }}
            </CardTitle>
          </div>
          <span class="text-2xs text-muted-foreground">{{ t('tickets.new.catalogHint') }}</span>
        </div>
      </CardHeader>
      <CardContent class="px-5 pb-4 space-y-3">
        <div class="grid grid-cols-1 md:grid-cols-3 gap-3">
          <div>
            <label class="block text-2xs font-bold text-muted-foreground mb-1">{{ t('tickets.new.step.category') }}</label>
            <SegmentedControl
              v-model="selectedCategory"
              :aria-label="t('tickets.new.step.category')"
              :options="CATEGORIES.map(c => ({ value: c, label: tEnum('tickets.category', c) }))"
              block
            />
          </div>

          <div>
            <label class="block text-2xs font-bold text-muted-foreground mb-1">{{ t('tickets.new.step.group') }}</label>
            <SearchableSelect
              v-model="selectedGroup"
              :aria-label="t('tickets.new.step.group')"
              :options="availableGroups.map(g => ({ id: g, label: g }))"
              size="sm"
            />
          </div>

          <div>
            <label class="block text-2xs font-bold text-muted-foreground mb-1">{{ t('tickets.new.step.code') }}</label>
            <SearchableSelect
              v-model="selectedTemplateId"
              :aria-label="t('tickets.new.step.code')"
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
            {{ t('tickets.new.applyTemplate') }}
          </Button>
        </div>
      </CardContent>
    </Card>

    <!-- Inline QR Scanner Dynamic View -->
    <div v-if="showScanner" class="p-4 bg-card border border-border rounded-lg animate-in fade-in duration-200">
      <div class="flex items-center justify-between pb-3 mb-3 border-b border-border">
        <div class="flex items-center gap-2">
          <Camera class="size-4 text-indigo-500" />
          <span class="text-xs font-bold text-foreground">{{ t('tickets.new.scannerTitle') }}</span>
        </div>
        <Button variant="ghost" size="sm" :aria-label="t('tickets.new.closeScanner')" @click="showScanner = false" class="size-7 p-0 rounded-lg">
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
              <CardTitle class="text-sm font-bold">{{ t('tickets.new.equipmentTitle') }}</CardTitle>
            </div>
            <CardDescription class="text-xs">
              {{ t('tickets.new.equipmentHint') }}
            </CardDescription>
          </CardHeader>
          <CardContent class="space-y-4">
            <div>
              <label for="new-ticket-station" class="block text-2xs font-semibold text-muted-foreground mb-1.5">
                {{ t('tickets.new.station') }} <span class="text-rose-500" aria-hidden="true">*</span>
              </label>
              <div class="flex gap-2">
                <MachineSearchCombobox
                  v-model="form.stationId"
                  v-model:station-name="form.stationName"
                  input-id="new-ticket-station"
                  :invalid="!!fieldErrors.stationId"
                  :described-by="fieldErrors.stationId ? 'new-ticket-station-error' : undefined"
                  :placeholder="t('tickets.new.stationPlaceholder')"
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
                  <span>{{ t('tickets.new.scanQr') }}</span>
                </Button>
              </div>
              <p v-if="fieldErrors.stationId" id="new-ticket-station-error" class="mt-1.5 text-xs text-destructive" data-testid="new-ticket-station-error">
                {{ fieldErrors.stationId }}
              </p>
              <div v-if="form.stationId && form.stationName" class="mt-1.5 text-xs text-muted-foreground flex items-center gap-1.5">
                <span class="text-indigo-600 dark:text-indigo-400 font-semibold">{{ t('tickets.new.identified') }}</span>
                <span class="text-foreground font-medium">{{ form.stationName }}</span>
                <span v-if="form.machineType" class="text-muted-foreground">({{ enumLabel(form.machineType) }})</span>
              </div>
            </div>

            <!-- Station context: read-only, filled from the picked station (names, never raw ids) -->
            <dl class="grid grid-cols-1 sm:grid-cols-3 gap-3 text-xs" data-testid="new-ticket-station-context">
              <div>
                <dt class="text-2xs font-semibold text-muted-foreground mb-1">{{ t('tickets.new.controller') }}</dt>
                <dd class="text-foreground font-medium truncate" data-testid="new-ticket-controller">{{ form.controllerId || '—' }}</dd>
              </div>
              <div>
                <dt class="text-2xs font-semibold text-muted-foreground mb-1">{{ t('tickets.new.machineType') }}</dt>
                <dd class="text-foreground font-medium truncate" data-testid="new-ticket-machine-type">{{ enumLabel(form.machineType) }}</dd>
              </div>
              <div>
                <dt class="text-2xs font-semibold text-muted-foreground mb-1">{{ t('tickets.new.line') }}</dt>
                <dd class="text-foreground font-medium truncate" data-testid="new-ticket-line" :title="form.lineName ? undefined : form.groupId || undefined">
                  {{ form.lineName || (form.groupId ? t('tickets.new.lineId', { id: shortId(form.groupId) }) : '—') }}
                </dd>
              </div>
            </dl>
          </CardContent>
        </Card>

        <!-- 2. Incident Summary & Failure Description -->
        <Card class="border-border bg-card">
          <CardHeader class="pb-3">
            <CardTitle class="text-sm font-bold">{{ t('tickets.new.detailsTitle') }}</CardTitle>
            <CardDescription class="text-xs">
              {{ t('tickets.new.detailsHint') }}
            </CardDescription>
          </CardHeader>
          <CardContent class="space-y-4">
            <div>
              <label for="new-ticket-title" class="block text-2xs font-semibold text-muted-foreground mb-1.5">
                {{ t('tickets.new.incidentTitle') }} <span class="text-rose-500" aria-hidden="true">*</span>
              </label>
              <Input
                id="new-ticket-title"
                v-model="form.title"
                :aria-invalid="fieldErrors.title ? 'true' : undefined"
                :aria-describedby="fieldErrors.title ? 'new-ticket-title-error' : undefined"
                :placeholder="t('tickets.new.incidentTitlePlaceholder')"
                class="bg-background border-border rounded-lg text-xs font-medium text-foreground"
              />
              <p v-if="fieldErrors.title" id="new-ticket-title-error" class="mt-1.5 text-xs text-destructive" data-testid="new-ticket-title-error">
                {{ fieldErrors.title }}
              </p>
            </div>

            <div>
              <label for="new-ticket-description" class="block text-2xs font-semibold text-muted-foreground mb-1.5">
                {{ t('tickets.new.description') }} <span class="text-rose-500" aria-hidden="true">*</span>
              </label>
              <textarea
                id="new-ticket-description"
                v-model="form.description"
                :aria-invalid="fieldErrors.description ? 'true' : undefined"
                :aria-describedby="fieldErrors.description ? 'new-ticket-description-error' : undefined"
                rows="4"
                :placeholder="t('tickets.new.descriptionPlaceholder')"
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
                <span>{{ t('tickets.new.sfc') }}</span>
                <span class="text-2xs text-muted-foreground font-normal">{{ t('tickets.new.optional') }}</span>
              </label>
              <Input
                v-model="form.sfc"
                :placeholder="t('tickets.new.sfcPlaceholder')"
                class="bg-background border-border rounded-lg text-xs font-mono text-cyan-700 dark:text-cyan-300"
              />
            </div>

            <!-- Tags -->
            <div>
              <label class="block text-2xs font-semibold text-muted-foreground mb-1.5">
                {{ t('tickets.new.tags') }}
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
                    :aria-label="t('tickets.new.removeTag', { tag })"
                  >
                    <X class="size-3" />
                  </button>
                </Badge>
                <Input
                  :placeholder="t('tickets.new.tagPlaceholder')"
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
              <CardTitle class="text-sm font-bold">{{ t('tickets.new.attachmentsTitle') }}</CardTitle>
            </div>
            <CardDescription class="text-xs">
              {{ t('tickets.new.attachmentsHint') }}
            </CardDescription>
          </CardHeader>
          <CardContent>
            <ImageAttachmentUploader
              v-model="attachments"
              :label="t('tickets.new.uploadLabel')"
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
            <CardTitle class="text-sm font-bold">{{ t('tickets.new.priorityTitle') }}</CardTitle>
          </CardHeader>
          <CardContent class="space-y-2">
            <SegmentedControl
              v-model="form.priority"
              :options="priorityOptions(undefined, v => tEnum('tickets.priority', v))"
              block
              :aria-label="t('tickets.new.priority')"
              data-testid="ticket-priority"
            />
          </CardContent>
        </Card>

        <!-- 2. Category Selector -->
        <Card class="border-border bg-card">
          <CardHeader class="pb-3">
            <CardTitle class="text-sm font-bold">{{ t('tickets.new.categoryTitle') }}</CardTitle>
          </CardHeader>
          <CardContent>
            <SegmentedControl
              v-model="form.category"
              :options="CATEGORIES.map(c => ({ value: c, label: tEnum('tickets.category', c) }))"
              block
              :aria-label="t('tickets.new.categoryTitle')"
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
                  :aria-label="t('tickets.new.lineStopLabel')"
                  v-model="form.isLineStop"
                  class="rounded size-4 text-rose-600 focus:ring-rose-500 cursor-pointer"
                />
                <span class="flex items-center gap-1.5 text-rose-600 dark:text-rose-400">
                  <Flame class="size-4" />
                  {{ t('tickets.new.lineStop') }}
                </span>
              </label>
            </div>
          </CardHeader>
          <CardContent v-if="form.isLineStop" class="space-y-3 pt-0">
            <div class="flex items-center justify-between gap-2 p-2.5 rounded-lg bg-rose-500/10 border border-rose-500/20 text-xs">
              <span class="text-muted-foreground font-medium">{{ t('tickets.new.stoppageDuration') }}</span>
              <div class="flex items-center gap-1.5">
                <Input
                  v-model.number="form.lineStopDurationMinutes"
                  type="number"
                  min="0"
                  class="w-20 h-7 text-xs bg-background text-right font-mono"
                  placeholder="0"
                />
                <span class="text-muted-foreground font-mono">{{ t('tickets.new.minutes') }}</span>
              </div>
            </div>
          </CardContent>
        </Card>

        <!-- 4. Department & Attribution -->
        <Card class="border-border bg-card">
          <CardHeader class="pb-3">
            <CardTitle class="text-sm font-bold">{{ t('tickets.new.ownershipTitle') }}</CardTitle>
          </CardHeader>
          <CardContent class="space-y-3.5 text-xs">
            <div>
              <label class="block text-2xs font-semibold text-muted-foreground mb-1">
                {{ t('tickets.new.department') }}
              </label>
              <SearchableSelect
                v-model="form.responsibleDepartment"
                :aria-label="t('tickets.new.department')"
                :options="(['Assy', 'SMT', 'Test', 'IT', 'MES', 'SAP', 'ProcessEngineering', 'ProductOwner', 'Robotics', 'Vision'] as const).map(id => ({ id, label: t(`tickets.new.dept.${id}`) }))"
                :placeholder="t('tickets.new.unassigned')"
                clearable
                empty-value=""
                size="sm"
              />
            </div>

            <div>
              <label class="block text-2xs font-semibold text-muted-foreground mb-1">
                {{ t('tickets.new.issueType') }}
              </label>
              <ChipGroup
                v-model="form.issueType"
                :aria-label="t('tickets.new.issueType')"
                :options="(['Maintenance', 'Transient', 'Improvement', 'Other'] as const).map(value => ({ value, label: tEnum('tickets.issueType', value) }))"
              />
            </div>

            <div>
              <label class="block text-2xs font-semibold text-muted-foreground mb-1">
                {{ t('tickets.new.originatorType') }}
              </label>
              <ChipGroup
                v-model="form.originatorType"
                :aria-label="t('tickets.new.originatorType')"
                :options="(['ManualUser', 'MachineAutomatic', 'ScheduledMaintenance'] as const).map(value => ({ value, label: t(`tickets.new.originator.${value}`) }))"
              />
            </div>

            <!-- Optional External Operator -->
            <div class="grid grid-cols-2 gap-2 pt-1 border-t border-border">
              <div>
                <label class="block text-2xs font-semibold text-muted-foreground mb-1">
                  {{ t('tickets.new.operatorBadge') }}
                </label>
                <Input
                  v-model="form.externalOperatorId"
                  :placeholder="t('tickets.new.operatorBadgePlaceholder')"
                  class="h-7 text-xs bg-background"
                />
              </div>
              <div>
                <label class="block text-2xs font-semibold text-muted-foreground mb-1">
                  {{ t('tickets.new.operatorName') }}
                </label>
                <Input
                  v-model="form.externalOperatorName"
                  :placeholder="t('tickets.new.operatorNamePlaceholder')"
                  class="h-7 text-xs bg-background"
                />
              </div>
            </div>
          </CardContent>
        </Card>

        <!-- 5. Assigned Technician & Auto-Routing -->
        <Card class="border-border bg-card">
          <CardHeader class="pb-3">
            <CardTitle class="text-sm font-bold">{{ t('tickets.new.technicianTitle') }}</CardTitle>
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
                    {{ t('tickets.new.suggestedVia', { source: suggestedTech.sourceLabel }) }}
                  </div>
                  <div v-if="suggestedTech.isAbsent" class="text-xs text-amber-600 dark:text-amber-400 font-medium">
                    {{ t('tickets.new.rerouted') }}
                  </div>
                </div>
              </div>
              <Button
                type="button"
                size="sm"
                @click="useSuggestedTechnician"
                class="h-7 text-xs px-2.5 bg-indigo-600 hover:bg-indigo-500 text-white font-semibold cursor-pointer shrink-0"
              >
                {{ t('tickets.new.assign') }}
              </Button>
            </div>

            <!-- Searchable Combobox for Technician -->
            <div>
              <SearchableTargetCombobox
                v-model="form.assignedTechnicianName"
                :placeholder="t('tickets.new.technicianPlaceholder')"
                :category-label="t('tickets.new.technicianCategory')"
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
              <span v-if="!isSubmitting">{{ t('tickets.new.submit') }}</span>
              <span v-else>{{ t('tickets.new.submitting') }}</span>
            </Button>

            <NuxtLink to="/dashboard/tickets" class="block w-full">
              <Button
                type="button"
                variant="ghost"
                class="w-full h-9 text-xs font-semibold text-muted-foreground hover:text-foreground rounded-lg"
              >
                {{ t('tickets.new.cancel') }}
              </Button>
            </NuxtLink>
          </CardContent>
        </Card>

      </div>
    </form>
  </div>
</template>
