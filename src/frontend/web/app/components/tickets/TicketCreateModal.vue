<script setup lang="ts">
import { uploadTicketAttachment } from '~/utils/ticketAttachmentUpload'
import { ref, watch, computed, defineAsyncComponent, onMounted } from 'vue'
import {
  Plus,
  Camera,
  AlertTriangle,
  X,
  Sparkles,
  Layers,
  UserCheck,
  Paperclip,
  ChevronDown,
  ChevronUp,
  Flame,
} from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import MachineSearchCombobox from '~/components/tickets/MachineSearchCombobox.vue'
import ImageAttachmentUploader from '~/components/tickets/ImageAttachmentUploader.vue'
import SearchableTargetCombobox, { type TargetItem } from '~/components/common/SearchableTargetCombobox.vue'
const QrScanner = defineAsyncComponent(() => import('~/components/ui/qr-scanner/QrScanner.vue'))
import { useOfflineTickets } from '~/composables/useOfflineTickets'
import { toast } from 'vue-sonner'
import { fetchErrorMessage, isRequestRefused } from '~/utils/fetchError'
import {
  CATEGORIES,
  getGroupsByCategory,
  getTemplatesByGroup,
  getTemplateById,
} from '~/utils/errorTemplateEngine'
import { resolvePreferredTechnician } from '~/utils/technicianInheritance'
import { parseQrUri } from '~/utils/qrActionGenerator'
import type { TicketAttachment, TechnicianRule, ShiftAbsenceRecord, TicketIssueType, TicketOriginatorType } from '~/types/maintenance'

const props = defineProps<{
  open: boolean
  prefilledStation?: string
  prefilledMachineType?: string
  prefilledGroupId?: string
  prefilledTemplateId?: string
}>()

const emit = defineEmits<{
  (e: 'update:open', val: boolean): void
  (e: 'created', ticket: any): void
}>()

const { queueOfflineTicket } = useOfflineTickets()

const showScanner = ref(false)
const isSubmitting = ref(false)
const errorMessage = ref<string | null>(null)

// ── Form State ─────────────────────────────────────────────────────────────
const form = ref({
  stationId: props.prefilledStation || '',
  stationName: props.prefilledStation ? `Station ${props.prefilledStation}` : '',
  machineType: props.prefilledMachineType || '',
  groupId: props.prefilledGroupId || '',
  controllerId: '',
  title: '',
  description: '',
  priority: 'Medium' as 'Low' | 'Medium' | 'High' | 'Critical',
  category: 'Error' as 'Prevention' | 'Error' | 'Improvement' | 'ETC',
  errorGroup: '',
  errorCode: '',
  tags: [] as string[],
  sfc: '',
  assignedTechnicianName: '',
  isLineStop: false,
  lineStopDurationMinutes: 0,
  responsibleDepartment: '' as string,
  issueType: 'Maintenance' as TicketIssueType,
  originatorType: 'ManualUser' as TicketOriginatorType,
  externalOperatorId: '',
  externalOperatorName: ''
})

const attachments = ref<TicketAttachment[]>([])

// ── Template Engine State ──────────────────────────────────────────────────
const showTemplateSelector = ref(false)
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
}

watch(() => [props.open, props.prefilledTemplateId] as const, ([isOpen, tId]) => {
  if (isOpen && tId) {
    const tmpl = getTemplateById(tId)
    if (tmpl) {
      selectedCategory.value = tmpl.category
      selectedGroup.value = tmpl.errorGroup
      selectedTemplateId.value = tmpl.id
      applySelectedTemplate()
    }
  }
})

// ── Preferred Technician Suggestion ────────────────────────────────────────
const rules = ref<TechnicianRule[]>([])
const absences = ref<ShiftAbsenceRecord[]>([])

async function fetchRulesAndAbsences() {
  try {
    const [r, a] = await Promise.all([
      $fetch<TechnicianRule[]>('/api/technicians/rules').catch(() => []),
      $fetch<ShiftAbsenceRecord[]>('/api/technicians/absences').catch(() => [])
    ])
    rules.value = r
    absences.value = a
  } catch (err) {
    console.warn('[TicketCreateModal] technician rules / absences unavailable; suggestions use none:', err)
  }
}

onMounted(() => {
  fetchRulesAndAbsences()
})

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
    if (suggestedTech.value.isAbsent && suggestedTech.value.backupTechnicianName) {
      form.value.assignedTechnicianName = suggestedTech.value.backupTechnicianName
    } else {
      form.value.assignedTechnicianName = suggestedTech.value.technicianName
    }
  }
}

async function queryCandidateTechnicians(_q: string): Promise<TargetItem[]> {
  try {
    const cands = await $fetch<any[]>('/api/technicians/candidates')
    return cands.map(c => ({
      id: c.id,
      label: c.name,
      sublabel: [c.department, c.specialization].filter(Boolean).join(' • ') || c.email,
      badge: c.role.replace('_', ' '),
      isOutOfOffice: c.isOutOfOffice,
      raw: c
    }))
  } catch {
    return []
  }
}

// ── Handlers ───────────────────────────────────────────────────────────────
function onQrScanned(code: string) {
  showScanner.value = false
  // Scanned content may be a full Heimdall action URI; extract the station instead of
  // storing the whole URL as the station identifier.
  const parsed = parseQrUri(code)
  const stationId = (parsed ? parsed.stationId : code)?.trim().slice(0, 128) || ''
  if (!stationId) return
  form.value.stationId = stationId
  form.value.stationName = `Station ${stationId}`
  if (parsed?.machineType) form.value.machineType = parsed.machineType
  if (parsed?.groupId) form.value.groupId = parsed.groupId
}

function onMachineSelected(m: any) {
  form.value.stationId = m.customIdentifier || m.name || m.id
  form.value.stationName = m.displayName || m.name || form.value.stationId
  form.value.machineType = m.machineType || ''
  form.value.groupId = m.groupId || ''
  form.value.controllerId = m.controllers?.[0]?.hostname || ''
}

async function handleSubmit() {
  if (!form.value.title.trim() || !form.value.description.trim()) {
    errorMessage.value = 'Please provide both ticket title and failure description.'
    return
  }

  isSubmitting.value = true
  errorMessage.value = null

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
    assignedTechnicianName: form.value.assignedTechnicianName.trim() || undefined,
    reportedByUserName: 'Operator (PWA)',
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
      const offlineTicket = await queueOfflineTicket(payload)
      emit('created', offlineTicket)
      emit('update:open', false)
      resetForm()
      return
    }

    const res = await $fetch<{ success: boolean; ticket: any }>('/api/tickets', {
      method: 'POST',
      body: payload
    })

    if (res && res.success) {
      // If there are attachments, upload them to the ticket
      if (attachments.value.length > 0 && res.ticket?.id) {
        for (const att of attachments.value) {
          await uploadTicketAttachment(res.ticket.id, att).catch(e => console.warn('Attachment upload failed', e))
        }
      }

      emit('created', res.ticket)
      emit('update:open', false)
      resetForm()
    }
  } catch (err) {
    // A refusal (400 unknown assignee / foreign machine, 403) is shown, not queued as a local copy.
    if (isRequestRefused(err)) {
      toast.error(fetchErrorMessage(err, 'The ticket was refused.'))
      return
    }
    console.warn('Network request failed, queueing ticket offline:', err)
    const offlineTicket = await queueOfflineTicket(payload)
    emit('created', offlineTicket)
    emit('update:open', false)
    resetForm()
  } finally {
    isSubmitting.value = false
  }
}

function resetForm() {
  form.value = {
    stationId: '',
    stationName: '',
    machineType: '',
    groupId: '',
    controllerId: '',
    title: '',
    description: '',
    priority: 'Medium',
    category: 'Error',
    errorGroup: '',
    errorCode: '',
    tags: [],
    sfc: '',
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
  errorMessage.value = null
}

function handleClose() {
  emit('update:open', false)
}
</script>

<template>
  <div v-if="open" role="dialog" aria-modal="true" class="w-full my-4 animate-in fade-in duration-200">
    <div class="bg-card border border-border rounded-3xl shadow-xl w-full max-w-3xl mx-auto overflow-hidden">
      
      <!-- Header -->
      <div class="p-6 border-b border-border flex items-center justify-between bg-muted/40">
        <div class="flex items-center gap-3">
          <div class="p-2.5 rounded-2xl bg-indigo-600/10 text-indigo-600 dark:text-indigo-400 border border-indigo-500/20">
            <Plus class="h-6 w-6" />
          </div>
          <div>
            <h3 class="text-lg font-black uppercase tracking-tight text-foreground">
              Report Maintenance Ticket
            </h3>
            <p class="text-[10px] font-bold text-muted-foreground uppercase tracking-widest mt-0.5">
              Industrial Equipment Failure & Incident Report
            </p>
          </div>
        </div>

        <div class="flex items-center gap-2">
          <Button
            type="button"
            variant="outline"
            size="sm"
            @click="showTemplateSelector = !showTemplateSelector"
            class="border-indigo-500/30 bg-indigo-500/10 text-indigo-600 dark:text-indigo-300 hover:bg-indigo-500/20 rounded-xl text-xs font-bold gap-1.5"
          >
            <Sparkles class="h-3.5 w-3.5" />
            <span>Use Template</span>
            <ChevronDown v-if="!showTemplateSelector" class="h-3 w-3" />
            <ChevronUp v-else class="h-3 w-3" />
          </Button>

          <Button variant="ghost" size="icon" @click="handleClose" class="text-muted-foreground hover:text-foreground rounded-xl">
            <X class="h-5 w-5" />
          </Button>
        </div>
      </div>

      <!-- Template Selector Drawer (Collapsible) -->
      <div v-if="showTemplateSelector" class="p-4 bg-indigo-500/10 border-b border-indigo-500/20 space-y-3">
        <div class="flex items-center justify-between">
          <span class="text-xs font-black uppercase tracking-wider text-indigo-700 dark:text-indigo-300 flex items-center gap-1.5">
            <Sparkles class="w-3.5 h-3.5" />
            Standard Error Catalog (4-Level Hierarchy)
          </span>
          <span class="text-[10px] text-muted-foreground">Auto-populates description, code & tags</span>
        </div>

        <div class="grid grid-cols-1 md:grid-cols-3 gap-2">
          <div>
            <label class="block text-[9px] font-bold text-muted-foreground uppercase mb-1">1. Category</label>
            <select
              v-model="selectedCategory"
              class="w-full h-8 rounded-lg bg-background border border-border text-xs text-foreground px-2"
            >
              <option v-for="c in CATEGORIES" :key="c" :value="c">{{ c }}</option>
            </select>
          </div>

          <div>
            <label class="block text-[9px] font-bold text-muted-foreground uppercase mb-1">2. Error Group</label>
            <select
              v-model="selectedGroup"
              class="w-full h-8 rounded-lg bg-background border border-border text-xs text-foreground px-2"
            >
              <option v-for="g in availableGroups" :key="g" :value="g">{{ g }}</option>
            </select>
          </div>

          <div>
            <label class="block text-[9px] font-bold text-muted-foreground uppercase mb-1">3. Error Code</label>
            <select
              v-model="selectedTemplateId"
              class="w-full h-8 rounded-lg bg-background border border-border text-xs text-foreground px-2"
            >
              <option v-for="t in availableTemplates" :key="t.id" :value="t.id">
                [{{ t.errorCode }}] {{ t.shortDescription }}
              </option>
            </select>
          </div>
        </div>

        <div class="flex justify-end gap-2 pt-1">
          <Button
            size="sm"
            class="bg-indigo-600 hover:bg-indigo-500 text-white text-xs font-bold px-4 h-7"
            @click="applySelectedTemplate"
          >
            Apply Template
          </Button>
        </div>
      </div>

      <!-- QR Scanner Overlay Modal -->
      <div v-if="showScanner" class="p-4 bg-muted/30 border-b border-border">
        <QrScanner @scanned="onQrScanned" @close="showScanner = false" />
      </div>

      <!-- Form Body -->
      <div class="p-6 space-y-4 max-h-[70vh] overflow-y-auto">
        <!-- Error Alert -->
        <div v-if="errorMessage" class="p-3 bg-rose-500/10 border border-rose-500/30 rounded-xl flex items-center gap-3 text-rose-700 dark:text-rose-400 text-xs">
          <AlertTriangle class="h-4 w-4 shrink-0" />
          <span>{{ errorMessage }}</span>
        </div>

        <!-- Equipment ID / QR Scanner Trigger -->
        <div>
          <label class="block text-[10px] font-black uppercase tracking-widest text-muted-foreground mb-1.5">
            Equipment / Station Target
          </label>
          <div class="flex gap-2">
            <MachineSearchCombobox
              v-model="form.stationId"
              v-model:station-name="form.stationName"
              placeholder="Type machine ID or search from found machines..."
              class="flex-1"
              @select="onMachineSelected"
            />
            <Button
              type="button"
              variant="outline"
              @click="showScanner = !showScanner"
              class="border-indigo-500/30 bg-indigo-500/10 text-indigo-600 dark:text-indigo-300 hover:bg-indigo-500/20 rounded-xl text-xs font-black uppercase tracking-wider flex items-center gap-2 shrink-0 h-9"
            >
              <Camera class="h-4 w-4" />
              <span>Scan QR</span>
            </Button>
          </div>
          <div v-if="form.stationName && form.stationName !== form.stationId" class="mt-1.5 text-[11px] text-muted-foreground flex items-center gap-1.5">
            <span class="text-indigo-600 dark:text-indigo-400 font-bold">Target:</span>
            <span class="text-foreground">{{ form.stationName }}</span>
            <span v-if="form.machineType" class="text-muted-foreground font-mono">({{ form.machineType }})</span>
          </div>
        </div>

        <!-- Ticket Title -->
        <div>
          <label class="block text-[10px] font-black uppercase tracking-widest text-muted-foreground mb-1.5">
            Incident Title
          </label>
          <Input
            v-model="form.title"
            placeholder="e.g. Spindle Overheating & Abnormal Noise"
            class="bg-background border-border rounded-xl text-xs text-foreground placeholder:text-muted-foreground"
          />
        </div>

        <!-- Workpiece SFC Tracking Serial (Optional) -->
        <div>
          <label class="block text-[10px] font-black uppercase tracking-widest text-muted-foreground mb-1.5 flex items-center gap-1">
            <Layers class="w-3 h-3 text-cyan-600 dark:text-cyan-400" />
            <span>Workpiece SFC Serial Number (Shop Floor Control)</span>
          </label>
          <Input
            v-model="form.sfc"
            placeholder="e.g. SFC-BAT-20260904-0042 (Serial in work at time of defect)"
            class="bg-background border-border rounded-xl text-xs font-mono text-cyan-700 dark:text-cyan-300 placeholder:text-muted-foreground"
          />
        </div>

        <!-- Priority Level -->
        <div>
          <label class="block text-[10px] font-black uppercase tracking-widest text-muted-foreground mb-1.5">
            Priority Level
          </label>
          <div class="grid grid-cols-4 gap-2">
            <button
              v-for="pr in [
                { id: 'Low', label: 'Low', class: 'border-border bg-muted text-muted-foreground' },
                { id: 'Medium', label: 'Medium', class: 'border-blue-500/30 bg-blue-500/10 text-blue-700 dark:text-blue-400' },
                { id: 'High', label: 'High', class: 'border-amber-500/30 bg-amber-500/10 text-amber-800 dark:text-amber-400' },
                { id: 'Critical', label: 'Critical', class: 'border-rose-500/30 bg-rose-500/10 text-rose-700 dark:text-rose-400 font-black' }
              ]"
              :key="pr.id"
              type="button"
              @click="form.priority = pr.id as any"
              :class="[
                'p-2.5 rounded-xl border text-xs uppercase font-bold text-center transition-all',
                form.priority === pr.id ? 'ring-2 ring-indigo-500 shadow-lg scale-105' : 'opacity-70 hover:opacity-100',
                pr.class
              ]"
            >
              {{ pr.label }}
            </button>
          </div>
        </div>

        <!-- Line Stoppage & Attribution -->
        <div class="p-3 bg-muted/20 border border-border rounded-2xl space-y-3">
          <div class="flex items-center justify-between">
            <label class="flex items-center gap-2 cursor-pointer text-xs font-bold text-foreground">
              <input type="checkbox" v-model="form.isLineStop" class="rounded text-rose-600 size-4" />
              <span class="flex items-center gap-1 text-rose-600 dark:text-rose-400">
                <Flame class="size-3.5" />
                Line Stop (Active Plant Downtime)
              </span>
            </label>
            <div v-if="form.isLineStop" class="flex items-center gap-1.5">
              <span class="text-[10px] text-muted-foreground uppercase font-bold">Est. Stoppage:</span>
              <Input
                v-model.number="form.lineStopDurationMinutes"
                type="number"
                min="0"
                class="w-20 h-7 text-xs bg-background"
                placeholder="Mins"
              />
              <span class="text-[10px] text-muted-foreground">min</span>
            </div>
          </div>

          <div class="grid grid-cols-1 sm:grid-cols-3 gap-2.5 text-xs">
            <div>
              <label class="block text-[10px] font-bold uppercase tracking-wider text-muted-foreground mb-1">
                Responsible Dept
              </label>
              <select
                v-model="form.responsibleDepartment"
                class="w-full px-2 py-1.5 bg-background border border-border rounded-xl text-xs text-foreground focus:outline-hidden"
              >
                <option value="">(Unassigned)</option>
                <option value="Assy">Assy</option>
                <option value="SMT">SMT</option>
                <option value="Test">Test</option>
                <option value="IT">IT</option>
                <option value="MES">MES</option>
                <option value="SAP">SAP</option>
                <option value="ProcessEngineering">ProcessEngineering</option>
                <option value="ProductOwner">ProductOwner</option>
                <option value="Robotics">Robotics</option>
                <option value="Vision">Vision</option>
              </select>
            </div>

            <div>
              <label class="block text-[10px] font-bold uppercase tracking-wider text-muted-foreground mb-1">
                Issue Type
              </label>
              <select
                v-model="form.issueType"
                class="w-full px-2 py-1.5 bg-background border border-border rounded-xl text-xs text-foreground focus:outline-hidden"
              >
                <option value="Transient">Transient</option>
                <option value="Maintenance">Maintenance</option>
                <option value="Improvement">Improvement</option>
                <option value="Other">Other</option>
              </select>
            </div>

            <div>
              <label class="block text-[10px] font-bold uppercase tracking-wider text-muted-foreground mb-1">
                Originator
              </label>
              <select
                v-model="form.originatorType"
                class="w-full px-2 py-1.5 bg-background border border-border rounded-xl text-xs text-foreground focus:outline-hidden"
              >
                <option value="ManualUser">Manual User</option>
                <option value="MachineAutomatic">Machine Automatic</option>
                <option value="ScheduledMaintenance">Scheduled PM</option>
              </select>
            </div>
          </div>

          <div class="grid grid-cols-2 gap-2 text-xs">
            <div>
              <label class="block text-[10px] font-bold uppercase tracking-wider text-muted-foreground mb-1">
                Operator ID / Badge (optional)
              </label>
              <Input
                v-model="form.externalOperatorId"
                placeholder="e.g. OP-8821"
                class="h-7 text-xs bg-background"
              />
            </div>
            <div>
              <label class="block text-[10px] font-bold uppercase tracking-wider text-muted-foreground mb-1">
                Operator Name (optional)
              </label>
              <Input
                v-model="form.externalOperatorName"
                placeholder="e.g. John Doe"
                class="h-7 text-xs bg-background"
              />
            </div>
          </div>
        </div>

        <!-- Description -->
        <div>
          <label class="block text-[10px] font-black uppercase tracking-widest text-muted-foreground mb-1.5">
            Failure Description & Observed Symptoms
          </label>
          <textarea
            v-model="form.description"
            rows="3"
            placeholder="Describe the defect, error code on PLC/HMI display, temperature reading, sound..."
            class="w-full bg-background border border-border rounded-xl p-3 text-xs text-foreground placeholder:text-muted-foreground focus:outline-none focus:border-indigo-500"
          ></textarea>
        </div>

        <!-- Preferred Technician Suggestion Banner -->
        <div v-if="suggestedTech" class="p-3 rounded-xl bg-muted/30 border border-border flex items-center justify-between">
          <div class="flex items-center gap-2">
            <UserCheck class="w-4 h-4 text-indigo-600 dark:text-indigo-400 shrink-0" />
            <div>
              <span class="text-xs font-bold text-foreground">
                {{ suggestedTech.isAbsent ? (suggestedTech.backupTechnicianName || suggestedTech.technicianName) : suggestedTech.technicianName }}
              </span>
              <span class="text-[10px] text-muted-foreground ml-1.5">({{ suggestedTech.sourceLabel }})</span>
              <div v-if="suggestedTech.isAbsent" class="text-[10px] text-amber-600 dark:text-amber-400">
                Primary tech away ({{ suggestedTech.absenceReason }}). Rerouting to backup.
              </div>
            </div>
          </div>
          <button
            type="button"
            class="px-2.5 py-1 text-[10px] font-bold uppercase tracking-wider rounded bg-indigo-600 hover:bg-indigo-500 text-white transition"
            @click="useSuggestedTechnician"
          >
            Assign
          </button>
        </div>

        <!-- Technician Assignment Input (Combobox with Query & Free-Text) -->
        <div>
          <label class="block text-[10px] font-black uppercase tracking-widest text-muted-foreground mb-1.5 flex items-center justify-between">
            <span>Assign Technician or Engineer (Query or Free-Text)</span>
            <span class="text-[9px] text-muted-foreground lowercase font-normal">optional</span>
          </label>
          <SearchableTargetCombobox
            v-model="form.assignedTechnicianName"
            placeholder="Search candidate technician / engineer or type free-text..."
            category-label="Floor Technicians & Engineers"
            icon-type="user"
            :query-fn="queryCandidateTechnicians"
          />
        </div>

        <!-- Image Attachments Uploader -->
        <div>
          <label class="block text-[10px] font-black uppercase tracking-widest text-muted-foreground mb-1.5 flex items-center gap-1.5">
            <Paperclip class="w-3 h-3 text-muted-foreground" />
            <span>Incident Photos & Defect Frames</span>
          </label>
          <ImageAttachmentUploader
            v-model="attachments"
            label="Upload machine / defect images"
            :max-files="5"
          />
        </div>
      </div>

      <!-- Footer -->
      <div class="p-6 border-t border-border bg-muted/40 flex items-center justify-end gap-3">
        <Button variant="ghost" @click="handleClose" class="text-xs font-black uppercase text-muted-foreground hover:text-foreground rounded-xl">
          Cancel
        </Button>
        <Button
          @click="handleSubmit"
          :disabled="isSubmitting"
          class="bg-primary hover:bg-primary/90 text-primary-foreground rounded-xl text-xs font-black uppercase tracking-widest px-6"
        >
          <span v-if="!isSubmitting">Submit Ticket</span>
          <span v-else>Submitting...</span>
        </Button>
      </div>

    </div>
  </div>
</template>
