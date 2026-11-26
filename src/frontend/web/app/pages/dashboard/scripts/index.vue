<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { NativeSelect } from '~/components/ui/native-select'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { ref, computed, onMounted, onBeforeUnmount, nextTick, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Tabs, TabsContent, TabsList, TabsTrigger } from '@/components/ui/tabs'
import { useLuaExtensions } from '~/composables/useLuaExtensions'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { useBrowserLua } from '~/composables/useBrowserLua'
import SkeletonPanes from '~/components/skeletons/SkeletonPanes.vue'
import type { LuaScriptRecord, LuaScriptRun, LuaScriptTriggerType, LuaAccessRequest } from '~/types/lua'
import type { ClientLuaRunResult } from '~/utils/lua/browser/sandbox'
import LuaKpiWizard from '~/components/lua/LuaKpiWizard.vue'
import LuaApiReferencePanel from '~/components/lua/LuaApiReferencePanel.vue'
import LuaScriptList from '~/components/lua/LuaScriptList.vue'
import LuaCodeEditor from '~/components/lua/LuaCodeEditor.vue'
import LuaConsoleOutput from '~/components/lua/LuaConsoleOutput.vue'
import LuaScheduleEditor from '~/components/lua/LuaScheduleEditor.vue'
import LuaRunHistory from '~/components/lua/LuaRunHistory.vue'
import LuaScheduleOverview from '~/components/lua/LuaScheduleOverview.vue'
import { LUA_API_REFERENCE } from '~/utils/lua/luaApiReference'
import { NEW_SCRIPT_CODE, SCRIPT_TEMPLATES } from '~/utils/lua/scriptTemplates'
import { useAuthSession } from '~/composables/useAuthSession'
import { hasPlantWideAccess, roleSatisfies } from '~/utils/roles'
import { isGlobalRowReadOnly } from '~/utils/tenantRows'
import LuaRunAsNote from '~/components/lua/LuaRunAsNote.vue'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import PageState from '~/components/common/PageState.vue'
import { RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { useLuaAccess, useLuaApprovalCount } from '~/composables/useLuaAccess'
import { invalidatedByEdit, rightLabel } from '~/utils/lua/access'
import {
  CodeIcon,
  PlayIcon,
  SaveIcon,
  Trash2Icon,
  PlusIcon,
  SparklesIcon,
  ActivityIcon,
  ClockIcon,
  CalendarClockIcon,
  CheckCircle2Icon,
  AlertTriangleIcon,
  KeyRoundIcon,
  GaugeIcon,
  MonitorPlayIcon
} from 'lucide-vue-next'

definePageMeta({
  layout: 'shadcn-dashboard',
  alias: ['/dashboard/automation']
})

const {
  scripts,
  loading,
  executing,
  error,
  listRefused,
  lastExecutionResult,
  fetchScripts,
  saveScript,
  deleteScript,
  testExecute
} = useLuaExtensions()

const route = useRoute()
const activeTab = ref<'scripts' | 'schedules'>('scripts')
const selectedScriptId = ref<string | null>(null)
const editorName = ref('')
const editorDesc = ref('')
const editorTriggerType = ref<LuaScriptTriggerType>('Manual')
const editorCode = ref('')
const editorIsActive = ref(true)
const statusMessage = ref('')
const validationMessage = ref('')
const showKpiWizard = ref(false)
const codeEditor = ref<InstanceType<typeof LuaCodeEditor> | null>(null)
const runHistory = ref<InstanceType<typeof LuaRunHistory> | null>(null)

// Stations for the KPI wizard, the test run ("run against this station's live data") and schedule targets.
const stations = ref<Array<{ id: string; label: string }>>([])
const testStationId = ref('')
async function loadStations() {
  try {
    const rows = await apiV1<any[]>('inventory/machines')
    stations.value = (Array.isArray(rows) ? rows : [])
      .map(m => ({ id: String(m.id), label: String(m.customIdentifier || m.displayName || m.name || m.id) }))
      .sort((a, b) => a.label.localeCompare(b.label))
  } catch {
    stations.value = []
  }
}

// The script list and editor are a skeleton in the server render and until the first load settles.
const { showSkeleton, track: trackInitialLoad } = useInitialLoad()

onMounted(async () => {
  await trackInitialLoad(Promise.all([fetchScripts(), loadStations()]))
  const requested = typeof route.query.script === 'string' ? scripts.value.find(s => s.id === route.query.script) : undefined
  const firstScript = requested ?? scripts.value[0]
  if (firstScript) {
    selectScript(firstScript)
  }
})

// Test runs are dry (the backend records writes instead of applying them): name the calls that
// would change plant data, so "Run for real" is a deliberate choice.
const MUTATING_CALLS = LUA_API_REFERENCE.flatMap(g => g.functions.filter(f => f.mutates).map(f => `${g.global}.${f.name}`))
const mutatingCalls = computed(() => MUTATING_CALLS.filter(call => editorCode.value.includes(`${call}(`)))
// Applying writes from the editor is script authoring (EngineeringAdministration; the backend checks it too).
const { userRole } = useAuthSession()
const canRunForReal = computed(() => roleSatisfies(userRole.value, 'EngineeringAdministration'))
// Scripts belong to an organisation; a global one (no organisation) is read-only for tenants (the
// backend answers 403 on update / delete). A tenant can save it as its own copy instead.
const selectedScript = computed(() => scripts.value.find(s => s.id === selectedScriptId.value) ?? null)
const selectedReadOnly = computed(() => isGlobalRowReadOnly(selectedScript.value, hasPlantWideAccess(userRole.value)))
// The schedule panel follows the saved script: a changed trigger takes effect once saved.
const showSchedule = computed(() => editorTriggerType.value === 'Scheduled')

// Browser runs (client sandbox) and the last server run share the console; the newer one is shown.
const { runInBrowser } = useBrowserLua()
const browserResult = ref<ClientLuaRunResult | null>(null)
const browserRunning = ref(false)

function handleKpiCreate(payload: { name: string; description: string; code: string }) {
  selectedScriptId.value = null
  editorName.value = payload.name
  editorDesc.value = payload.description
  editorTriggerType.value = 'Manual'
  editorCode.value = payload.code
  editorIsActive.value = true
  showKpiWizard.value = false
  validationMessage.value = ''
  statusMessage.value = 'KPI script created. Test it against a station below, then Save.'
}

function insertSnippet(snippet: string) {
  codeEditor.value?.insert(snippet)
}

function selectScript(script: LuaScriptRecord) {
  selectedScriptId.value = script.id
  editorName.value = script.name
  editorDesc.value = script.description
  editorTriggerType.value = script.triggerType
  editorCode.value = script.code
  editorIsActive.value = script.isActive
  statusMessage.value = ''
  browserResult.value = null
}

async function selectScriptById(id: string) {
  const script = scripts.value.find(s => s.id === id)
  if (!script) return
  activeTab.value = 'scripts'
  await nextTick()
  selectScript(script)
}

function handleNewScript() {
  selectedScriptId.value = null
  editorName.value = 'New Plant Automation Rule'
  editorDesc.value = 'Custom plant-level rule for machines, telemetry, groupings, or ticketing.'
  editorTriggerType.value = 'Manual'
  editorCode.value = NEW_SCRIPT_CODE
  editorIsActive.value = true
}

// ── Run-as access ───────────────────────────────────────────────────────────
// Grants belong to the script's source: saving a changed source invalidates the grants in force and
// the pending requests, so that save asks first. Requests awaiting the viewer are counted in the header.
const access = useLuaAccess()
const approvals = useLuaApprovalCount()
const scriptRequests = ref<LuaAccessRequest[]>([])
async function loadScriptRequests() {
  const id = selectedScriptId.value
  scriptRequests.value = []
  if (!id) return
  try {
    const rows = await access.listForScript(id)
    if (selectedScriptId.value === id) scriptRequests.value = Array.isArray(rows) ? rows : []
  } catch {
    // Not allowed to list them (or offline): the backend still invalidates on save; no confirmation then.
  }
}
watch(selectedScriptId, () => { void loadScriptRequests() })
const atRisk = computed(() => invalidatedByEdit(scriptRequests.value))
const sourceChanged = computed(() => !!selectedScript.value && editorCode.value !== selectedScript.value.code)
const confirmSave = ref(false)
const atRiskSummary = computed(() => {
  const grants = atRisk.value.filter(r => r.status === 'Approved')
  const pending = atRisk.value.filter(r => r.status === 'Pending')
  const parts = [
    grants.length ? `${grants.length} ${grants.length === 1 ? 'grant' : 'grants'} in force (${grants.map(r => rightLabel(r.right)).join(', ')})` : '',
    pending.length ? `${pending.length} pending ${pending.length === 1 ? 'request' : 'requests'}` : ''
  ].filter(Boolean)
  return `The source changed. Saving invalidates ${parts.join(' and ')}: the script loses these rights until they are requested and approved again. It will also run as you from now on.`
})
// A premade script runs as the system identity only as it was shipped: any save by a person makes it
// run as that person (the last-editor rule), so that save asks first too.
const leavesSystem = computed(() => !!selectedScript.value?.runAsIsSystem)
const saveConfirmation = computed(() => {
  const grantsAtRisk = sourceChanged.value && atRisk.value.length > 0
  if (!leavesSystem.value) return { title: 'Save and invalidate access grants?', description: atRiskSummary.value, confirmLabel: 'Save anyway' }
  const system = 'This script shipped with Heimdall and runs as the System identity, which may create and change tickets and tasks in every organisation. Saving it, with or without a change, makes it run as you from now on: each run then uses your rights and your organisations, and is refused if your account loses them.'
  return {
    title: 'Save and run as you?',
    description: grantsAtRisk ? `${system} ${atRiskSummary.value.replace(' It will also run as you from now on.', '')}` : system,
    confirmLabel: 'Save and run as me'
  }
})
let unsubscribeAccess: (() => void) | null = null
onMounted(() => {
  approvals.ensureLoaded()
  unsubscribeAccess = access.onChanged((request) => { if (request.scriptId === selectedScriptId.value) void loadScriptRequests() })
})
onBeforeUnmount(() => unsubscribeAccess?.())

async function handleSave(options: { asCopy?: boolean; confirmed?: boolean } = {}) {
  validationMessage.value = !editorName.value.trim()
    ? 'Give the script a name before saving.'
    : !editorCode.value.trim()
        ? 'The script has no code yet.'
        : ''
  if (validationMessage.value) return
  if (!options.asCopy && !options.confirmed && (leavesSystem.value || (sourceChanged.value && atRisk.value.length))) {
    confirmSave.value = true
    return
  }
  confirmSave.value = false
  try {
    const payload: Partial<LuaScriptRecord> = {
      id: options.asCopy ? undefined : (selectedScriptId.value || undefined),
      name: editorName.value,
      description: editorDesc.value,
      triggerType: editorTriggerType.value,
      code: editorCode.value,
      isActive: editorIsActive.value
    }

    const saved = await saveScript(payload)
    // A toast as for every write (the status line below the editor was easy to miss).
    toast.success(`Script "${saved.name}" saved.`)
    selectedScriptId.value = saved.id
    void loadScriptRequests()
    statusMessage.value = saved.triggerType === 'Scheduled'
      ? 'Script saved. Set its schedule below.'
      : 'Script saved and deployed to sandbox successfully.'
    setTimeout(() => { statusMessage.value = '' }, 4000)
  } catch {
    // Error is set in composable
  }
}

// Delete and "Run for real" ask in the project's dialog (not the browser's confirm()).
const router = useRouter()
const confirmDelete = ref(false)
const confirmRunForReal = ref(false)

function handleDelete() {
  if (!selectedScriptId.value) return
  confirmDelete.value = true
}

async function deleteConfirmed() {
  confirmDelete.value = false
  const id = selectedScriptId.value
  if (!id) return
  const name = scripts.value.find(s => s.id === id)?.name ?? 'The script'
  try {
    await deleteScript(id)
  } catch {
    return // the reason (403 for a global script) is set in the composable
  }
  toast.success(`${name === 'The script' ? name : `Script "${name}"`} deleted.`)
  // The address no longer names the deleted script.
  if (route.query.script === id) void router.replace({ query: { ...route.query, script: undefined } })
  const firstScript = scripts.value[0]
  if (firstScript) {
    selectScript(firstScript)
  } else {
    handleNewScript()
  }
}

function testContext() {
  return {
    context_test_mode: true,
    context_simulated_time: new Date().toISOString(),
    ...(testStationId.value ? { context_machine_id: testStationId.value } : {})
  }
}

async function handleRunTest() {
  statusMessage.value = ''
  browserResult.value = null
  await testExecute(editorCode.value, testContext())
}

const runForRealDescription = computed(() => {
  const calls = mutatingCalls.value.length ? ` Writes: ${mutatingCalls.value.join(', ')}.` : ''
  return `Its writes are applied to plant data.${calls}`
})

function handleRunForReal() {
  confirmRunForReal.value = true
}

async function runForRealConfirmed() {
  confirmRunForReal.value = false
  statusMessage.value = ''
  browserResult.value = null
  await testExecute(editorCode.value, testContext(), { dryRun: false })
}

/** Runs the editor code in the browser sandbox (read-only UI API: ctx, ui.toast, ui.badge, fmt.*). */
async function handleRunInBrowser() {
  browserRunning.value = true
  try {
    const station = stations.value.find(s => s.id === testStationId.value)
    browserResult.value = await runInBrowser(editorCode.value, {
      route: { path: route.path, name: route.name, params: route.params as Record<string, unknown>, query: route.query as Record<string, unknown> },
      zone: 'ScriptEditor',
      station: station ? { id: station.id, name: station.label } : null
    })
  } finally {
    browserRunning.value = false
  }
}

/**
 * A starter template always starts a new, unsaved script: it used to overwrite the selected script's name and code in
 * the editor while keeping its description and its page link, so a Save replaced that script (r9 E11).
 */
function loadTemplate(key: string) {
  const template = SCRIPT_TEMPLATES.find(t => t.key === key)
  if (!template) return
  const replaced = selectedScriptId.value ? editorName.value : null
  selectedScriptId.value = null
  editorName.value = template.name
  editorDesc.value = ''
  editorTriggerType.value = template.triggerType
  editorCode.value = template.code
  editorIsActive.value = true
  validationMessage.value = ''
  browserResult.value = null
  if (route.query.script) void router.replace({ query: { ...route.query, script: undefined } })
  statusMessage.value = replaced
    ? `New script from the template "${template.label}". "${replaced}" is unchanged; Save creates the new script.`
    : `New script from the template "${template.label}". Save creates it.`
}

const TEMPLATE_ICONS: Record<string, { icon: unknown; color: string }> = {
  telemetry: { icon: ActivityIcon, color: 'text-blue-400' },
  sla: { icon: ClockIcon, color: 'text-amber-400' },
  scheduled: { icon: CalendarClockIcon, color: 'text-emerald-400' },
  ui: { icon: SparklesIcon, color: 'text-indigo-400' }
}

function handleRan(run: LuaScriptRun) {
  runHistory.value?.add(run)
}
</script>

<template>
  <!-- The backend refused the script list (RemoteExecution): no editor, no actions, the reason instead. -->
  <PageState
    v-if="listRefused"
    kind="forbidden"
    entity="page"
    :message="RBAC_TOOLTIPS.LUA_SCRIPTS"
    back-to="/dashboard"
    back-label="Back to the dashboard"
    data-testid="scripts-forbidden"
  />
  <div v-else class="space-y-6">
    <!-- Header -->
    <div class="flex flex-col gap-4 sm:flex-row sm:items-center sm:justify-between">
      <div>
        <h1 class="text-2xl font-bold tracking-tight text-foreground flex items-center gap-2">
          <CodeIcon class="h-6 w-6 text-primary" />
          Lua Scripts
        </h1>
        <p class="text-sm text-muted-foreground">
          Sandboxed Lua scripts for plant rules, telemetry analytics and preventive tickets.
        </p>
      </div>

      <div class="flex flex-wrap items-center gap-2">
        <Button as-child size="sm" variant="outline" class="gap-1.5">
          <NuxtLink :to="approvals.count.value ? { path: '/dashboard/scripts/access-requests', query: { tab: 'approvals' } } : '/dashboard/scripts/access-requests'" data-testid="access-requests-link">
            <KeyRoundIcon class="h-4 w-4" />
            Access requests
            <span v-if="approvals.count.value" class="rounded-md bg-amber-500/15 px-1.5 text-xs tabular-nums text-amber-900 dark:text-amber-200" data-testid="access-requests-count" :title="`${approvals.count.value} awaiting your approval`">{{ approvals.count.value }}</span>
          </NuxtLink>
        </Button>
        <Button size="sm" variant="outline" class="gap-1.5" data-testid="new-kpi-btn" @click="showKpiWizard = true">
          <GaugeIcon class="h-4 w-4" />
          New KPI
        </Button>
        <Button size="sm" class="gap-1.5" @click="handleNewScript">
          <PlusIcon class="h-4 w-4" />
          New Script
        </Button>
      </div>
    </div>

    <ConfirmActionDialog
      :open="confirmDelete"
      :title="`Delete script &quot;${editorName}&quot;?`"
      description="The script is removed and no longer runs. This cannot be undone."
      confirm-label="Delete"
      @update:open="confirmDelete = $event"
      @confirm="deleteConfirmed"
    />

    <ConfirmActionDialog
      :open="confirmRunForReal"
      title="Run this script for real?"
      :description="runForRealDescription"
      confirm-label="Run for real"
      @update:open="confirmRunForReal = $event"
      @confirm="runForRealConfirmed"
    />

    <ConfirmActionDialog
      :open="confirmSave"
      :title="saveConfirmation.title"
      :description="saveConfirmation.description"
      :confirm-label="saveConfirmation.confirmLabel"
      @update:open="confirmSave = $event"
      @confirm="handleSave({ confirmed: true })"
    />

    <LuaKpiWizard
      v-if="showKpiWizard"
      :stations="stations"
      :default-station-id="testStationId || null"
      @create="handleKpiCreate"
      @close="showKpiWizard = false"
    />

    <!-- Feedback alerts -->
    <div v-if="validationMessage" class="p-3 bg-amber-500/10 border border-amber-500/20 text-amber-500 rounded-lg text-sm flex items-center gap-2" role="alert">
      <AlertTriangleIcon class="h-4 w-4 shrink-0" />
      <span>{{ validationMessage }}</span>
    </div>
    <div v-if="statusMessage" class="p-3 bg-emerald-500/10 border border-emerald-500/20 text-emerald-400 rounded-lg text-sm flex items-center gap-2">
      <CheckCircle2Icon class="h-4 w-4 shrink-0" />
      <span>{{ statusMessage }}</span>
    </div>
    <div v-if="error" class="p-3 bg-red-500/10 border border-red-500/20 text-red-400 rounded-lg text-sm flex items-center gap-2">
      <AlertTriangleIcon class="h-4 w-4 shrink-0" />
      <span>{{ error }}</span>
    </div>

    <Tabs v-model="activeTab" class="w-full">
      <TabsList>
        <TabsTrigger value="scripts" data-testid="scripts-tab">Scripts</TabsTrigger>
        <TabsTrigger value="schedules" data-testid="schedules-tab">Schedules</TabsTrigger>
      </TabsList>

      <TabsContent value="schedules" class="pt-2">
        <LuaScheduleOverview @select="selectScriptById" />
      </TabsContent>

      <TabsContent value="scripts" class="pt-2">
        <!-- Main Grid: Sidebar + Editor -->
        <SkeletonPanes v-if="showSkeleton" layout="workbench" />
        <div v-else class="grid grid-cols-1 lg:grid-cols-12 gap-6">
          <!-- Script List Sidebar -->
          <div class="lg:col-span-4 space-y-4">
            <LuaScriptList :scripts="scripts" :selected-id="selectedScriptId" @select="selectScript" />

            <!-- Starter Template Quick Buttons -->
            <Card>
              <CardHeader class="pb-2">
                <CardTitle class="text-xs font-semibold text-muted-foreground">
                  Starter Templates (Spec Presets)
                </CardTitle>
              </CardHeader>
              <CardContent class="space-y-1.5">
                <Button
                  v-for="t in SCRIPT_TEMPLATES"
                  :key="t.key"
                  variant="outline"
                  size="sm"
                  class="w-full justify-start text-xs h-8 gap-2"
                  @click="loadTemplate(t.key)"
                >
                  <component :is="TEMPLATE_ICONS[t.key]?.icon" class="h-3.5 w-3.5" :class="TEMPLATE_ICONS[t.key]?.color" />
                  {{ t.label }}
                </Button>
              </CardContent>
            </Card>

            <Card>
              <CardContent class="pt-4">
                <LuaApiReferencePanel @insert="insertSnippet" />
              </CardContent>
            </Card>
          </div>

          <!-- Editor & Playground Workspace -->
          <div class="lg:col-span-8 space-y-4">
            <Card class="border-border">
              <CardHeader class="pb-3 border-b">
                <!-- Name and description on their own row, the controls below: side by side the trigger
                     select and the run buttons squeezed the name to a few letters and overflowed the page. -->
                <div class="flex flex-col gap-3 min-w-0">
                  <div class="space-y-1 min-w-0">
                    <NuxtLink
                      v-if="selectedScriptId"
                      :to="`/dashboard/scripts/${selectedScriptId}`"
                      class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground"
                      data-testid="script-open-page"
                    >Open the script's page (schedule, runs, source)</NuxtLink>
                    <Input
                      v-model="editorName"
                      placeholder="Script Name"
                      class="text-base font-semibold h-9 bg-transparent border-transparent hover:border-border focus:border-primary"
                    />
                    <Input
                      v-model="editorDesc"
                      placeholder="Brief description of rule or workflow"
                      class="text-xs text-muted-foreground h-7 bg-transparent border-transparent hover:border-border"
                    />
                  </div>

                  <!-- Who the script runs as: its last editor (saving makes it run as the viewer). -->
                  <LuaRunAsNote
                    :run-as-user-id="selectedScript?.runAsUserId"
                    :run-as-user-name="selectedScript?.runAsUserName"
                    :run-as-is-system="selectedScript?.runAsIsSystem"
                    :unsaved="!selectedScript"
                    compact
                  />
                  <p v-if="atRisk.length" class="flex items-start gap-2 text-xs text-muted-foreground" data-testid="script-grants-note">
                    <KeyRoundIcon class="size-3.5 mt-0.5 shrink-0" aria-hidden="true" />
                    <span>
                      {{ atRisk.filter(r => r.status === 'Approved').length }} access {{ atRisk.filter(r => r.status === 'Approved').length === 1 ? 'grant' : 'grants' }} in force, {{ atRisk.filter(r => r.status === 'Pending').length }} pending.
                      <span class="text-foreground">Editing the source invalidates them.</span>
                    </span>
                  </p>

                  <!-- Controls -->
                  <div class="flex flex-wrap items-center gap-2 min-w-0">
                    <label class="flex items-center gap-1.5 text-xs text-muted-foreground cursor-pointer" title="A disabled script keeps its code and schedule but does not run on its trigger">
                      <input v-model="editorIsActive" type="checkbox" class="size-3.5" data-testid="script-enabled" :disabled="selectedReadOnly" />
                      Enabled
                    </label>

                    <NativeSelect
                      v-model="editorTriggerType"
                      aria-label="Trigger"
                      data-testid="trigger-select"
                      size="sm"
                      class="w-48"
                    >
                      <option value="Manual">Manual</option>
                      <option value="TelemetryChange">Telemetry Change</option>
                      <option value="MachineStateChange">Machine State Change</option>
                      <option value="SlaPreventiveCheck">SLA Preventive Check</option>
                      <option value="UiExtension">UI Extension</option>
                      <option value="Scheduled">Scheduled</option>
                    </NativeSelect>

                    <SearchableSelect
                      v-model="testStationId"
                      aria-label="Station for the test run"
                      title="The test run passes this station as context_machine_id"
                      :options="stations.map(st => ({ id: st.id, label: st.label }))"
                      placeholder="No station"
                      clearable
                      empty-value=""
                      size="sm"
                      class="max-w-40"
                    />

                    <Button
                      size="sm"
                      variant="outline"
                      class="gap-1.5 h-8 text-xs"
                      :disabled="executing"
                      data-testid="test-run-btn"
                      @click="handleRunTest"
                    >
                      <PlayIcon class="h-3.5 w-3.5 text-emerald-400 fill-emerald-400/20" />
                      Test run
                    </Button>

                    <Button
                      size="sm"
                      variant="outline"
                      class="gap-1.5 h-8 text-xs"
                      :disabled="browserRunning"
                      data-testid="browser-run-btn"
                      title="Runs the code in your browser's read-only Lua sandbox (ctx, ui.toast, ui.badge, fmt.*)"
                      @click="handleRunInBrowser"
                    >
                      <MonitorPlayIcon class="h-3.5 w-3.5 text-sky-400" />
                      Run in browser
                    </Button>

                    <Button
                      v-if="canRunForReal"
                      size="sm"
                      variant="outline"
                      class="gap-1.5 h-8 text-xs text-amber-600"
                      :disabled="executing"
                      data-testid="run-for-real-btn"
                      title="Applies the script's writes (machines, tickets) instead of recording them"
                      @click="handleRunForReal"
                    >
                      <AlertTriangleIcon class="h-3.5 w-3.5" />
                      Run for real
                    </Button>

                    <Button
                      v-if="!selectedReadOnly"
                      size="sm"
                      class="gap-1.5 h-8 text-xs"
                      :disabled="loading"
                      @click="handleSave()"
                    >
                      <SaveIcon class="h-3.5 w-3.5" />
                      Save
                    </Button>
                    <Button
                      v-else
                      size="sm"
                      variant="outline"
                      class="gap-1.5 h-8 text-xs"
                      :disabled="loading"
                      data-testid="save-copy-btn"
                      title="A global script is read-only for your organisation; save your own copy"
                      @click="handleSave({ asCopy: true })"
                    >
                      <SaveIcon class="h-3.5 w-3.5" />
                      Save as copy
                    </Button>

                    <Button
                      v-if="selectedScriptId && !selectedReadOnly"
                      size="sm"
                      variant="ghost"
                      class="h-8 px-2 text-destructive hover:bg-destructive/10"
                      aria-label="Delete script"
                      title="Delete script"
                      @click="handleDelete"
                    >
                      <Trash2Icon class="h-4 w-4" />
                    </Button>
                  </div>
                </div>
              </CardHeader>

              <!-- Code Editor Body: syntax checked and linted in the browser as you type -->
              <CardContent class="p-0">
                <LuaCodeEditor ref="codeEditor" v-model="editorCode" />
              </CardContent>
              <div v-if="mutatingCalls.length" class="border-t px-4 py-2 text-xs text-muted-foreground flex items-center gap-2" data-testid="lua-dry-run-note">
                <AlertTriangleIcon class="h-3.5 w-3.5 shrink-0" />
                <span>Test runs are dry: {{ mutatingCalls.join(', ') }} are recorded below, not applied.</span>
              </div>
            </Card>

            <!-- Schedule & run history (trigger Scheduled) -->
            <Card v-if="showSchedule" class="border-border" data-testid="schedule-card">
              <LuaScheduleEditor
                :script-id="selectedScriptId"
                :can-edit="canRunForReal"
                :read-only="selectedReadOnly"
                :stations="stations"
                @ran="handleRan"
              />
              <div class="border-t">
                <LuaRunHistory ref="runHistory" :script-id="selectedScriptId" />
              </div>
            </Card>

            <!-- Live Sandbox Terminal & Console Output -->
            <LuaConsoleOutput :result="lastExecutionResult" :browser-result="browserResult" :executing="executing || browserRunning" />
          </div>
        </div>
      </TabsContent>
    </Tabs>
  </div>
</template>
