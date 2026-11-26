<script setup lang="ts">
import { formatTime } from '~/utils/dateFormat'
import { NativeSelect } from '~/components/ui/native-select'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { describeAgentConfigError } from '~/utils/agentCommandErrors'
import { FLEET_POLICY_AGENT_SETTINGS, agentNumberSettingProblem, fleetPolicyAgentConfig } from '~/utils/agentConfigUpdatePolicy'
import { ref, computed, onMounted, watch } from 'vue'
import {
  SlidersHorizontal,
  Send,
  ShieldCheck,
  RefreshCw,
  CheckCircle2,
  Clock,
  Server,
  Search,
  X,
  Plus,
  Trash2,
  Edit2,
  ArrowUp,
  ArrowDown,
  ChevronLeft,
  ChevronRight,
  ChevronsLeft,
  ChevronsRight,
  Undo2,
  GripVertical
} from 'lucide-vue-next'
import { reorderAndPrioritize, setDragImageAtClickPoint } from '~/utils/reorderList'
import { Button } from '@/components/ui/button'
import RbacButton from '~/components/common/RbacButton.vue'
import { Card, CardHeader, CardTitle, CardDescription, CardContent } from '@/components/ui/card'
import { Badge } from '@/components/ui/badge'
import { toast } from 'vue-sonner'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableHeader, TableBody, TableRow, TableHead, TableCell } from '@/components/ui/table'
import { useControllers } from '~/composables/useControllers'
import { useTelemetryTemplates } from '~/composables/useTelemetryTemplates'
import { useAuthSession } from '~/composables/useAuthSession'
import type { FleetAgentPolicy, OuTagRecipeRule } from '~/types/telemetry'
import {
  evaluateFleetAssignments,
  filterAndPaginateControllers,
  type HostAssignmentEvaluation,
  type PaginationResult
} from '~/utils/ouTagRuleEngine'
import { fetchErrorMessage, isAccessRefused } from '~/utils/fetchError'
import PageState from '~/components/common/PageState.vue'
import ReadOnlyNotice from '~/components/common/ReadOnlyNotice.vue'
import { RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'

definePageMeta({
  layout: 'shadcn-dashboard'
})

const { controllers, fetchControllers } = useControllers()
const { allTemplates, fetchTemplates } = useTelemetryTemplates()
// Only system administrators may change an agent's trust and transport anchors remotely (backend
// AgentConfigUpdatePolicy): the policy's security settings are theirs to see and to push.
const { canAdministerSystem, canManageEndpoints } = useAuthSession()
const isSavingPolicy = ref(false)
const saveSuccess = ref(false)
const dispatchingHostId = ref<string | null>(null)
const dispatchSuccessMessage = ref<string | null>(null)
const dispatchFailureMessage = ref<string | null>(null)
const isPushingBulk = ref(false)
const bulkProgress = ref<{ current: number; total: number }>({ current: 0, total: 0 })

// Default Pre-loaded Industrial Rules
const defaultIndustrialRules: OuTagRecipeRule[] = [
  {
    id: 'rule-beckhoff-motion',
    name: 'Beckhoff IPC & Motion Controllers',
    description: 'High-frequency ADS and EtherCAT telemetry for Beckhoff automation PCs',
    priority: 1,
    enabled: true,
    targetTemplateId: 'high-freq-motion',
    ouPatterns: [],
    ouMatchMode: 'ANY',
    tags: ['Beckhoff', 'IPC', 'Controller'],
    tagMatchMode: 'ALL'
  },
  {
    id: 'rule-vision-inspection',
    name: 'Vision & Quality Inspection Cells',
    description: 'High-throughput optical inspection and defect capture',
    priority: 2,
    enabled: true,
    targetTemplateId: 'vision-inspection',
    ouPatterns: [],
    ouMatchMode: 'ANY',
    tags: ['Vision', 'Cognex', 'Inspector', 'Camera'],
    tagMatchMode: 'ANY'
  },
  {
    id: 'rule-scada-gateway',
    name: 'SCADA & Fieldbus Gateways',
    description: 'Edge polling for industrial fieldbus couplers and OPC UA / Modbus gateways',
    priority: 3,
    enabled: true,
    targetTemplateId: 'scada-gateway',
    ouPatterns: [],
    ouMatchMode: 'ANY',
    tags: ['SCADA', 'OPC', 'Modbus', 'Gateway'],
    tagMatchMode: 'ANY'
  },
  {
    id: 'rule-line-a',
    name: 'Line-A Assembly Cells',
    description: 'Standard baseline recipe for workstations located in Line-A OU',
    priority: 4,
    enabled: true,
    targetTemplateId: 'standard-factory-baseline',
    ouPatterns: ['*LINE-A*', '*Line-A*'],
    ouMatchMode: 'ANY',
    tags: [],
    tagMatchMode: 'ALL'
  }
]

// Master fleet policy
const fleetPolicy = ref<FleetAgentPolicy>({
  configSchemaVersion: '1.0.0',
  // No invented URL: pushed only when an administrator enters one.
  backendUrl: '',
  authType: 'NoAuth',
  enforceHardwareBinding: true,
  spoolEncryptionMode: 'AES_256_GCM',
  telemetryPayloadEncryption: false,
  allowRemoteExecution: true,
  allowUnsignedCommands: false,
  maxSpoolDiskMb: 500,
  heartbeatIntervalSeconds: 10,
  assignedTemplateId: 'standard-factory-baseline',
  ouTagRules: [...defaultIndustrialRules]
})

// Manual Host Specific Overrides (Host ID -> Template Recipe ID)
const manualOverrides = ref<Record<string, string>>({})
const dispatchedLogs = ref<Array<{ id: string; hostname: string; time: string; status: string; settings: string }>>([])

// Push Config sends AgentConfig keys only: the operational settings to everyone, the trust and transport
// anchors only when a system administrator ticks them in (anyone else would get 403 for every agent).
const pushAnchors = ref(false)
const policyAgentConfig = computed(() => fleetPolicyAgentConfig(fleetPolicy.value, canAdministerSystem.value && pushAnchors.value))
const fleetSettingProblems = computed<Record<string, string | null>>(() => Object.fromEntries(FLEET_POLICY_AGENT_SETTINGS.map(({ field, setting }) =>
  [field, agentNumberSettingProblem(setting, fleetPolicy.value[field])])))

// Search & Filter State
const searchQuery = ref('')
const filterMode = ref<'all' | 'rule' | 'manual' | 'default'>('all')

// Configurable Pagination State
const currentPage = ref(1)
const selectedPageSizeOption = ref<'5' | '10' | '100' | '1000' | 'custom'>('10')
const customPageSizeInput = ref(25)
const effectivePageSize = computed(() => {
  if (selectedPageSizeOption.value === 'custom') {
    return Math.max(1, Math.min(10000, Number(customPageSizeInput.value) || 25))
  }
  return Number(selectedPageSizeOption.value) || 10
})

// Rule Builder / Editor State
const isRuleModalOpen = ref(false)
const editingRuleId = ref<string | null>(null)
const newRuleForm = ref<OuTagRecipeRule>({
  id: '',
  name: '',
  description: '',
  priority: 1,
  enabled: true,
  targetTemplateId: 'standard-factory-baseline',
  ouPatterns: [],
  ouMatchMode: 'ANY',
  tags: [],
  tagMatchMode: 'ALL'
})
const newTagInput = ref('')
const newOuPatternInput = ref('')

// Template Names lookup
const templateNamesById = computed(() => {
  const map: Record<string, string> = {}
  allTemplates.value.forEach((t) => {
    map[t.recipeId] = t.name
  })
  return map
})

// Live Evaluated Assignments across the entire Fleet
const fleetEvaluations = computed<Record<string, HostAssignmentEvaluation>>(() => {
  return evaluateFleetAssignments(
    controllers.value,
    fleetPolicy.value.ouTagRules || [],
    manualOverrides.value,
    fleetPolicy.value.assignedTemplateId || 'standard-factory-baseline'
  )
})

// 3-State Column Sorting State: asc -> desc -> null
const sortKey = ref<string | null>(null)
const sortOrder = ref<'asc' | 'desc' | null>(null)

function handleSort(key: string, direction: 'asc' | 'desc' | null) {
  sortKey.value = direction ? key : null
  sortOrder.value = direction
}

// Filter and Paginate Result
const paginationResult = computed<PaginationResult<any>>(() => {
  return filterAndPaginateControllers(
    controllers.value,
    fleetEvaluations.value,
    templateNamesById.value,
    searchQuery.value,
    filterMode.value,
    currentPage.value,
    effectivePageSize.value,
    sortKey.value,
    sortOrder.value
  )
})

// Filtered All Controllers (for bulk push across all matching pages)
const filteredAllControllers = computed(() => {
  const normalizedQuery = searchQuery.value.trim().toLowerCase()
  return controllers.value.filter((ctrl) => {
    const evalData = fleetEvaluations.value[ctrl.id]
    if (!evalData) return false
    if (filterMode.value !== 'all' && evalData.assignmentMode !== filterMode.value) return false
    if (!normalizedQuery) return true

    const host = ctrl.hostname || ''
    const ip = ctrl.ipAddress || ''
    const mac = ctrl.macAddress || ''
    const ou = evalData.adOuPath || ''
    const ruleName = evalData.matchedRule?.name || ''
    const templateName = templateNamesById.value[evalData.recipeId] || ''
    const tagsJoined = (evalData.detectedTags || []).join(' ')
    const tokensJoined = Array.from(evalData.hostDna?.tokens || []).join(' ')

    const searchableText = `${host} ${ip} ${mac} ${ou} ${ruleName} ${templateName} ${tagsJoined} ${tokensJoined}`.toLowerCase()
    return searchableText.includes(normalizedQuery)
  })
})

// Counts for filter chips
const countsByMode = computed(() => {
  let ruleCount = 0
  let manualCount = 0
  let defaultCount = 0
  Object.values(fleetEvaluations.value).forEach((ev) => {
    if (ev.assignmentMode === 'rule') ruleCount++
    else if (ev.assignmentMode === 'manual') manualCount++
    else defaultCount++
  })
  return {
    all: controllers.value.length,
    rule: ruleCount,
    manual: manualCount,
    default: defaultCount
  }
})

// Reset page to 1 when search or page size changes
watch([searchQuery, filterMode, effectivePageSize], () => {
  currentPage.value = 1
})

// The rule, policy and deployment sections show skeleton cards in the server render and until the
// first load settles: they start from built-in defaults the stored policy replaces.
const { showSkeleton, track: trackInitialLoad } = useInitialLoad()

onMounted(() => trackInitialLoad(loadConfiguration()))

/** Set when the stored policy could not be loaded; saving is then refused. */
const policyLoadError = ref('')
/** The backend refused the policy (SystemAdministration): the page shows the access-denied state, not the defaults. */
const policyAccessDenied = ref(false)

async function loadConfiguration() {
  await Promise.all([fetchControllers(), fetchTemplates()])

  // Load saved fleet policy and rules from BFF
  try {
    const saved = await $fetch<any>('/api/telemetry/config')
    if (saved && typeof saved === 'object') {
      fleetPolicy.value = {
        ...fleetPolicy.value,
        ...saved,
        ouTagRules: saved.ouTagRules && saved.ouTagRules.length > 0
          ? saved.ouTagRules
          : [...defaultIndustrialRules]
      }
    }
    policyLoadError.value = ''
    policyAccessDenied.value = false
  } catch (caught) {
    // Not loaded (refused, unavailable): the defaults on screen are not the stored policy, so they are not saved over it.
    // A refusal replaces the page with the access-denied state; any other failure shows inline above the rules.
    policyAccessDenied.value = isAccessRefused(caught)
    policyLoadError.value = fetchErrorMessage(caught, 'The fleet telemetry policy could not be loaded.')
  }
}

async function saveFleetPolicy() {
  if (policyLoadError.value) {
    toast.error(`${policyLoadError.value} Reload the page before saving.`)
    return
  }
  isSavingPolicy.value = true
  saveSuccess.value = false
  try {
    await $fetch('/api/telemetry/config', {
      method: 'PUT',
      body: fleetPolicy.value
    })
    saveSuccess.value = true
    setTimeout(() => { saveSuccess.value = false }, 3000)
    toast.success('Telemetry policy saved successfully')
  } catch (caught) {
    toast.error(fetchErrorMessage(caught, 'Failed to save policy'))
  } finally {
    isSavingPolicy.value = false
  }
}

function handleHostRecipeChange(controllerId: string, newRecipeId: string) {
  manualOverrides.value[controllerId] = newRecipeId
}

function revertToRule(controllerId: string) {
  delete manualOverrides.value[controllerId]
}

// Rule Management Functions
function openAddRuleModal() {
  editingRuleId.value = null
  newRuleForm.value = {
    id: `rule-${Date.now()}`,
    name: '',
    description: '',
    priority: (fleetPolicy.value.ouTagRules?.length || 0) + 1,
    enabled: true,
    targetTemplateId: allTemplates.value[0]?.recipeId || 'standard-factory-baseline',
    ouPatterns: [],
    ouMatchMode: 'ANY',
    tags: [],
    tagMatchMode: 'ALL'
  }
  newTagInput.value = ''
  newOuPatternInput.value = ''
  isRuleModalOpen.value = true
}

function openEditRuleModal(rule: OuTagRecipeRule) {
  editingRuleId.value = rule.id
  newRuleForm.value = JSON.parse(JSON.stringify(rule))
  newTagInput.value = ''
  newOuPatternInput.value = ''
  isRuleModalOpen.value = true
}

function addTagToForm() {
  const val = newTagInput.value.trim()
  if (val && !newRuleForm.value.tags.includes(val)) {
    newRuleForm.value.tags.push(val)
  }
  newTagInput.value = ''
}

function removeTagFromForm(idx: number) {
  newRuleForm.value.tags.splice(idx, 1)
}

function addOuPatternToForm() {
  const val = newOuPatternInput.value.trim()
  if (val && !newRuleForm.value.ouPatterns.includes(val)) {
    newRuleForm.value.ouPatterns.push(val)
  }
  newOuPatternInput.value = ''
}

function removeOuPatternFromForm(idx: number) {
  newRuleForm.value.ouPatterns.splice(idx, 1)
}

function saveRuleModal() {
  if (!newRuleForm.value.name.trim()) {
    toast.error('Please enter a rule name.')
    return
  }

  if (!fleetPolicy.value.ouTagRules) {
    fleetPolicy.value.ouTagRules = []
  }

  if (editingRuleId.value) {
    const idx = fleetPolicy.value.ouTagRules.findIndex(r => r.id === editingRuleId.value)
    if (idx !== -1) {
      fleetPolicy.value.ouTagRules[idx] = { ...newRuleForm.value }
    }
  } else {
    fleetPolicy.value.ouTagRules.push({ ...newRuleForm.value })
  }

  // Re-sort priority
  fleetPolicy.value.ouTagRules.sort((a, b) => a.priority - b.priority)
  isRuleModalOpen.value = false
  saveFleetPolicy()
}

function deleteRule(ruleId: string) {
  fleetPolicy.value.ouTagRules = (fleetPolicy.value.ouTagRules || []).filter(r => r.id !== ruleId)
  saveFleetPolicy()
  toast.success('Rule deleted successfully')
}

function moveRulePriority(idx: number, direction: 'up' | 'down') {
  const rules = fleetPolicy.value.ouTagRules || []
  const targetIdx = direction === 'up' ? idx - 1 : idx + 1
  if (targetIdx < 0 || targetIdx >= rules.length) return

  fleetPolicy.value.ouTagRules = reorderAndPrioritize(rules, idx, targetIdx)
  saveFleetPolicy()
}

// Drag and Drop State & Handlers for OU/Tag Rule Priority Cards
const draggedRuleIdx = ref<number | null>(null)
const dragOverRuleIdx = ref<number | null>(null)

function onRuleDragStart(event: DragEvent, idx: number) {
  setDragImageAtClickPoint(event)

  if (event.dataTransfer) {
    event.dataTransfer.effectAllowed = 'move'
    event.dataTransfer.setData('text/plain', String(idx))
  }

  // Defer ghost style to next frame so browser captures crisp un-dimmed preview at click point
  if (typeof requestAnimationFrame !== 'undefined') {
    requestAnimationFrame(() => {
      draggedRuleIdx.value = idx
    })
  } else {
    draggedRuleIdx.value = idx
  }
}

function onRuleDragOver(event: DragEvent, idx: number) {
  if (draggedRuleIdx.value === null || draggedRuleIdx.value === idx) return
  if (event.dataTransfer) {
    event.dataTransfer.dropEffect = 'move'
  }
  dragOverRuleIdx.value = idx
}

function onRuleDragEnter(idx: number) {
  if (draggedRuleIdx.value === null || draggedRuleIdx.value === idx) return
  dragOverRuleIdx.value = idx
}

function onRuleDragLeave(idx: number) {
  if (dragOverRuleIdx.value === idx) {
    dragOverRuleIdx.value = null
  }
}

function onRuleDrop(event: DragEvent, targetIdx: number) {
  const fromIdx = draggedRuleIdx.value
  if (fromIdx === null || fromIdx === targetIdx) {
    onRuleDragEnd()
    return
  }

  const currentRules = fleetPolicy.value.ouTagRules || []
  if (fromIdx < 0 || fromIdx >= currentRules.length || targetIdx < 0 || targetIdx >= currentRules.length) {
    onRuleDragEnd()
    return
  }

  fleetPolicy.value.ouTagRules = reorderAndPrioritize(currentRules, fromIdx, targetIdx)
  saveFleetPolicy()
  onRuleDragEnd()
}

function onRuleDragEnd() {
  draggedRuleIdx.value = null
  dragOverRuleIdx.value = null
}

// Dispatch Commands
/**
 * Queues the fleet policy's agent settings (a signed UPDATE_CONFIG) for one client PC. Resolves to null when the
 * command was queued, otherwise to why not. Telemetry recipes are not agent settings and are not sent.
 */
async function dispatchConfigToHost(controller: any, silent: boolean = false): Promise<string | null> {
  const { config, summary, problems } = policyAgentConfig.value
  if (problems.length) {
    const reason = `Fix the fleet policy's agent settings first: ${problems.join('; ')}`
    if (!silent) toast.error(reason)
    return reason
  }
  if (!silent) {
    dispatchingHostId.value = controller.id
    dispatchSuccessMessage.value = null
    dispatchFailureMessage.value = null
  }

  try {
    const res = await $fetch<{ success?: boolean; error?: string }>('/api/telemetry/dispatch', {
      method: 'POST',
      body: {
        clientPcId: controller.id,
        config
      }
    })
    if (!res?.success) throw new Error(res?.error || 'The backend did not confirm the command.')

    if (!silent) {
      dispatchSuccessMessage.value = `Queued UPDATE_CONFIG for ${controller.hostname}: ${summary}.`
      setTimeout(() => { dispatchSuccessMessage.value = null }, 3500)
    }
    dispatchedLogs.value.unshift({
      id: `log-${Date.now()}-${Math.random()}`,
      hostname: controller.hostname,
      time: formatTime(new Date(), true),
      // Queued is all that is known here: the agent's outcome shows in the client PC's command list.
      status: 'Queued',
      settings: summary
    })
    return null
  } catch (err) {
    const reason = describeAgentConfigError(err, config, 'Error communicating with backend')
    if (!silent) toast.error(reason)
    return reason
  } finally {
    if (!silent) dispatchingHostId.value = null
  }
}

/** Pushes to every given client PC and reports how many were queued and why the others were not. */
async function pushToHosts(nodes: any[], scope: string) {
  if (nodes.length === 0) return
  const { problems } = policyAgentConfig.value
  if (problems.length) {
    toast.error(`Fix the fleet policy's agent settings first: ${problems.join('; ')}`)
    return
  }

  isPushingBulk.value = true
  dispatchSuccessMessage.value = null
  dispatchFailureMessage.value = null
  bulkProgress.value = { current: 0, total: nodes.length }

  let queued = 0
  let firstFailure: string | null = null
  for (const c of nodes) {
    const failure = await dispatchConfigToHost(c, true)
    if (failure) firstFailure ??= `${c.hostname}: ${failure}`
    else queued++
    bulkProgress.value.current++
  }

  isPushingBulk.value = false
  if (queued > 0) {
    dispatchSuccessMessage.value = queued === nodes.length
      ? `Queued UPDATE_CONFIG for all ${nodes.length} ${scope}.`
      : `Queued UPDATE_CONFIG for ${queued} of ${nodes.length} ${scope}.`
    setTimeout(() => { dispatchSuccessMessage.value = null }, 4000)
  }
  if (firstFailure) {
    dispatchFailureMessage.value = `${nodes.length - queued} of ${nodes.length} ${scope} were not queued. First refusal - ${firstFailure}`
  }
}

const pushToFilteredHosts = () => pushToHosts(filteredAllControllers.value, 'filtered controllers')
const pushToAllHosts = () => pushToHosts(controllers.value, 'fleet controllers')
</script>

<template>
  <PageState
    v-if="policyAccessDenied && !canManageEndpoints"
    kind="forbidden"
    entity="page"
    :message="`The fleet telemetry policy is a system setting. ${RBAC_TOOLTIPS.SYSTEM_GOVERNANCE}`"
    back-to="/dashboard/telemetry"
    back-label="Back to telemetry"
    data-testid="telemetry-configure-forbidden"
  />
  <div v-else class="space-y-6">
    <!-- Header Section -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 pb-2 border-b border-border">
      <div class="flex items-center gap-3">
        <SlidersHorizontal class="size-6 shrink-0 text-muted-foreground" />
        <div>
          <h1 class="text-2xl font-bold tracking-tight text-foreground">
            Telemetry configuration
          </h1>
          <p class="text-sm text-muted-foreground mt-0.5">
            OU and tag rules, security settings and per-node configuration.
          </p>
        </div>
      </div>

      <div class="flex items-center gap-3">
        <Button
          v-if="!policyAccessDenied"
          @click="saveFleetPolicy"
          :disabled="isSavingPolicy || !!policyLoadError"
          :title="policyLoadError ? 'The stored policy was not loaded, so it cannot be saved over. Reload the page.' : undefined"
          class="bg-indigo-600 hover:bg-indigo-700 text-white rounded-lg px-3.5 h-8 text-xs font-medium transition-colors"
        >
          <RefreshCw v-if="isSavingPolicy" class="size-3.5 mr-1.5 animate-spin" />
          <ShieldCheck v-else class="size-3.5 mr-1.5" />
          {{ isSavingPolicy ? 'Saving Fleet Policy...' : 'Save Fleet Policy' }}
        </Button>
      </div>
    </div>

    <!-- Alert / Status Notifications -->
    <ReadOnlyNotice
      v-if="policyAccessDenied && !showSkeleton"
      :message="`The OU and tag rules are part of the fleet policy, a system setting. ${RBAC_TOOLTIPS.SYSTEM_GOVERNANCE} Pushing configuration to nodes stays available below.`"
      data-testid="telemetry-policy-read-only"
    />
    <div v-else-if="policyLoadError && !showSkeleton" role="alert" class="p-3.5 rounded-lg bg-destructive/10 border border-destructive/30 text-destructive text-xs font-medium" data-testid="telemetry-policy-load-error">
      {{ policyLoadError }} The OU and tag rules are hidden and saving is off until the stored policy loads: reload the page.
    </div>
    <div v-if="saveSuccess" class="p-3.5 rounded-lg bg-emerald-500/10 border border-emerald-500/20 text-emerald-600 dark:text-emerald-400 text-xs font-medium flex items-center gap-2.5">
      <CheckCircle2 class="size-4 shrink-0" />
      <span>Fleet Master Policy and OU & asset tag rules saved successfully.</span>
    </div>

    <div v-if="dispatchSuccessMessage" class="p-3.5 rounded-lg bg-indigo-500/10 border border-indigo-500/20 text-indigo-600 dark:text-indigo-400 text-xs font-medium flex items-center gap-2.5">
      <CheckCircle2 class="size-4 shrink-0" />
      <span>{{ dispatchSuccessMessage }}</span>
    </div>

    <div v-if="dispatchFailureMessage" class="p-3.5 rounded-lg bg-destructive/10 border border-destructive/30 text-destructive text-xs font-medium flex items-center justify-between gap-2.5" data-testid="fleet-push-failures">
      <span>{{ dispatchFailureMessage }}</span>
      <button type="button" class="p-0.5 rounded text-destructive/80 hover:text-destructive" title="Dismiss" @click="dispatchFailureMessage = null">
        <X class="size-3.5" />
      </button>
    </div>

    <div v-if="isPushingBulk" class="p-3.5 rounded-lg bg-indigo-500/10 border border-indigo-500/20 text-indigo-600 dark:text-indigo-400 text-xs font-medium flex items-center justify-between">
      <div class="flex items-center gap-2.5">
        <RefreshCw class="size-4 animate-spin shrink-0" />
        <span>Deploying configuration across fleet: {{ bulkProgress.current }} / {{ bulkProgress.total }} nodes completed...</span>
      </div>
      <Badge class="bg-indigo-600 text-white font-mono text-xs">
        {{ Math.round((bulkProgress.current / Math.max(1, bulkProgress.total)) * 100) }}%
      </Badge>
    </div>

    <SkeletonCardGrid v-if="showSkeleton" :count="3" grid-class="grid-cols-1 gap-6" card-class="h-80" data-testid="telemetry-configure-skeleton" />
    <template v-else>
      <!-- Section 1: OU & Asset Tag Recipe Rules (only once the stored policy is loaded: never edit built-in defaults over it) -->
      <Card v-if="!policyLoadError" class="bg-card border-border rounded-lg" data-testid="telemetry-rules">
        <CardHeader class="p-5 border-b border-border flex flex-col sm:flex-row sm:items-center justify-between gap-4">
          <div>
            <div class="flex items-center gap-2">
              <CardTitle class="text-base font-semibold text-foreground">
                Active Directory OU & Asset Tag Recipe Rules
              </CardTitle>
            </div>
            <CardDescription class="text-xs text-muted-foreground mt-1">
              Rules evaluate in priority order. When a controller's Active Directory OU and asset tags match (e.g. Beckhoff + IPC + Controller), it automatically receives the designated telemetry recipe.
            </CardDescription>
          </div>
          <div class="flex items-center gap-3">
            <Button size="sm" @click="openAddRuleModal" class="bg-indigo-600 hover:bg-indigo-700 text-white rounded-lg text-xs font-medium px-3 h-8 border-0 transition-colors">
              <Plus class="size-3.5 mr-1.5" />
              Add Rule
            </Button>
          </div>
        </CardHeader>

        <CardContent class="p-5">
          <div v-if="!fleetPolicy.ouTagRules || fleetPolicy.ouTagRules.length === 0" class="text-center py-8 text-muted-foreground text-xs font-medium">
            No OU/Tag rules configured. Nodes will use the default fleet recipe.
          </div>

          <div v-else class="space-y-3">
            <div
              v-for="(rule, idx) in fleetPolicy.ouTagRules"
              :key="rule.id"
              draggable="true"
              @dragstart="onRuleDragStart($event, idx)"
              @dragover.prevent="onRuleDragOver($event, idx)"
              @dragenter.prevent="onRuleDragEnter(idx)"
              @dragleave="onRuleDragLeave(idx)"
              @drop.prevent="onRuleDrop($event, idx)"
              @dragend="onRuleDragEnd"
              class="flex flex-col lg:flex-row lg:items-center justify-between p-4 rounded-lg border transition-colors select-none"
              :class="[
                rule.enabled ? 'bg-card border-border hover:border-border/80' : 'bg-muted/30 border-border/60 opacity-60',
                draggedRuleIdx === idx ? 'opacity-40 border-dashed border-indigo-500/70 scale-[0.99]' : '',
                dragOverRuleIdx === idx && draggedRuleIdx !== idx ? 'border-indigo-500 ring-2 ring-indigo-500/40 bg-indigo-500/10' : ''
              ]"
            >
              <!-- Left Info -->
              <div class="flex items-start gap-3 min-w-0">
                <!-- Drag Grip Handle -->
                <div
                  class="cursor-grab active:cursor-grabbing p-1 text-muted-foreground hover:text-foreground rounded-md hover:bg-muted transition-colors flex items-center justify-center mt-0.5 shrink-0"
                  title="Drag and drop to reorder evaluation priority"
                >
                  <GripVertical class="size-4" />
                </div>

                <!-- Priority Badge -->
                <div class="flex flex-col items-center gap-1 mt-0.5 shrink-0">
                  <Badge variant="outline" class="bg-indigo-500/10 text-indigo-700 dark:text-indigo-400 border-indigo-500/30 text-xs font-mono font-medium px-2 py-0.5 rounded-md">
                    #{{ rule.priority }}
                  </Badge>
                  <div class="flex items-center gap-0.5">
                    <button
                      @click.stop="moveRulePriority(idx, 'up')"
                      @mousedown.stop
                      :disabled="idx === 0"
                      class="p-1 rounded-md hover:bg-muted text-muted-foreground hover:text-foreground disabled:opacity-30"
                      title="Increase Priority"
                    >
                      <ArrowUp class="size-3" />
                    </button>
                    <button
                      @click.stop="moveRulePriority(idx, 'down')"
                      @mousedown.stop
                      :disabled="idx === (fleetPolicy.ouTagRules?.length || 0) - 1"
                      class="p-1 rounded-md hover:bg-muted text-muted-foreground hover:text-foreground disabled:opacity-30"
                      title="Decrease Priority"
                    >
                      <ArrowDown class="size-3" />
                    </button>
                  </div>
                </div>

                <!-- Rule Details (may shrink: names, patterns and tags wrap instead of widening the page) -->
                <div class="space-y-1.5 min-w-0 flex-1">
                  <div class="flex flex-wrap items-center gap-x-2.5 gap-y-1">
                    <span class="text-sm font-semibold text-foreground">{{ rule.name }}</span>
                    <Badge class="bg-indigo-500/10 text-indigo-700 dark:text-indigo-300 border border-indigo-500/30 text-xs font-medium px-2 py-0.5 rounded-md max-w-full whitespace-normal break-words">
                      → {{ templateNamesById[rule.targetTemplateId] || rule.targetTemplateId }}
                    </Badge>
                    <span v-if="!rule.enabled" class="text-xs text-amber-600 dark:text-amber-500 font-medium">
                      (Disabled)
                    </span>
                  </div>

                  <p v-if="rule.description" class="text-xs text-muted-foreground">
                    {{ rule.description }}
                  </p>

                  <!-- Criteria Chips -->
                  <div class="flex flex-wrap items-center gap-2 pt-1">
                    <!-- OU Pattern -->
                    <div v-if="rule.ouPatterns && rule.ouPatterns.length > 0" class="flex flex-wrap items-center gap-1.5 text-xs min-w-0">
                      <span class="text-xs text-muted-foreground font-medium">OU ({{ rule.ouMatchMode }}):</span>
                      <Badge v-for="ou in rule.ouPatterns" :key="ou" variant="outline" class="bg-muted border-border text-foreground text-xs font-mono px-2 py-0.5 rounded-md max-w-full whitespace-normal break-all">
                        {{ ou }}
                      </Badge>
                    </div>
                    <div v-else class="text-xs text-muted-foreground/80">
                      <span class="text-muted-foreground font-medium">OU:</span> All OUs
                    </div>

                    <!-- Tag Criteria -->
                    <div v-if="rule.tags && rule.tags.length > 0" class="flex flex-wrap items-center gap-1.5 text-xs min-w-0">
                      <span class="text-xs text-muted-foreground font-medium">Tags ({{ rule.tagMatchMode }}):</span>
                      <Badge v-for="tag in rule.tags" :key="tag" class="bg-emerald-500/10 text-emerald-700 dark:text-emerald-400 border border-emerald-500/20 text-xs font-medium px-2 py-0.5 rounded-md">
                        {{ tag }}
                      </Badge>
                    </div>
                  </div>
                </div>
              </div>

              <!-- Right Actions -->
              <div class="flex items-center gap-2 mt-4 lg:mt-0 pt-3 lg:pt-0 border-t lg:border-t-0 border-border" @mousedown.stop>
                <input
                  type="checkbox"
                  v-model="rule.enabled"
                  @change="saveFleetPolicy"
                  @click.stop
                  @mousedown.stop
                  class="size-4 rounded border-border text-indigo-600 focus:ring-indigo-500 mr-2"
                  title="Enable / Disable Rule"
                  :aria-label="`Rule ${rule.name} enabled`"
                />
                <Button variant="ghost" size="sm" @click.stop="openEditRuleModal(rule)" @mousedown.stop class="text-muted-foreground hover:text-foreground hover:bg-muted text-xs rounded-lg h-8">
                  <Edit2 class="size-3.5 mr-1" />
                  Edit
                </Button>
                <Button variant="ghost" size="sm" @click.stop="deleteRule(rule.id)" @mousedown.stop class="text-rose-600 dark:text-rose-400 hover:text-rose-700 dark:hover:text-rose-300 hover:bg-rose-500/10 text-xs rounded-lg h-8">
                  <Trash2 class="size-3.5 mr-1" />
                  Delete
                </Button>
              </div>
            </div>
          </div>
        </CardContent>
      </Card>

      <!-- Section 2: Fleet Agent Master Policy -->
      <Card class="bg-card border-border rounded-lg">
        <CardHeader class="p-5 border-b border-border">
          <CardTitle class="text-base font-semibold text-foreground">
            Fleet Agent Master Policy & Security Controls
          </CardTitle>
          <CardDescription class="text-xs text-muted-foreground mt-1">
            Global operational baselines and cryptographic tamper protection applied to all nodes
          </CardDescription>
        </CardHeader>
        <CardContent class="p-5 space-y-6">
          <div class="grid grid-cols-1 md:grid-cols-3 gap-5">
            <!-- Operational agent settings: every endpoint manager pushes these -->
            <div v-for="{ field, setting } in FLEET_POLICY_AGENT_SETTINGS" :key="field" class="space-y-1.5">
              <Label :for="`fleet-setting-input-${field}`" class="text-xs font-medium text-muted-foreground">{{ setting.label }}</Label>
              <Input
                :id="`fleet-setting-input-${field}`"
                v-model.number="fleetPolicy[field]"
                type="number"
                step="1"
                :min="setting.min"
                :max="setting.max"
                :aria-invalid="fleetSettingProblems[field] ? 'true' : undefined"
                :data-testid="`fleet-setting-${field}`"
                class="bg-background border-border text-foreground font-mono text-xs h-9 rounded-lg"
              />
              <p v-if="fleetSettingProblems[field]" class="text-2xs text-destructive" :data-testid="`fleet-setting-problem-${field}`">{{ fleetSettingProblems[field] }}</p>
              <p v-else class="text-2xs text-muted-foreground">{{ setting.description }}</p>
            </div>

            <!-- Default Template -->
            <div class="space-y-1.5">
              <Label class="text-xs font-medium text-muted-foreground">Default Fleet Recipe (Fallback)</Label>
              <SearchableSelect
                v-model="fleetPolicy.assignedTemplateId"
                aria-label="Default Fleet Recipe (Fallback)"
                :options="allTemplates.map(t => ({ id: t.recipeId, label: t.name }))"
              />
            </div>
          </div>

          <!-- Trust and transport anchors: system administrators only (backend AgentConfigUpdatePolicy) -->
          <div v-if="canAdministerSystem" class="space-y-4 pt-4 border-t border-border" data-testid="fleet-security-settings">
            <div class="grid grid-cols-1 md:grid-cols-3 gap-5">
              <!-- Backend URL -->
              <div class="space-y-1.5">
                <Label class="text-xs font-medium text-muted-foreground">Master Ingestion URL</Label>
                <Input aria-label="Master Ingestion URL" v-model="fleetPolicy.backendUrl" placeholder="Not pushed when empty" class="bg-background border-border text-foreground font-mono text-xs h-9 rounded-lg" />
              </div>

              <!-- Encryption Mode -->
              <div class="space-y-1.5">
                <Label class="text-xs font-medium text-muted-foreground">Spool Disk Encryption</Label>
                <NativeSelect
                  v-model="fleetPolicy.spoolEncryptionMode"
                  aria-label="Spool Disk Encryption"
                  size="md"
                  block
                >
                  <option value="AES_256_GCM">AES-256-GCM (Hardware Bound)</option>
                  <option value="DPAPI">Windows DPAPI</option>
                  <option value="Plaintext">Plaintext (Development only)</option>
                </NativeSelect>
              </div>
            </div>

            <!-- Master Security Switches -->
            <div class="grid grid-cols-1 md:grid-cols-2 gap-4">
              <div class="flex items-center justify-between p-3.5 rounded-lg bg-muted/30 border border-border">
                <div>
                  <div class="text-xs font-semibold text-foreground">Hardware-Bound Cryptographic Sealing</div>
                  <div class="text-xs text-muted-foreground mt-0.5">Binds secrets and agent tokens to CPU/Machine-ID and TPM</div>
                </div>
                <input type="checkbox" v-model="fleetPolicy.enforceHardwareBinding" aria-label="Hardware-Bound Cryptographic Sealing" class="size-4 rounded border-border text-indigo-600 focus:ring-indigo-500" />
              </div>

              <div class="flex items-center justify-between p-3.5 rounded-lg bg-muted/30 border border-border">
                <div>
                  <div class="text-xs font-semibold text-foreground">Allow Remote Diagnostic & File Checks</div>
                  <div class="text-xs text-muted-foreground mt-0.5">Master kill-switch for remote commands (locked to Admin)</div>
                </div>
                <input type="checkbox" v-model="fleetPolicy.allowRemoteExecution" aria-label="Allow Remote Diagnostic & File Checks" class="size-4 rounded border-border text-indigo-600 focus:ring-indigo-500" />
              </div>
            </div>

            <label class="flex items-start gap-2.5 p-3.5 rounded-lg border border-amber-500/30 bg-amber-500/5 text-xs text-foreground">
              <input v-model="pushAnchors" type="checkbox" class="size-4 mt-0.5 rounded border-border text-indigo-600 focus:ring-indigo-500" data-testid="fleet-push-anchors" />
              <span>
                <span class="font-semibold">Push these security and transport settings with Push Config</span>
                <span class="block text-muted-foreground mt-0.5">They replace each agent's own values (system administrators only). Without the tick, Push Config sends the operational settings above only.</span>
              </span>
            </label>
          </div>
          <p v-else class="pt-4 border-t border-border text-xs text-muted-foreground" data-testid="fleet-security-settings-admin-only">
            The security and transport settings (ingestion URL, spool encryption, PII scrubbing, hardware binding, remote execution) are changed on agents by system administrators only. Push Config sends the operational settings above.
          </p>
        </CardContent>
      </Card>

      <!-- Section 3: Fleet Node Deployment & Assignment Matrix -->
      <Card class="bg-card border-border rounded-lg">
        <CardHeader class="p-5 border-b border-border flex flex-col gap-4">
          <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4">
            <div>
              <CardTitle class="text-base font-semibold text-foreground flex items-center gap-2">
                <Server class="size-4 text-indigo-600 dark:text-indigo-400" />
                Fleet Node Deployment & Assignment Matrix
              </CardTitle>
              <CardDescription class="text-xs text-muted-foreground mt-1">
                Real-time rule evaluation, Active Directory OU & asset tag badges, and high-scale paginated dispatch
              </CardDescription>
              <p class="text-2xs text-muted-foreground mt-1" data-testid="fleet-push-summary">
                Push Config queues a signed UPDATE_CONFIG with the fleet policy's agent settings<template v-if="policyAgentConfig.summary"> ({{ policyAgentConfig.summary }})</template>. Telemetry recipes are not agent settings and are not sent.
              </p>
            </div>
            <div class="flex flex-wrap items-center gap-2.5">
              <Button variant="outline" size="sm" @click="fetchControllers(false)" class="border-border bg-card hover:bg-muted text-foreground text-xs font-medium rounded-lg h-8">
                <RefreshCw class="size-3.5 mr-1" />
                Refresh Nodes
              </Button>
              <RbacButton
                capability="canManageEndpoints"
                size="sm"
                @click="pushToFilteredHosts"
                :disabled="filteredAllControllers.length === 0 || isPushingBulk"
                class="bg-indigo-600 hover:bg-indigo-700 text-white rounded-lg text-xs font-medium px-3 h-8 border-0 transition-colors"
              >
                <Send class="size-3.5 mr-1.5" />
                Push to Filtered ({{ filteredAllControllers.length }})
              </RbacButton>
              <RbacButton
                capability="canManageEndpoints"
                size="sm"
                @click="pushToAllHosts"
                :disabled="controllers.length === 0 || isPushingBulk"
                class="bg-muted hover:bg-muted/80 text-foreground rounded-lg text-xs font-medium px-3 h-8 border border-border transition-colors"
              >
                Push Entire Fleet ({{ controllers.length }})
              </RbacButton>
            </div>
          </div>

          <!-- Real-Time Search Bar & Filter Mode Bar -->
          <div class="flex flex-col md:flex-row items-center justify-between gap-4 pt-3 border-t border-border">
            <!-- Omni Search Input -->
            <div class="relative w-full md:w-80">
              <Search class="absolute left-3 top-1/2 -translate-y-1/2 size-4 text-muted-foreground" />
              <Input
                v-model="searchQuery"
                placeholder="Search hostname, IP, MAC, OU, or tags..."
                aria-label="Search nodes"
                class="pl-9 pr-8 bg-background border-border text-xs text-foreground h-8 rounded-lg"
              />
              <button
                v-if="searchQuery"
                @click="searchQuery = ''"
                class="absolute right-2.5 top-1/2 -translate-y-1/2 p-0.5 rounded text-muted-foreground hover:text-foreground"
              >
                <X class="size-3.5" />
              </button>
            </div>

            <!-- Filter Category Chips -->
            <div class="flex items-center gap-1.5 w-full md:w-auto overflow-x-auto pb-1 md:pb-0">
              <button
                @click="filterMode = 'all'"
                class="px-2.5 py-1 rounded-lg text-xs font-medium transition-colors"
                :class="filterMode === 'all' ? 'bg-indigo-600 text-white' : 'bg-card text-muted-foreground hover:text-foreground border border-border'"
              >
                All ({{ countsByMode.all }})
              </button>
              <button
                @click="filterMode = 'rule'"
                class="px-2.5 py-1 rounded-lg text-xs font-medium transition-colors flex items-center gap-1"
                :class="filterMode === 'rule' ? 'bg-indigo-600 text-white' : 'bg-card text-muted-foreground hover:text-foreground border border-border'"
              >
                Rule Matched ({{ countsByMode.rule }})
              </button>
              <button
                @click="filterMode = 'manual'"
                class="px-2.5 py-1 rounded-lg text-xs font-medium transition-colors"
                :class="filterMode === 'manual' ? 'bg-indigo-600 text-white' : 'bg-card text-muted-foreground hover:text-foreground border border-border'"
              >
                Manual Override ({{ countsByMode.manual }})
              </button>
              <button
                @click="filterMode = 'default'"
                class="px-2.5 py-1 rounded-lg text-xs font-medium transition-colors"
                :class="filterMode === 'default' ? 'bg-indigo-600 text-white' : 'bg-card text-muted-foreground hover:text-foreground border border-border'"
              >
                Default ({{ countsByMode.default }})
              </button>
            </div>
          </div>
        </CardHeader>

        <CardContent class="p-0">
          <Table>
            <TableHeader class="bg-muted/50 border-b border-border">
              <TableRow class="border-b border-border hover:bg-transparent">
                <TableHead
                  sortable
                  :sort-direction="sortKey === 'hostname' ? sortOrder : null"
                  @sort="handleSort('hostname', $event)"
                  class="px-4 py-3 text-xs font-semibold text-muted-foreground uppercase tracking-wide"
                >
                  Host Node / Controller
                </TableHead>
                <TableHead
                  sortable
                  :sort-direction="sortKey === 'ou' ? sortOrder : null"
                  @sort="handleSort('ou', $event)"
                  class="px-4 py-3 text-xs font-semibold text-muted-foreground uppercase tracking-wide"
                >
                  Active Directory OU & Tags
                </TableHead>
                <TableHead
                  sortable
                  :sort-direction="sortKey === 'network' ? sortOrder : null"
                  @sort="handleSort('network', $event)"
                  class="px-4 py-3 text-xs font-semibold text-muted-foreground uppercase tracking-wide"
                >
                  Network Identity
                </TableHead>
                <TableHead
                  sortable
                  :sort-direction="sortKey === 'status' ? sortOrder : null"
                  @sort="handleSort('status', $event)"
                  class="px-4 py-3 text-xs font-semibold text-muted-foreground uppercase tracking-wide"
                >
                  Status & Heartbeat
                </TableHead>
                <TableHead
                  sortable
                  :sort-direction="sortKey === 'recipe' ? sortOrder : null"
                  @sort="handleSort('recipe', $event)"
                  class="px-4 py-3 text-xs font-semibold text-muted-foreground uppercase tracking-wide w-72"
                >
                  Assigned Telemetry Recipe
                </TableHead>
                <TableHead class="px-4 py-3 text-right text-xs font-semibold text-muted-foreground uppercase tracking-wide">
                  Action
                </TableHead>
              </TableRow>
            </TableHeader>

            <TableBody>
              <template v-if="paginationResult.items.length === 0">
                <TableRow>
                  <TableCell colspan="6" class="h-32 text-center text-muted-foreground font-medium text-xs">
                    {{ controllers.length === 0 ? 'No controllers detected. Verify fleet agents are running.' : 'No controllers match the specified search query or filter.' }}
                  </TableCell>
                </TableRow>
              </template>

              <template v-else>
                <TableRow
                  v-for="c in paginationResult.items"
                  :key="c.id"
                  class="hover:bg-muted/40 border-b border-border/60"
                >
                  <!-- Host Identity -->
                  <TableCell class="px-4 py-3">
                    <div class="flex items-center gap-3">
                      <Server class="size-4 shrink-0 text-muted-foreground" />
                      <div>
                        <div class="text-foreground font-semibold text-xs">{{ c.hostname }}</div>
                        <div class="text-2xs text-muted-foreground font-mono">{{ c.id }}</div>
                      </div>
                    </div>
                  </TableCell>

                  <!-- Active Directory OU & Tags -->
                  <TableCell class="px-4 py-3">
                    <div class="space-y-1 max-w-xs">
                      <!-- AD OU Path Badge -->
                      <div v-if="fleetEvaluations[c.id]?.adOuPath" class="text-muted-foreground font-mono text-2xs truncate" :title="fleetEvaluations[c.id]?.adOuPath">
                        <span class="text-indigo-600 dark:text-indigo-400 font-medium">OU:</span> {{ fleetEvaluations[c.id]?.adOuPath }}
                      </div>
                      <!-- Detected Tags Chips -->
                      <div class="flex flex-wrap gap-1">
                        <Badge
                          v-for="tag in (fleetEvaluations[c.id]?.detectedTags || []).slice(0, 4)"
                          :key="tag"
                          variant="outline"
                          class="bg-muted border-border text-muted-foreground text-2xs px-1.5 py-0.5 rounded"
                        >
                          {{ tag }}
                        </Badge>
                        <span v-if="(fleetEvaluations[c.id]?.detectedTags?.length || 0) > 4" class="text-2xs text-muted-foreground">
                          +{{ (fleetEvaluations[c.id]?.detectedTags?.length || 0) - 4 }}
                        </span>
                      </div>
                    </div>
                  </TableCell>

                  <!-- Network -->
                  <TableCell class="px-4 py-3 text-xs font-mono text-muted-foreground">
                    <div>{{ c.ipAddress || '10.10.x.x' }}</div>
                    <div class="text-xs text-muted-foreground/80">{{ c.macAddress }}</div>
                  </TableCell>

                  <!-- Heartbeat -->
                  <TableCell class="px-4 py-3">
                    <div class="flex items-center gap-2">
                      <span class="size-2 rounded-full" :class="c.telemetry?.isOnline ? 'bg-emerald-400' : 'bg-rose-500'" />
                      <span class="text-xs font-medium" :class="c.telemetry?.isOnline ? 'text-emerald-600 dark:text-emerald-400' : 'text-muted-foreground'">
                        {{ c.telemetry?.isOnline ? 'Online' : 'Offline' }}
                      </span>
                    </div>
                    <div class="text-2xs text-muted-foreground mt-0.5">
                      CPU: {{ c.telemetry?.cpuUsagePercent || 0 }}% • RAM: {{ c.telemetry?.ramUsagePercent || 0 }}%
                    </div>
                  </TableCell>

                  <!-- Assigned Recipe with Rule / Manual Badges -->
                  <TableCell class="px-4 py-3">
                    <div class="space-y-1.5">
                      <SearchableSelect
                        :model-value="fleetEvaluations[c.id]?.recipeId"
                        @update:model-value="handleHostRecipeChange(c.id, $event)"
                        aria-label="Recipe"
                        :options="allTemplates.map(tpl => ({ id: tpl.recipeId, label: tpl.name }))"
                        size="sm"
                      />

                      <!-- Origin Indicator Badge -->
                      <div class="flex items-center justify-between gap-1 text-xs">
                        <!-- Rule Mode -->
                        <Badge
                          v-if="fleetEvaluations[c.id]?.assignmentMode === 'rule'"
                          class="bg-indigo-500/10 text-indigo-700 dark:text-indigo-400 border border-indigo-500/30 text-xs px-1.5 py-0 flex items-center gap-1 font-medium rounded"
                          :title="`Matched Rule #${fleetEvaluations[c.id]?.matchedRule?.priority}: ${fleetEvaluations[c.id]?.matchedRule?.name}`"
                        >
                          Rule: {{ fleetEvaluations[c.id]?.matchedRule?.name }}
                        </Badge>

                        <!-- Manual Override Mode -->
                        <div v-else-if="fleetEvaluations[c.id]?.assignmentMode === 'manual'" class="flex items-center gap-1.5">
                          <Badge class="bg-amber-500/10 text-amber-700 dark:text-amber-400 border border-amber-500/30 text-xs px-1.5 py-0 font-medium rounded">
                            Manual Override
                          </Badge>
                          <button
                            @click="revertToRule(c.id)"
                            class="text-2xs text-muted-foreground hover:text-foreground underline flex items-center gap-0.5"
                            title="Revert to evaluated rule recipe"
                          >
                            <Undo2 class="size-2.5" />
                            Revert
                          </button>
                        </div>

                        <!-- Default Mode -->
                        <Badge v-else class="bg-muted text-muted-foreground border-0 text-2xs px-1.5 py-0 rounded">
                          Fleet Default
                        </Badge>
                      </div>
                    </div>
                  </TableCell>

                  <!-- Action Button -->
                  <TableCell class="px-4 py-3 text-right">
                    <RbacButton
                      capability="canManageEndpoints"
                      size="sm"
                      @click="dispatchConfigToHost(c)"
                      :disabled="dispatchingHostId === c.id"
                      class="bg-indigo-600 hover:bg-indigo-700 text-white rounded-lg text-xs font-medium h-8 px-3 border-0 transition-colors"
                    >
                      <RefreshCw v-if="dispatchingHostId === c.id" class="size-3 mr-1 animate-spin" />
                      <Send v-else class="size-3 mr-1" />
                      Push Config
                    </RbacButton>
                  </TableCell>
                </TableRow>
              </template>
            </TableBody>
          </Table>

          <!-- Configurable Pagination Bar -->
          <div class="p-4 bg-muted/30 border-t border-border flex flex-col md:flex-row md:items-center justify-between gap-4 text-xs text-muted-foreground">
            <!-- Left: Showing items count -->
            <div>
              Showing <span class="text-foreground font-medium">{{ paginationResult.startItem }}</span> to
              <span class="text-foreground font-medium">{{ paginationResult.endItem }}</span> of
              <span class="text-foreground font-medium">{{ paginationResult.filteredTotal }}</span> controllers
              <span v-if="paginationResult.filteredTotal < controllers.length" class="text-muted-foreground/80">
                (filtered from {{ controllers.length }} total)
              </span>
            </div>

            <!-- Center: Page Size Selector (5, 10, 100, 1000, Custom) -->
            <div class="flex items-center gap-2">
              <span class="text-xs text-muted-foreground font-medium">Show:</span>
              <div class="inline-flex rounded-lg bg-card border border-border p-0.5">
                <button
                  v-for="opt in ['5', '10', '100', '1000'] as const"
                  :key="opt"
                  @click="selectedPageSizeOption = opt"
                  class="px-2 py-1 rounded-md text-xs font-medium transition-colors"
                  :class="selectedPageSizeOption === opt ? 'bg-indigo-600 text-white' : 'text-muted-foreground hover:text-foreground'"
                >
                  {{ opt }}
                </button>
                <button
                  @click="selectedPageSizeOption = 'custom'"
                  class="px-2 py-1 rounded-md text-xs font-medium transition-colors"
                  :class="selectedPageSizeOption === 'custom' ? 'bg-indigo-600 text-white' : 'text-muted-foreground hover:text-foreground'"
                >
                  Custom
                </button>
              </div>

              <!-- Custom Page Size Input -->
              <div v-if="selectedPageSizeOption === 'custom'" class="flex items-center gap-1">
                <Input
                  type="number"
                  min="1"
                  max="10000"
                  v-model.number="customPageSizeInput"
                  aria-label="Rows per page"
                  class="w-16 h-8 bg-background border-border text-foreground text-xs text-center font-mono p-1 rounded-lg"
                />
              </div>
            </div>

            <!-- Right: Page Navigation (<< < Page X of Y > >>) -->
            <div class="flex items-center gap-1.5">
              <Button
                variant="outline"
                size="sm"
                @click="currentPage = 1"
                :disabled="paginationResult.currentPage === 1"
                class="size-8 p-0 border-border bg-card hover:bg-muted text-foreground rounded-lg disabled:opacity-30"
                title="First Page"
              >
                <ChevronsLeft class="size-4" />
              </Button>
              <Button
                variant="outline"
                size="sm"
                @click="currentPage = Math.max(1, currentPage - 1)"
                :disabled="paginationResult.currentPage === 1"
                class="size-8 p-0 border-border bg-card hover:bg-muted text-foreground rounded-lg disabled:opacity-30"
                title="Previous Page"
              >
                <ChevronLeft class="size-4" />
              </Button>

              <span class="px-2 font-medium text-foreground">
                Page {{ paginationResult.currentPage }} of {{ paginationResult.totalPages }}
              </span>

              <Button
                variant="outline"
                size="sm"
                @click="currentPage = Math.min(paginationResult.totalPages, currentPage + 1)"
                :disabled="paginationResult.currentPage === paginationResult.totalPages"
                class="size-8 p-0 border-border bg-card hover:bg-muted text-foreground rounded-lg disabled:opacity-30"
                title="Next Page"
              >
                <ChevronRight class="size-4" />
              </Button>
              <Button
                variant="outline"
                size="sm"
                @click="currentPage = paginationResult.totalPages"
                :disabled="paginationResult.currentPage === paginationResult.totalPages"
                class="size-8 p-0 border-border bg-card hover:bg-muted text-foreground rounded-lg disabled:opacity-30"
                title="Last Page"
              >
                <ChevronsRight class="size-4" />
              </Button>
            </div>
          </div>
        </CardContent>
      </Card>
    </template>

    <!-- Dispatched Audit History -->
    <Card v-if="dispatchedLogs.length > 0" class="bg-card border-border rounded-lg">
      <CardHeader class="p-4 pb-2">
        <CardTitle class="text-xs font-semibold text-muted-foreground flex items-center gap-2">
          <Clock class="size-3.5 text-indigo-600 dark:text-indigo-400" />
          Recent Command Dispatch Activity
        </CardTitle>
      </CardHeader>
      <CardContent class="p-4 pt-1 space-y-2">
        <div
          v-for="log in dispatchedLogs.slice(0, 5)"
          :key="log.id"
          class="flex items-center justify-between p-2.5 rounded-lg bg-muted/30 border border-border text-xs font-mono"
        >
          <div class="flex items-center gap-2">
            <CheckCircle2 class="size-3.5 text-emerald-600 dark:text-emerald-400" />
            <span class="text-foreground font-medium">{{ log.hostname }}</span>
            <span class="text-muted-foreground">→ {{ log.settings }}</span>
          </div>
          <div class="flex items-center gap-3">
            <span class="text-xs text-indigo-600 dark:text-indigo-400 font-medium">{{ log.status }}</span>
            <span class="text-2xs text-muted-foreground">{{ log.time }}</span>
          </div>
        </div>
      </CardContent>
    </Card>

    <!-- Rule Creation / Editing Workbench Drawer (Zero Modal Overlays) -->
    <div
      v-if="isRuleModalOpen"
      class="fixed inset-y-0 right-0 z-50 w-full max-w-lg bg-card border-l border-border shadow-2xl overflow-hidden space-y-5 p-6 flex flex-col justify-between animate-in slide-in-from-right duration-200"
    >
      <div class="space-y-5">
        <div class="flex items-center justify-between border-b border-border pb-4">
          <div class="flex items-center gap-2.5">
            <div>
              <h3 class="text-base font-bold text-foreground">
                {{ editingRuleId ? 'Edit OU & Tag Recipe Rule' : 'Add New OU & Tag Recipe Rule' }}
              </h3>
              <p class="text-xs text-muted-foreground mt-0.5">
                Target recipe automatically selected when criteria match
              </p>
            </div>
          </div>
          <button @click="isRuleModalOpen = false" class="text-muted-foreground hover:text-foreground p-1">
            <X class="size-5" />
          </button>
        </div>

        <div class="space-y-4 max-h-[70vh] overflow-y-auto pr-1">
          <!-- Rule Name -->
          <div class="space-y-1.5">
            <Label class="text-xs font-medium text-muted-foreground">Rule Name</Label>
            <Input aria-label="Rule Name" v-model="newRuleForm.name" placeholder="e.g. Beckhoff IPC & Motion Controllers" class="bg-background border-border text-foreground text-xs h-9 rounded-lg" />
          </div>

          <!-- Description -->
          <div class="space-y-1.5">
            <Label class="text-xs font-medium text-muted-foreground">Description (Optional)</Label>
            <Input aria-label="Description (Optional)" v-model="newRuleForm.description" placeholder="Brief description of the rule criteria and target" class="bg-background border-border text-foreground text-xs h-9 rounded-lg" />
          </div>

          <!-- Target Recipe Selector -->
          <div class="space-y-1.5">
            <Label class="text-xs font-medium text-muted-foreground">Target Telemetry Recipe</Label>
            <SearchableSelect
              v-model="newRuleForm.targetTemplateId"
              aria-label="Target Telemetry Recipe"
              :options="allTemplates.map(t => ({ id: t.recipeId, label: t.name }))"
            />
          </div>

          <!-- Priority -->
          <div class="space-y-1.5">
            <Label class="text-xs font-medium text-muted-foreground">Evaluation Priority (1 = Highest)</Label>
            <Input aria-label="Evaluation Priority (1 = Highest)" v-model.number="newRuleForm.priority" type="number" min="1" class="bg-background border-border text-foreground font-mono text-xs h-9 rounded-lg" />
          </div>

          <!-- Active Directory OU Pattern -->
          <div class="space-y-2 pt-3 border-t border-border">
            <div class="flex items-center justify-between">
              <Label class="text-xs font-medium text-muted-foreground">Active Directory OU Wildcards</Label>
              <div class="flex items-center gap-2 text-xs">
                <span class="text-muted-foreground text-xs">Match:</span>
                <SegmentedControl
                  v-model="newRuleForm.ouMatchMode"
                  aria-label="Active Directory OU Wildcards"
                  :options="[{ value: 'ANY', label: 'Any pattern' }, { value: 'ALL', label: 'All patterns' }]"
                  block
                />
              </div>
            </div>

            <div class="flex gap-2">
              <Input
                v-model="newOuPatternInput"
                aria-label="OU pattern to add"
                @keyup.enter="addOuPatternToForm"
                placeholder="e.g. *LINE-A* or OU=Fastening*"
                class="bg-background border-border text-foreground font-mono text-xs h-9 rounded-lg"
              />
              <Button size="sm" @click="addOuPatternToForm" variant="outline" class="border-border bg-muted hover:bg-muted/80 text-foreground text-xs rounded-lg h-9 px-3 font-medium">
                Add
              </Button>
            </div>

            <div class="flex flex-wrap gap-1.5 min-h-6">
              <Badge
                v-for="(ou, idx) in newRuleForm.ouPatterns"
                :key="ou"
                variant="outline"
                class="bg-muted border-border text-foreground font-mono text-xs flex items-center gap-1 rounded px-2 py-0.5"
              >
                {{ ou }}
                <button @click="removeOuPatternFromForm(idx)" class="text-muted-foreground hover:text-rose-500">
                  <X class="size-3" />
                </button>
              </Badge>
              <span v-if="newRuleForm.ouPatterns.length === 0" class="text-xs text-muted-foreground italic">
                No OU pattern specified (matches all OUs)
              </span>
            </div>
          </div>

          <!-- Tag Criteria & Match Mode -->
          <div class="space-y-2 pt-3 border-t border-border">
            <div class="flex items-center justify-between">
              <Label class="text-xs font-medium text-muted-foreground">Required Asset Tags / Criteria</Label>
              <div class="flex items-center gap-2 text-xs">
                <span class="text-muted-foreground text-xs">Mode:</span>
                <SegmentedControl
                  v-model="newRuleForm.tagMatchMode"
                  aria-label="Required Asset Tags / Criteria"
                  :options="[{ value: 'ALL', label: 'All tags (AND)' }, { value: 'ANY', label: 'Any tag (OR)' }]"
                  block
                />
              </div>
            </div>

            <div class="flex gap-2">
              <Input
                v-model="newTagInput"
                aria-label="Tag to add"
                @keyup.enter="addTagToForm"
                placeholder="Type tag (e.g. Beckhoff, IPC, Controller) and press Enter"
                class="bg-background border-border text-foreground text-xs h-9 rounded-lg"
              />
              <Button size="sm" @click="addTagToForm" variant="outline" class="border-border bg-muted hover:bg-muted/80 text-foreground text-xs rounded-lg h-9 px-3 font-medium">
                Add
              </Button>
            </div>

            <div class="flex flex-wrap gap-1.5 min-h-6">
              <Badge
                v-for="(tag, idx) in newRuleForm.tags"
                :key="tag"
                class="bg-emerald-500/10 text-emerald-700 dark:text-emerald-400 border border-emerald-500/30 text-xs flex items-center gap-1 rounded px-2 py-0.5 font-medium"
              >
                {{ tag }}
                <button @click="removeTagFromForm(idx)" class="text-emerald-700 dark:text-emerald-400 hover:text-rose-500">
                  <X class="size-3" />
                </button>
              </Badge>
              <span v-if="newRuleForm.tags.length === 0" class="text-xs text-muted-foreground italic">
                No tag criteria specified
              </span>
            </div>
          </div>
        </div>

        <div class="flex items-center justify-end gap-3 pt-4 border-t border-border">
          <Button variant="ghost" size="sm" @click="isRuleModalOpen = false" class="text-xs font-medium text-muted-foreground hover:text-foreground rounded-lg h-8">
            Cancel
          </Button>
          <Button size="sm" @click="saveRuleModal" class="bg-indigo-600 hover:bg-indigo-700 text-white text-xs font-medium px-4 rounded-lg h-8 transition-colors">
            Save Rule
          </Button>
        </div>
      </div>
    </div>
  </div>
</template>
