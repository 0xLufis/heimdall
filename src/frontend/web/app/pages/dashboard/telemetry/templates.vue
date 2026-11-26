<script setup lang="ts">
import { NativeSelect } from '~/components/ui/native-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { ref, computed, onMounted } from 'vue'
import { useFeatureFlags } from '~/composables/useFeatureFlags'
import {
  FileCode2,
  Plus,
  Play,
  Copy,
  Check,
  Download,
  Upload,
  Trash2,
  Layers,
  Sliders,
  Radio,
  RefreshCw,
  CheckCircle2,
  Code
} from 'lucide-vue-next'
import { Button } from '@/components/ui/button'
import { toast } from 'vue-sonner'
import RbacButton from '~/components/common/RbacButton.vue'
import ReadOnlyNotice from '~/components/common/ReadOnlyNotice.vue'
import { useRbacPermission, RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { usePageAccess } from '~/composables/usePageAccess'
import { Card, CardHeader, CardTitle, CardDescription, CardContent } from '@/components/ui/card'
import { Badge } from '@/components/ui/badge'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { useTelemetryTemplates } from '~/composables/useTelemetryTemplates'
import { useInitialLoad } from '~/composables/useInitialLoad'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import { Skeleton } from '~/components/ui/skeleton'
import { listItemContext } from '~/utils/contextMenuActions'
import type { TelemetryTemplate, DataPointDefinition, RecipeSourceType, DataCategory, EgressPriority, DeadbandType } from '~/types/telemetry'

definePageMeta({
  layout: 'shadcn-dashboard'
})

const {
  allTemplates,
  isSaving,
  accessDenied,
  fetchTemplates,
  addTemplate,
  updateTemplate,
  simulateEvaluation
} = useTelemetryTemplates()

// The probe preview fills the recipe with random sample values (nothing is read from a device), so it
// is a dev aid: dev builds with dev features on only.
const { enableDevFeatures } = useFeatureFlags()
// The saved templates are the backend system setting `TelemetryTemplates`: reading and changing them needs
// SystemAdministration (SystemSettingsController), as for the fleet policy on the configure page. The page used to
// check EndpointConfigManagement, so a controls engineer got an editable designer over a 403 (review r10). The edit
// buttons follow the backend's role table and also lock when the server refused the read (the real answer wins).
const { canAdministerSystem } = useRbacPermission()
const canEditTemplates = computed(() => canAdministerSystem.value && !accessDenied.value)
const { denied: editDenied } = usePageAccess(canEditTemplates)
const editDeniedMessage = computed(() => accessDenied.value
  ? `The server refused the saved telemetry templates: they are a system setting. ${RBAC_TOOLTIPS.SYSTEM_GOVERNANCE} Only the built-in recipes are shown, read only.`
  : `Telemetry templates are a system setting. ${RBAC_TOOLTIPS.SYSTEM_GOVERNANCE}`)
const simulatorAvailable = computed(() => __HEIMDALL_DEV__ && enableDevFeatures.value)

const selectedTemplateId = ref<string>('tpl-motion-beckhoff-01')
const copied = ref(false)
const activeTab = ref<'designer' | 'json' | 'simulator'>('designer')
const simulationOutput = ref<any | null>(null)
const isSimulating = ref(false)
const saveSuccess = ref(false)

// Active working template in editor
const editorForm = ref<TelemetryTemplate>({
  recipeId: '',
  version: '1.0.0',
  name: '',
  description: '',
  targetSelector: {
    osPlatform: 'All',
    controllerRoles: ['GeneralIPC'],
    tags: {}
  },
  security: {
    keyId: 'pki-key-01',
    algorithm: 'RSA_PSS_SHA256',
    signPayload: true
  },
  dataPoints: []
})

function loadTemplateIntoEditor(template: TelemetryTemplate) {
  selectedTemplateId.value = template.recipeId
  editorForm.value = JSON.parse(JSON.stringify(template))
  simulationOutput.value = null
}

// Catalogue and workspace show skeletons in the server render and until the first load settles: the
// stored custom templates join the built-in ones and the editor opens the first of them afterwards.
const { showSkeleton, track: trackInitialLoad } = useInitialLoad()

onMounted(async () => {
  await trackInitialLoad(fetchTemplates())
  const firstTemplate = allTemplates.value[0]
  if (firstTemplate) {
    loadTemplateIntoEditor(firstTemplate)
  }
})

const availableSourceTypes: { label: string; value: RecipeSourceType }[] = [
  { label: 'Beckhoff ADS (TwinCAT Real-Time)', value: 'BeckhoffAds' },
  { label: 'Beckhoff EtherCAT Diagnostics', value: 'BeckhoffEtherCat' },
  { label: 'System CIM / WMI Performance', value: 'SystemCim' },
  { label: 'System Process Deep Inspection', value: 'SystemProcess' },
  { label: 'System Disk & Drive Geometry', value: 'SystemDisk' },
  { label: 'OPC UA Northbound Subscription', value: 'OpcUaSubscription' },
  { label: 'Modbus TCP Register Block', value: 'ModbusTcp' },
  { label: 'Raw TCP Streaming Socket', value: 'TcpSocket' }
]

const availableCategories: { label: string; value: DataCategory }[] = [
  { label: 'Scalar Value', value: 'Scalar' },
  { label: 'Metric Series', value: 'Metric' },
  { label: 'Device State Enum', value: 'DeviceState' },
  { label: 'Structured Map', value: 'Map' },
  { label: 'Array / List', value: 'List' },
  { label: 'Nested Object Tree', value: 'NestedObject' }
]

const availablePriorities: { label: string; value: EgressPriority }[] = [
  { label: 'P0 - Critical Alarm (Immediate)', value: 'P0_CriticalAlarm' },
  { label: 'P1 - High Operational (Bandwidth Guaranteed)', value: 'P1_HighOperational' },
  { label: 'P2 - Medium Metrics (Token Bucket Throttle)', value: 'P2_MediumMetrics' },
  { label: 'P3 - Low Inventory (Opportunistic)', value: 'P3_LowInventory' }
]

const availableDeadbands: { label: string; value: DeadbandType }[] = [
  { label: 'None (Stream All Values)', value: 'None' },
  { label: 'Percentage Change (% Delta)', value: 'Percentage' },
  { label: 'Absolute Difference (Delta Units)', value: 'Absolute' },
  { label: 'State Change Only (Boolean / Enum)', value: 'StateChangeOnly' }
]

/** Right-click menu of a recipe card. */
function templateContext(template: TelemetryTemplate) {
  return listItemContext('Telemetry recipe', { id: template.recipeId, name: template.name, code: `${template.recipeId}@${template.version}` }, [
    { id: 'edit', label: 'Open in Editor', icon: 'edit', run: () => loadTemplateIntoEditor(template) }
  ])
}

function addProbe() {
  const newProbe: DataPointDefinition = {
    pointId: `dp-probe-${Date.now()}`,
    name: 'New Telemetry Probe',
    description: 'Monitors target runtime signal',
    sourceType: 'SystemCim',
    dataCategory: 'Metric',
    egressPriority: 'P2_MediumMetrics',
    schedule: { strategy: 'Periodic', intervalMs: 5000 },
    deadband: { deadbandType: 'Percentage', deadbandValue: 1.0 },
    pathOrSymbol: 'Custom.Signal'
  }
  editorForm.value.dataPoints.push(newProbe)
}

function removeProbe(index: number) {
  editorForm.value.dataPoints.splice(index, 1)
}

async function handleSave() {
  saveSuccess.value = false
  if (editorForm.value.isBuiltin) {
    // Clone built-in into custom
    const created = await addTemplate({
      ...editorForm.value,
      name: `${editorForm.value.name} (Custom)`
    })
    selectedTemplateId.value = created.recipeId
    editorForm.value = JSON.parse(JSON.stringify(created))
  } else if (editorForm.value.recipeId) {
    await updateTemplate(editorForm.value.recipeId, editorForm.value)
  } else {
    const created = await addTemplate(editorForm.value)
    selectedTemplateId.value = created.recipeId
    editorForm.value = JSON.parse(JSON.stringify(created))
  }
  saveSuccess.value = true
  setTimeout(() => { saveSuccess.value = false }, 3000)
}

function handleCreateNew() {
  const fresh: TelemetryTemplate = {
    recipeId: '',
    version: '1.0.0',
    name: 'New Custom Telemetry Template',
    description: 'Custom industrial telemetry profile',
    targetSelector: {
      osPlatform: 'All',
      controllerRoles: ['GeneralIPC'],
      tags: { Line: 'Line-1' }
    },
    security: {
      keyId: 'pki-custom-key',
      algorithm: 'RSA_PSS_SHA256',
      signPayload: true
    },
    dataPoints: [
      {
        pointId: 'dp-cpu-metric',
        name: 'CPU Utilization',
        sourceType: 'SystemCim',
        dataCategory: 'Metric',
        egressPriority: 'P2_MediumMetrics',
        schedule: { strategy: 'Periodic', intervalMs: 5000 },
        deadband: { deadbandType: 'Percentage', deadbandValue: 2.0 },
        pathOrSymbol: 'Processor.Load'
      }
    ]
  }
  editorForm.value = fresh
  selectedTemplateId.value = ''
  simulationOutput.value = null
  activeTab.value = 'designer'
}

function runSimulation() {
  if (!simulatorAvailable.value) return
  isSimulating.value = true
  setTimeout(() => {
    simulationOutput.value = simulateEvaluation(editorForm.value)
    isSimulating.value = false
  }, 400)
}

function copyJson() {
  const jsonStr = JSON.stringify(editorForm.value, null, 2)
  navigator.clipboard.writeText(jsonStr)
  copied.value = true
  setTimeout(() => { copied.value = false }, 2000)
}

function exportJson() {
  const jsonStr = JSON.stringify(editorForm.value, null, 2)
  const blob = new Blob([jsonStr], { type: 'application/json' })
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = `${editorForm.value.name.toLowerCase().replace(/\s+/g, '_')}_recipe.json`
  a.click()
  URL.revokeObjectURL(url)
}

function handleImportJson(event: Event) {
  const file = (event.target as HTMLInputElement).files?.[0]
  if (!file) return
  const reader = new FileReader()
  reader.onload = async (e) => {
    try {
      const parsed = JSON.parse(e.target?.result as string)
      if (parsed && parsed.name && Array.isArray(parsed.dataPoints)) {
        const created = await addTemplate({
          ...parsed,
          name: `${parsed.name} (Imported)`
        })
        loadTemplateIntoEditor(created)
        toast.success(`Imported template: ${created.name}`)
      }
    } catch (err) {
      toast.error('Invalid JSON template file. Please check syntax.')
    }
  }
  reader.readAsText(file)
}
</script>

<template>
  <div class="space-y-6 animate-in fade-in duration-300">
    <!-- Header Section -->
    <div class="flex flex-col lg:flex-row lg:items-center justify-between gap-4 pb-2 border-b border-border">
      <div>
        <div class="flex items-center gap-3">
          <FileCode2 class="size-6 shrink-0 text-muted-foreground" />
          <div>
            <h1 class="text-2xl font-bold tracking-tight text-foreground">
              Telemetry templates
            </h1>
            <p class="text-sm text-muted-foreground mt-0.5">
              Data point recipes, sampling schedules and deadband filters, with a payload preview.
            </p>
          </div>
        </div>
      </div>

      <!-- Action Buttons -->
      <div class="flex flex-wrap items-center gap-2.5 shrink-0">
        <label v-if="!editDenied" class="cursor-pointer">
          <input type="file" accept=".json" class="hidden" @change="handleImportJson" />
          <Button variant="outline" size="sm" class="border-border bg-card text-foreground hover:bg-muted rounded-lg text-xs font-medium h-8 px-3">
            <Upload class="size-3.5 mr-1.5 text-muted-foreground" />
            Import JSON
          </Button>
        </label>

        <Button variant="outline" size="sm" @click="exportJson" class="border-border bg-card text-foreground hover:bg-muted rounded-lg text-xs font-medium h-8 px-3">
          <Download class="size-3.5 mr-1.5 text-muted-foreground" />
          Export
        </Button>

        <RbacButton :has-permission="canEditTemplates" :tooltip="editDeniedMessage" size="sm" @click="handleCreateNew" class="bg-indigo-600 hover:bg-indigo-700 text-white rounded-lg text-xs font-medium h-8 px-3.5 transition-colors border-0">
          <Plus class="size-3.5 mr-1.5" />
          New Template
        </RbacButton>
      </div>
    </div>

    <ReadOnlyNotice v-if="editDenied" :message="editDeniedMessage" data-testid="telemetry-templates-read-only" />

    <template v-if="showSkeleton">
      <SkeletonCardGrid :count="3" grid-class="grid-cols-1 md:grid-cols-2 lg:grid-cols-3 gap-4" card-class="h-44" data-testid="telemetry-templates-skeleton" />
      <div class="rounded-lg border border-border bg-card p-5 space-y-4" role="status" aria-busy="true">
        <span class="sr-only">Loading telemetry templates...</span>
        <div class="flex items-center justify-between gap-4">
          <Skeleton class="h-6 w-64 max-w-[60%]" />
          <Skeleton class="h-9 w-72 max-w-[35%]" />
        </div>
        <Skeleton class="h-96 w-full" />
      </div>
    </template>
    <template v-else>
      <!-- Template Catalog Grid / Selector -->
      <div class="grid grid-cols-1 md:grid-cols-2 lg:grid-cols-3 gap-4">
        <Card
          v-for="tpl in allTemplates"
          :key="tpl.recipeId"
          v-ctx="templateContext(tpl)"
          @click="loadTemplateIntoEditor(tpl)"
          class="cursor-pointer border rounded-lg transition-colors duration-200"
          :class="selectedTemplateId === tpl.recipeId
            ? 'bg-indigo-500/10 border-indigo-500/50'
            : 'bg-card border-border hover:border-border/80 hover:bg-muted/40'"
        >
          <CardHeader class="p-4 sm:p-5 pb-2">
            <div class="flex items-start justify-between gap-3">
              <div>
                <div class="flex items-center gap-2">
                  <Badge
                    variant="outline"
                    class="text-xs font-medium px-2 py-0.5 rounded-md"
                    :class="tpl.isBuiltin ? 'border-indigo-500/30 text-indigo-600 dark:text-indigo-400 bg-indigo-500/10' : 'border-border text-muted-foreground bg-muted'"
                  >
                    {{ tpl.isBuiltin ? 'Built-in Standard' : 'Custom Recipe' }}
                  </Badge>
                  <span class="text-xs font-mono text-muted-foreground">v{{ tpl.version }}</span>
                </div>
                <CardTitle class="text-sm font-semibold text-foreground mt-1.5 line-clamp-1" :title="tpl.name">
                  {{ tpl.name }}
                </CardTitle>
              </div>
              <div class="size-7 rounded-lg bg-muted border border-border flex items-center justify-center shrink-0">
                <Radio class="size-3.5" :class="selectedTemplateId === tpl.recipeId ? 'text-indigo-600 dark:text-indigo-400' : 'text-muted-foreground'" />
              </div>
            </div>
            <CardDescription class="text-xs text-muted-foreground mt-1 line-clamp-2">
              {{ tpl.description || 'No description provided' }}
            </CardDescription>
          </CardHeader>
          <CardContent class="p-4 sm:p-5 pt-0">
            <div class="flex items-center justify-between text-xs font-mono text-muted-foreground pt-2.5 border-t border-border/80 mt-2">
              <span class="flex items-center gap-1.5 text-muted-foreground">
                <Layers class="size-3 text-indigo-600 dark:text-indigo-400" />
                {{ tpl.dataPoints.length }} {{ tpl.dataPoints.length === 1 ? 'probe' : 'probes' }}
              </span>
              <span class="text-muted-foreground">
                OS: {{ tpl.targetSelector.osPlatform }}
              </span>
            </div>
          </CardContent>
        </Card>
      </div>

      <!-- Main Workspace: Split Tabs for Designer, JSON Recipe, and Live Simulator -->
      <Card class="bg-card border-border rounded-lg">
        <CardHeader class="p-4 sm:p-5 border-b border-border flex flex-col sm:flex-row sm:items-center justify-between gap-4">
          <div class="flex items-center gap-3 min-w-0">
            <div class="bg-muted/60 p-1 rounded-lg border border-border flex flex-wrap gap-1">
              <Button
                variant="ghost"
                size="sm"
                @click="activeTab = 'designer'"
                :class="activeTab === 'designer' ? 'bg-indigo-600 text-white' : 'text-muted-foreground hover:text-foreground'"
                :aria-pressed="activeTab === 'designer'"
                class="rounded-md text-xs font-medium px-2 sm:px-3 h-8"
              >
                <Sliders class="size-3.5 mr-1.5" />
                Recipe Designer
              </Button>
              <Button
                variant="ghost"
                size="sm"
                @click="activeTab = 'json'"
                :class="activeTab === 'json' ? 'bg-indigo-600 text-white' : 'text-muted-foreground hover:text-foreground'"
                :aria-pressed="activeTab === 'json'"
                class="rounded-md text-xs font-medium px-2 sm:px-3 h-8"
              >
                <Code class="size-3.5 mr-1.5" />
                JSON Schema
              </Button>
              <Button
                v-if="simulatorAvailable"
                variant="ghost"
                size="sm"
                data-testid="template-simulator-tab"
                @click="activeTab = 'simulator'; if (!simulationOutput) runSimulation()"
                :class="activeTab === 'simulator' ? 'bg-indigo-600 text-white' : 'text-muted-foreground hover:text-foreground'"
                :aria-pressed="activeTab === 'simulator'"
                class="rounded-md text-xs font-medium px-2 sm:px-3 h-8"
              >
                <Play class="size-3.5 mr-1.5" />
                Live Simulator
              </Button>
            </div>
          </div>

          <div class="flex items-center gap-2">
            <span v-if="saveSuccess" class="text-xs text-emerald-600 dark:text-emerald-400 font-medium flex items-center gap-1">
              <CheckCircle2 class="size-4" /> Saved
            </span>
            <RbacButton
              :has-permission="canEditTemplates"
              :tooltip="editDeniedMessage"
              size="sm"
              @click="handleSave"
              :disabled="isSaving"
              class="bg-emerald-600 hover:bg-emerald-700 text-white rounded-lg text-xs font-medium h-8 px-3.5 border-0"
            >
              <Check class="size-3.5 mr-1.5" />
              Save Recipe
            </RbacButton>
          </div>
        </CardHeader>

        <CardContent class="p-5 sm:p-6">
          <!-- TAB 1: DESIGNER -->
          <div v-if="activeTab === 'designer'" class="space-y-6">
            <!-- Metadata Form -->
            <div class="grid grid-cols-1 md:grid-cols-3 gap-4 p-4 rounded-lg bg-muted/30 border border-border">
              <div class="space-y-1.5 md:col-span-2">
                <Label class="text-xs font-medium text-muted-foreground">Recipe Name</Label>
                <Input aria-label="Recipe Name" v-model="editorForm.name" class="bg-background border-border text-foreground text-xs font-semibold h-9 rounded-lg" />
              </div>
              <div class="space-y-1.5">
                <Label class="text-xs font-medium text-muted-foreground">Recipe Version</Label>
                <Input aria-label="Recipe Version" v-model="editorForm.version" class="bg-background border-border text-foreground font-mono text-xs h-9 rounded-lg" />
              </div>
              <div class="space-y-1.5 md:col-span-2">
                <Label class="text-xs font-medium text-muted-foreground">Description</Label>
                <Input aria-label="Description" v-model="editorForm.description" class="bg-background border-border text-foreground text-xs h-9 rounded-lg" />
              </div>
              <div class="space-y-1.5">
                <Label class="text-xs font-medium text-muted-foreground">Target OS Platform</Label>
                <SegmentedControl
                  v-model="editorForm.targetSelector.osPlatform"
                  aria-label="Target OS Platform"
                  :options="[{ value: 'All', label: 'All platforms' }, { value: 'Windows', label: 'Windows' }, { value: 'Linux', label: 'Linux' }]"
                  block
                />
              </div>
            </div>

            <!-- Data Points Probes Table -->
            <div class="space-y-3">
              <div class="flex items-center justify-between">
                <div>
                  <h3 class="text-sm font-semibold text-foreground">
                    Configured Probes ({{ editorForm.dataPoints.length }})
                  </h3>
                  <p class="text-xs text-muted-foreground mt-0.5">
                    Signal drivers, sampling strategies, and bandwidth deadbands
                  </p>
                </div>
                <RbacButton :has-permission="canEditTemplates" :tooltip="editDeniedMessage" size="sm" @click="addProbe" class="bg-indigo-600 hover:bg-indigo-700 text-white rounded-lg text-xs font-medium h-8 px-3 border-0">
                  <Plus class="size-3.5 mr-1" />
                  Add Probe
                </RbacButton>
              </div>

              <div class="space-y-3">
                <div
                  v-for="(dp, idx) in editorForm.dataPoints"
                  :key="dp.pointId || idx"
                  class="p-3.5 rounded-lg bg-muted/30 border border-border hover:border-border/80 transition-colors space-y-3"
                >
                  <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-3">
                    <div class="flex flex-wrap items-center gap-2.5 flex-1">
                      <span class="size-6 rounded-md bg-indigo-500/10 border border-indigo-500/20 text-indigo-600 dark:text-indigo-400 flex items-center justify-center text-xs font-mono font-medium">
                        {{ idx + 1 }}
                      </span>
                      <Input v-model="dp.name" placeholder="Probe Name" :aria-label="`Probe ${idx + 1} name`" class="bg-background border-border text-foreground font-medium h-8 w-56 text-xs rounded-md" />
                      <Input v-model="dp.pathOrSymbol" placeholder="Path / Symbol / WMI Query" :aria-label="`Probe ${idx + 1} path, symbol or WMI query`" class="bg-background border-border text-foreground font-mono text-xs h-8 flex-1 min-w-[200px] rounded-md" />
                    </div>
                    <Button variant="ghost" size="icon" :aria-label="`Remove probe ${idx + 1}`" :title="`Remove probe ${idx + 1}`" @click="removeProbe(idx)" class="text-muted-foreground hover:text-rose-600 dark:hover:text-rose-400 hover:bg-rose-500/10 h-7 w-7 rounded-md">
                      <Trash2 class="size-3.5" />
                    </Button>
                  </div>

                  <div class="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-2.5 pt-2.5 border-t border-border/80 text-xs">
                    <div>
                      <label class="text-xs font-medium text-muted-foreground">Driver / Source</label>
                      <NativeSelect
                        v-model="dp.sourceType"
                        aria-label="Driver / Source"
                        size="xs"
                        block
                        wrapper-class="mt-1"
                      >
                        <option v-for="opt in availableSourceTypes" :key="opt.value" :value="opt.value">{{ opt.label }}</option>
                      </NativeSelect>
                    </div>
                    <div>
                      <label class="text-xs font-medium text-muted-foreground">Data Category</label>
                      <NativeSelect
                        v-model="dp.dataCategory"
                        aria-label="Data Category"
                        size="xs"
                        block
                        wrapper-class="mt-1"
                      >
                        <option v-for="opt in availableCategories" :key="opt.value" :value="opt.value">{{ opt.label }}</option>
                      </NativeSelect>
                    </div>
                    <div>
                      <label class="text-xs font-medium text-muted-foreground">Deadband Filtering</label>
                      <div class="flex items-center gap-1.5 mt-1">
                        <NativeSelect
                          v-model="dp.deadband.deadbandType"
                          aria-label="Deadband Filtering"
                          size="xs"
                          block
                          wrapper-class="flex-1"
                        >
                          <option v-for="opt in availableDeadbands" :key="opt.value" :value="opt.value">{{ opt.label }}</option>
                        </NativeSelect>
                        <Input
                          v-if="dp.deadband.deadbandType === 'Percentage' || dp.deadband.deadbandType === 'Absolute'"
                          v-model.number="dp.deadband.deadbandValue"
                          aria-label="Deadband value"
                          type="number"
                          step="0.1"
                          class="h-8 w-16 bg-background border-border text-foreground text-xs text-center rounded-md"
                        />
                      </div>
                    </div>
                    <div>
                      <label class="text-xs font-medium text-muted-foreground">Egress Priority</label>
                      <NativeSelect
                        v-model="dp.egressPriority"
                        aria-label="Egress Priority"
                        size="xs"
                        block
                        wrapper-class="mt-1"
                      >
                        <option v-for="opt in availablePriorities" :key="opt.value" :value="opt.value">{{ opt.label }}</option>
                      </NativeSelect>
                    </div>
                  </div>
                </div>
              </div>
            </div>
          </div>

          <!-- TAB 2: JSON SCHEMA -->
          <div v-if="activeTab === 'json'" class="space-y-3">
            <div class="flex items-center justify-between">
              <span class="text-xs text-muted-foreground font-mono">Template definition (JSON)</span>
              <Button size="sm" variant="outline" @click="copyJson" class="h-8 border-border bg-card hover:bg-muted text-xs font-medium text-foreground rounded-lg">
                <Check v-if="copied" class="size-3.5 mr-1 text-emerald-600 dark:text-emerald-400" />
                <Copy v-else class="size-3.5 mr-1 text-muted-foreground" />
                {{ copied ? 'Copied' : 'Copy JSON' }}
              </Button>
            </div>
            <pre class="p-4 rounded-lg bg-background border border-border font-mono text-xs text-indigo-600 dark:text-indigo-300 overflow-x-auto max-h-[550px]">{{ JSON.stringify(editorForm, null, 2) }}</pre>
          </div>

          <!-- TAB 3: LIVE SIMULATOR -->
          <div v-if="simulatorAvailable && activeTab === 'simulator'" class="space-y-4">
            <div class="flex flex-col sm:flex-row sm:items-center justify-between p-3.5 rounded-lg bg-muted/30 border border-border gap-3">
              <div>
                <h4 class="text-sm font-semibold text-foreground">Telemetry Simulation Engine</h4>
                <p class="text-xs text-muted-foreground mt-0.5">Simulation (dev only): fills the recipe's probes with random sample values. Nothing is read from a device.</p>
              </div>
              <Button size="sm" @click="runSimulation" :disabled="isSimulating" class="bg-indigo-600 hover:bg-indigo-700 text-white rounded-lg text-xs font-medium h-8 px-3.5 border-0">
                <RefreshCw class="size-3.5 mr-1.5" :class="{ 'animate-spin': isSimulating }" />
                Run Probe Simulation
              </Button>
            </div>

            <div v-if="simulationOutput" class="space-y-4">
              <div class="grid grid-cols-1 sm:grid-cols-3 gap-3">
                <div class="p-3.5 rounded-lg bg-muted/30 border border-border">
                  <span class="text-xs font-medium text-muted-foreground">Probes Evaluated</span>
                  <div class="text-xl font-mono font-semibold text-foreground mt-0.5">{{ simulationOutput.probesExecuted }}</div>
                </div>
                <div class="p-3.5 rounded-lg bg-muted/30 border border-border">
                  <span class="text-xs font-medium text-muted-foreground">Target Platform</span>
                  <div class="text-xl font-mono font-semibold text-indigo-600 dark:text-indigo-400 mt-0.5">{{ simulationOutput.targetPlatform }}</div>
                </div>
                <div class="p-3.5 rounded-lg bg-muted/30 border border-border">
                  <span class="text-xs font-medium text-muted-foreground">Timestamp</span>
                  <div class="text-xs font-mono font-medium text-foreground mt-1.5">{{ simulationOutput.evaluatedAt }}</div>
                </div>
              </div>

              <div class="p-4 rounded-lg bg-background border border-border">
                <span class="text-xs font-medium text-muted-foreground">Simulated payload (random sample values, not device data):</span>
                <pre class="mt-2 font-mono text-xs text-emerald-600 dark:text-emerald-400 overflow-x-auto max-h-[400px]">{{ JSON.stringify(simulationOutput.payload, null, 2) }}</pre>
              </div>
            </div>
          </div>
        </CardContent>
      </Card>
    </template>
  </div>
</template>
