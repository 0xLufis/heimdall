<script setup lang="ts">
import { formatDateTime } from '~/utils/dateFormat'
import { NativeSelect } from '~/components/ui/native-select'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { priorityOptions } from '~/utils/levelOptions'
import { ref, computed, onMounted, defineAsyncComponent } from 'vue'
import { useRouter } from 'vue-router'
import { Card } from '~/components/ui/card'
import { Badge } from '~/components/ui/badge'
import { Button } from '~/components/ui/button'
import { Dialog, DialogContent, DialogHeader, DialogTitle, DialogDescription } from '~/components/ui/dialog'
import { useAlertRules } from '~/composables/useAlertRules'
import { listItemContext } from '~/utils/contextMenuActions'
import { metricChangeErrorMessage, useTelemetryMetrics } from '~/composables/useTelemetryMetrics'
import { toast } from 'vue-sonner'
import { asFetchError } from '~/utils/fetchError'
import { useFeatureFlags } from '~/composables/useFeatureFlags'
import type { AlertRule, RuleCategory, RuleOperator, AlertSeverity, AlertConditionType } from '~/types/alertRules'
import type { UserTelemetryMetric, CreateTelemetryMetricInput } from '~/types/telemetryMetrics'
import {
  Bell,
  CheckCircle2,
  Sliders,
  Play,
  Ticket,
  Plus,
  Trash2,
  Clock,
  Activity,
  Cpu,
  Flame,
  Wind,
  Zap,
  Layers,
  ChevronRight,
  Check
} from 'lucide-vue-next'

const router = useRouter()
const {
  rules,
  alerts,
  activeAlertsCount,
  criticalAlertsCount,
  enabledRulesCount,
  loadError,
  acknowledgeAlert,
  toggleRule,
  deleteRule,
  addRule,
  previewTelemetry
} = useAlertRules()

/** Backend refusals (EndpointConfigManagement for rule writes, MaintenanceOperations to acknowledge). */
const actionError = ref('')
async function runAction(action: () => Promise<unknown>) {
  actionError.value = ''
  try {
    await action()
  } catch (caught) {
    const err = asFetchError(caught)
    actionError.value = err?.data?.message || err?.statusMessage || 'The backend refused the change.'
  }
}

const {
  metrics: telemetryMetrics,
  userDefinedMetrics,
  createCustomMetric,
  deleteCustomMetric,
  fetchMetrics: fetchTelemetryMetrics
} = useTelemetryMetrics()

const { enableDebugFeatures, enableDevFeatures } = useFeatureFlags()
// The rule preview sandbox is a debug feature: dev builds only (`__HEIMDALL_DEV__`), and there only with
// HEIMDALL_ENABLE_DEBUG or HEIMDALL_ENABLE_DEV. A production build drops the component and its chunk.
const AlertRuleSandbox = __HEIMDALL_DEV__
  ? defineAsyncComponent(() => import('~/components/debug/AlertRuleSandbox.vue'))
  : null
const sandboxAllowed = computed(() => enableDebugFeatures.value || enableDevFeatures.value)

onMounted(() => {
  fetchTelemetryMetrics()
})

type SubTab = 'alerts' | 'rules' | 'metrics' | 'sandbox'
const activeSubTab = ref<SubTab>('alerts')

// Filters
const alertStatusFilter = ref<'all' | 'active' | 'acknowledged'>('active')
const ruleCategoryFilter = ref<string>('all')
const metricOriginFilter = ref<'all' | 'builtin' | 'custom'>('all')

const filteredAlerts = computed(() => {
  if (alertStatusFilter.value === 'all') return alerts.value
  return alerts.value.filter(a => a.status === alertStatusFilter.value)
})

const filteredRules = computed(() => {
  if (ruleCategoryFilter.value === 'all') return rules.value
  return rules.value.filter(r => r.category === ruleCategoryFilter.value)
})

const filteredMetricsList = computed(() => {
  if (metricOriginFilter.value === 'builtin') return telemetryMetrics.value.filter(m => !m.isUserDefined)
  if (metricOriginFilter.value === 'custom') return telemetryMetrics.value.filter(m => m.isUserDefined)
  return telemetryMetrics.value
})

// Dynamic Metric Options (Built-in + User Defined)
const metricOptions = computed(() => {
  return telemetryMetrics.value.map(m => ({
    key: m.key,
    label: m.name,
    unit: m.unit,
    category: m.category,
    defaultThreshold: m.upperTolerance !== undefined ? m.upperTolerance : m.nominalValue,
    isUserDefined: m.isUserDefined
  }))
})

// New Rule Modal State
const isAddRuleOpen = ref(false)
const newRuleForm = ref({
  name: '',
  description: '',
  conditionType: 'MetricThreshold' as AlertConditionType,
  category: 'thermal' as RuleCategory,
  targetType: 'all' as 'all' | 'machine',
  targetId: '',
  targetName: '',
  metricKey: 'motor_temp_c',
  metricLabel: 'Core Bearing Temp',
  condition: '>' as RuleOperator,
  threshold: 72.0,
  unit: '°C',
  staleAfterSeconds: 300,
  openTicketThreshold: 3,
  ticketPriority: '',
  severity: 'Warning' as AlertSeverity,
  enabled: true,
  cooldownMinutes: 5
})

// User-Defined Metric Modal State
const isAddMetricOpen = ref(false)
const newMetricForm = ref<CreateTelemetryMetricInput>({
  key: '',
  name: '',
  description: '',
  unit: '°C',
  category: 'thermal',
  sourceType: 'BeckhoffAds',
  pathOrSymbol: '',
  nominalValue: 50.0,
  upperTolerance: 75.0,
  lowerTolerance: 20.0
})

const handleMetricSelect = (targetKey: string) => {
  const found = metricOptions.value.find(m => m.key === targetKey)
  if (found) {
    newRuleForm.value.metricKey = found.key
    newRuleForm.value.metricLabel = found.label
    newRuleForm.value.unit = found.unit
    newRuleForm.value.category = found.category as RuleCategory
    newRuleForm.value.threshold = found.defaultThreshold
  }
}

const handleCreateCustomMetric = async () => {
  if (!newMetricForm.value.key || !newMetricForm.value.name) return
  try {
    await createCustomMetric({ ...newMetricForm.value })
  } catch (caught) {
    // Not saved: the dialog stays open with the refusal.
    // A 412: someone else changed the list; it has been reloaded and the user re-applies the change.
    toast.error(metricChangeErrorMessage(caught, 'The metric was not saved.'))
    return
  }
  isAddMetricOpen.value = false
  newMetricForm.value = {
    key: '',
    name: '',
    description: '',
    unit: '°C',
    category: 'thermal',
    sourceType: 'BeckhoffAds',
    pathOrSymbol: '',
    nominalValue: 50.0,
    upperTolerance: 75.0,
    lowerTolerance: 20.0
  }
}

const handleDeleteCustomMetric = async (key: string) => {
  try {
    await deleteCustomMetric(key)
  } catch (caught) {
    toast.error(metricChangeErrorMessage(caught, 'The metric was not deleted.'))
  }
}

const openCreateRuleForMetric = (m: UserTelemetryMetric) => {
  newRuleForm.value.metricKey = m.key
  newRuleForm.value.metricLabel = m.name
  newRuleForm.value.unit = m.unit
  newRuleForm.value.category = m.category as RuleCategory
  newRuleForm.value.threshold = m.upperTolerance !== undefined ? m.upperTolerance : m.nominalValue
  newRuleForm.value.name = `${m.name} Outlier Alert`
  isAddRuleOpen.value = true
}

const handleCreateRule = async () => {
  if (!newRuleForm.value.name) return
  const f = newRuleForm.value
  await runAction(async () => {
    await addRule({
      name: f.name,
      description: f.description,
      conditionType: f.conditionType,
      targetType: f.targetId ? 'machine' : 'all',
      targetId: f.targetId || undefined,
      targetName: f.targetName || undefined,
      metricKey: f.metricKey,
      metricLabel: f.metricLabel,
      condition: f.condition,
      threshold: Number(f.threshold),
      unit: f.unit,
      staleAfterSeconds: Number(f.staleAfterSeconds),
      openTicketThreshold: Number(f.openTicketThreshold),
      ticketPriority: f.ticketPriority || undefined,
      severity: f.severity,
      enabled: f.enabled,
      cooldownMinutes: Number(f.cooldownMinutes)
    })
    isAddRuleOpen.value = false
    f.name = ''
    f.description = ''
  })
}

const navigateToTickets = (ticketNumber?: string) => {
  if (ticketNumber) {
    router.push({ path: '/dashboard/tickets', query: { search: ticketNumber } })
  } else {
    router.push('/dashboard/tickets')
  }
}

const getCategoryIcon = (cat: string) => {
  switch (cat) {
    case 'thermal': return Flame
    case 'vibration': return Activity
    case 'jitter': return Zap
    case 'pneumatics': return Wind
    case 'fieldbus': return Layers
    case 'resources': return Cpu
    default: return Sliders
  }
}

const getSeverityClass = (sev: AlertSeverity) => {
  switch (sev) {
    case 'Critical': return 'bg-rose-500/15 text-rose-700 dark:text-rose-400 border-rose-500/30'
    case 'Warning': return 'bg-amber-500/15 text-amber-700 dark:text-amber-400 border-amber-500/30'
    default: return 'bg-muted text-muted-foreground border-border'
  }
}

const conditionTypeLabel = (t: AlertConditionType) =>
  t === 'TelemetryStale' ? 'Telemetry stale' : t === 'OpenTickets' ? 'Open tickets' : 'Metric threshold'

/** Right-click menu of a rule card: the card's own actions. */
function ruleContext(rule: AlertRule) {
  return listItemContext('Alert rule', { id: rule.id, name: rule.name }, [
    { id: 'toggle', label: rule.enabled ? 'Disable Rule' : 'Enable Rule', icon: 'toggle', run: () => runAction(() => toggleRule(rule.id)) },
    { id: 'delete', label: 'Delete Rule', icon: 'delete', danger: true, run: () => runAction(() => deleteRule(rule.id)) }
  ])
}
</script>

<template>
  <div class="space-y-6">
    <!-- Summary Stat Cards -->
    <div class="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-4">
      <!-- 1. Active Alerts -->
      <Card
        class="bg-card border-border text-foreground p-5 rounded-lg flex flex-col justify-between">
        <div class="flex items-center justify-between text-xs text-muted-foreground">
          <span class="font-medium">Active Rule Alerts</span>
          <Bell class="w-4 h-4 text-amber-600 dark:text-amber-400" />
        </div>
        <div class="flex items-baseline gap-3 my-3">
          <span class="text-3xl font-bold font-mono text-foreground">{{ activeAlertsCount }}</span>
          <Badge v-if="criticalAlertsCount > 0" variant="outline"
                 class="text-xs bg-rose-500/10 text-rose-700 dark:text-rose-400 border-rose-500/30">
            {{ criticalAlertsCount }} Critical
          </Badge>
          <Badge v-else variant="outline" class="text-xs bg-emerald-500/10 text-emerald-700 dark:text-emerald-400 border-emerald-500/30">
            Nominal
          </Badge>
        </div>
        <div class="text-2xs text-muted-foreground flex items-center gap-1">
          <span>{{ alerts.length }} total events recorded</span>
        </div>
      </Card>

      <!-- 2. Active Rules Catalog -->
      <Card
        class="bg-card border-border text-foreground p-5 rounded-lg flex flex-col justify-between">
        <div class="flex items-center justify-between text-xs text-muted-foreground">
          <span class="font-medium">Configured Rules</span>
          <Sliders class="w-4 h-4 text-indigo-600 dark:text-indigo-400" />
        </div>
        <div class="flex items-baseline gap-3 my-3">
          <span class="text-3xl font-bold font-mono text-foreground">{{ enabledRulesCount }}</span>
          <span class="text-xs text-muted-foreground">/ {{ rules.length }} enabled</span>
        </div>
        <div class="text-2xs text-muted-foreground flex items-center gap-1">
          <span>Stored in the backend for your organisation</span>
        </div>
      </Card>

      <!-- 3. Alert Events -->
      <Card
        class="bg-card border-border text-foreground p-5 rounded-lg flex flex-col justify-between">
        <div class="flex items-center justify-between text-xs text-muted-foreground">
          <span class="font-medium">Alert Events</span>
          <Ticket class="w-4 h-4 text-emerald-600 dark:text-emerald-400" />
        </div>
        <div class="flex items-baseline gap-3 my-3">
          <span class="text-3xl font-bold font-mono text-foreground">{{ alerts.length }}</span>
          <span class="text-xs text-muted-foreground">latest loaded</span>
        </div>
        <div class="text-xs text-indigo-600 dark:text-indigo-400 hover:underline cursor-pointer flex items-center gap-1"
             @click="navigateToTickets()">
          <span>Open tickets board</span>
          <ChevronRight class="w-3 h-3" />
        </div>
      </Card>

      <!-- 4. Evaluation Engine State -->
      <Card
        class="bg-card border-border text-foreground p-5 rounded-lg flex flex-col justify-between">
        <div class="flex items-center justify-between text-xs text-muted-foreground">
          <span class="font-medium">Rule Engine State</span>
          <span class="sr-only">Rule Engine Engine State</span>
          <Activity class="w-4 h-4 text-teal-600 dark:text-teal-400" />
        </div>
        <div class="flex items-baseline gap-3 my-3">
          <span class="text-sm font-semibold text-foreground flex items-center gap-1.5">
            <span class="size-2 rounded-full" :class="loadError ? 'bg-rose-500' : 'bg-emerald-500'"></span>
            {{ loadError ? 'Backend unavailable' : 'Evaluated by the backend' }}
          </span>
        </div>
        <div class="text-2xs text-muted-foreground flex items-center gap-1">
          <Clock class="w-3 h-3 shrink-0" />
          <span>Metric rules run on ingestion, stale / open-ticket rules in the alert sweep; new alerts arrive live.</span>
        </div>
      </Card>
    </div>

    <!-- Inner Sub-Tabs Navigation Bar -->
    <div class="flex items-center justify-between flex-wrap gap-3 pb-1 border-b border-border">
      <div class="flex items-center max-w-full overflow-x-auto bg-muted/40 p-1 rounded-lg border border-border text-xs font-medium">
        <button type="button" @click="activeSubTab = 'alerts'"
                :class="activeSubTab === 'alerts' ? 'bg-indigo-600 text-white' : 'text-muted-foreground hover:text-foreground'"
                class="px-4 py-2 rounded-lg transition-colors flex items-center gap-2 cursor-pointer">
          <Bell class="w-4 h-4" />
          <span>Active Alerts</span>
          <Badge v-if="activeAlertsCount > 0" class="text-xs px-1.5 py-0 bg-rose-500 text-white">
            {{ activeAlertsCount }}
          </Badge>
        </button>

        <button type="button" @click="activeSubTab = 'rules'"
                :class="activeSubTab === 'rules' ? 'bg-indigo-600 text-white' : 'text-muted-foreground hover:text-foreground'"
                class="px-4 py-2 rounded-lg transition-colors flex items-center gap-2 cursor-pointer">
          <Sliders class="w-4 h-4" />
          <span>Rule Catalog ({{ rules.length }})</span>
        </button>

        <button type="button" @click="activeSubTab = 'metrics'"
                :class="activeSubTab === 'metrics' ? 'bg-indigo-600 text-white' : 'text-muted-foreground hover:text-foreground'"
                class="px-4 py-2 rounded-lg transition-colors flex items-center gap-2 cursor-pointer">
          <Activity class="w-4 h-4" />
          <span>Telemetry Metrics ({{ telemetryMetrics.length }})</span>
          <Badge v-if="userDefinedMetrics.length > 0" class="text-xs px-1.5 py-0 bg-indigo-500 text-white">
            {{ userDefinedMetrics.length }} Custom
          </Badge>
        </button>

        <button v-if="AlertRuleSandbox && sandboxAllowed" type="button" @click="activeSubTab = 'sandbox'"
                :class="activeSubTab === 'sandbox' ? 'bg-indigo-600 text-white' : 'text-muted-foreground hover:text-foreground'"
                class="px-4 py-2 rounded-lg transition-colors flex items-center gap-2 cursor-pointer">
          <Play class="w-4 h-4" />
          <span>Trigger Sandbox</span>
        </button>

      </div>

      <!-- Right Action Button -->
      <div class="flex items-center gap-2">
        <Button v-if="activeSubTab === 'rules'" size="sm" @click="isAddRuleOpen = true"
                class="bg-indigo-600 hover:bg-indigo-500 text-white text-xs h-9 cursor-pointer">
          <Plus class="w-3.5 h-3.5 mr-1.5" />
          <span>Define New Rule</span>
        </Button>
        <Button v-if="activeSubTab === 'metrics'" size="sm" @click="isAddMetricOpen = true"
                class="bg-indigo-600 hover:bg-indigo-500 text-white text-xs h-9 cursor-pointer">
          <Plus class="w-3.5 h-3.5 mr-1.5" />
          <span>Register Custom Metric</span>
        </Button>
      </div>
    </div>

    <p v-if="loadError || actionError" class="text-xs text-destructive" role="alert">{{ actionError || loadError }}</p>

    <!-- ========================================== -->
    <!-- SUBTAB 1: ACTIVE ALERTS FEED -->
    <!-- ========================================== -->
    <div v-if="activeSubTab === 'alerts'" class="space-y-4">
      <div class="flex items-center justify-between text-xs text-muted-foreground">
        <div class="flex items-center gap-2">
          <span class="font-medium">Filter Status:</span>
          <button type="button" @click="alertStatusFilter = 'active'"
                  :class="alertStatusFilter === 'active' ? 'bg-card text-foreground' : 'text-muted-foreground hover:text-foreground'"
                  class="px-2.5 py-1 rounded text-2xs border border-border cursor-pointer transition-colors">
            Active ({{ alerts.filter(a => a.status === 'active').length }})
          </button>
          <button type="button" @click="alertStatusFilter = 'acknowledged'"
                  :class="alertStatusFilter === 'acknowledged' ? 'bg-card text-foreground' : 'text-muted-foreground hover:text-foreground'"
                  class="px-2.5 py-1 rounded text-2xs border border-border cursor-pointer transition-colors">
            Acknowledged ({{ alerts.filter(a => a.status === 'acknowledged').length }})
          </button>
          <button type="button" @click="alertStatusFilter = 'all'"
                  :class="alertStatusFilter === 'all' ? 'bg-card text-foreground' : 'text-muted-foreground hover:text-foreground'"
                  class="px-2.5 py-1 rounded text-2xs border border-border cursor-pointer transition-colors">
            All Events ({{ alerts.length }})
          </button>
        </div>
      </div>

      <div v-if="filteredAlerts.length === 0"
           class="p-12 text-center rounded-lg bg-muted/20 border border-border text-muted-foreground space-y-2">
        <CheckCircle2 class="w-10 h-10 text-emerald-600 dark:text-emerald-400 mx-auto" />
        <h4 class="text-sm font-semibold text-foreground">No Alerts In Current View</h4>
        <p class="text-xs">No alert in this view. The backend raises alerts when a rule fires; they appear here live.</p>
      </div>

      <div v-else class="grid grid-cols-1 gap-3">
        <div v-for="alert in filteredAlerts" :key="alert.id"
             :class="alert.status === 'active' ? 'border-l-4 border-l-rose-500 bg-card' : 'border-l-4 border-l-muted-foreground bg-muted/20 opacity-80'"
             class="p-4 rounded-lg border border-border flex flex-col md:flex-row md:items-center justify-between gap-4 transition-colors">
          <div class="space-y-1.5">
            <div class="flex items-center gap-2 flex-wrap">
              <Badge :class="getSeverityClass(alert.severity)" class="text-2xs font-semibold border">
                {{ alert.severity }}
              </Badge>
              <Badge variant="outline" class="text-2xs font-mono border-border text-muted-foreground">
                {{ alert.category }}
              </Badge>
              <NuxtLink v-if="alert.ruleId" :to="`/dashboard/analytics/alert-rules/${encodeURIComponent(alert.ruleId)}`" class="text-sm font-medium text-foreground hover:underline rounded-sm focus-visible:outline-2 focus-visible:outline-ring">{{ alert.ruleName }}</NuxtLink>
              <span v-else class="text-sm font-medium text-foreground">{{ alert.ruleName }}</span>
              <Badge
                :class="alert.status === 'active' ? 'bg-rose-500/15 text-rose-700 dark:text-rose-300 border-rose-500/30' : 'bg-muted text-muted-foreground border-border'"
                class="text-2xs border">
                {{ alert.status === 'active' ? 'ACTIVE' : 'ACKNOWLEDGED' }}
              </Badge>
            </div>

            <div class="text-xs text-muted-foreground flex items-center gap-3 flex-wrap">
              <span>Target:</span>
              <span class="font-medium text-foreground">{{ alert.targetName }}</span>
              <span class="text-muted-foreground/60">•</span>
              <template v-if="alert.measuredValue !== null">
                <span>Observed:</span>
                <span class="font-mono font-bold text-rose-600 dark:text-rose-400">{{ alert.measuredValue }} {{ alert.unit }}</span>
                <span v-if="alert.threshold !== null" class="text-muted-foreground/60">(Threshold: {{ alert.condition }} {{ alert.threshold }} {{ alert.unit }})</span>
              </template>
              <span v-if="alert.message" class="text-muted-foreground">{{ alert.message }}</span>
            </div>

            <div class="text-2xs text-muted-foreground flex items-center gap-3 flex-wrap font-mono">
              <span class="flex items-center gap-1">
                <Clock class="w-3 h-3" />
                {{ formatDateTime(alert.triggeredAt) }}
              </span>
              <span v-if="alert.acknowledgedBy" class="text-muted-foreground font-sans">
                Ack by: {{ alert.acknowledgedBy }}
              </span>
            </div>
          </div>

          <!-- Alert Actions & Ticket Jump -->
          <div class="flex items-center gap-2 shrink-0">

            <button v-if="alert.status === 'active'" type="button" @click="runAction(() => acknowledgeAlert(alert.id))"
                    class="px-3 py-1.5 rounded-lg bg-muted hover:bg-muted/80 text-foreground border border-border text-xs font-medium flex items-center gap-1 transition-colors cursor-pointer">
              <Check class="w-3.5 h-3.5 text-emerald-600 dark:text-emerald-400" />
              <span>Acknowledge</span>
            </button>
          </div>
        </div>
      </div>
    </div>

    <!-- ========================================== -->
    <!-- SUBTAB 2: CONFIGURED RULES CATALOG -->
    <!-- ========================================== -->
    <div v-else-if="activeSubTab === 'rules'" class="space-y-4">
      <!-- Category Filter Pills -->
      <div class="flex items-center gap-1.5 overflow-x-auto pb-1 text-xs">
        <span class="text-muted-foreground text-xs mr-1">Category:</span>
        <button v-for="cat in ['all', 'thermal', 'vibration', 'jitter', 'resources', 'pneumatics', 'fieldbus', 'quality', 'staleness', 'tickets']"
                :key="cat" type="button" @click="ruleCategoryFilter = cat"
                :class="ruleCategoryFilter === cat ? 'bg-indigo-600 text-white' : 'bg-card text-muted-foreground hover:text-foreground border border-border'"
                class="px-3 py-1 rounded-lg text-xs font-medium capitalize transition-colors cursor-pointer shrink-0">
          {{ cat }}
        </button>
      </div>

      <!-- Rules Grid -->
      <div class="grid grid-cols-1 md:grid-cols-2 gap-4">
        <div v-for="rule in filteredRules" :key="rule.id" v-ctx="ruleContext(rule)"
             :class="rule.enabled ? 'border-border bg-card' : 'border-border/60 bg-muted/20 opacity-60'"
             class="p-5 rounded-lg border flex flex-col justify-between space-y-4 transition-colors">
          <div class="space-y-2">
            <div class="flex items-center justify-between gap-2">
              <div class="flex items-center gap-2">
                <component :is="getCategoryIcon(rule.category)" class="w-4 h-4 text-indigo-600 dark:text-indigo-400" />
                <NuxtLink
                  :to="`/dashboard/analytics/alert-rules/${encodeURIComponent(rule.id)}`"
                  class="text-sm font-medium text-foreground hover:underline rounded-sm focus-visible:outline-2 focus-visible:outline-ring"
                  data-testid="alert-rule-open"
                >{{ rule.name }}</NuxtLink>
              </div>
              <Badge :class="getSeverityClass(rule.severity)" class="text-2xs font-mono border">
                {{ rule.severity }}
              </Badge>
            </div>

            <p class="text-xs text-muted-foreground leading-relaxed">{{ rule.description }}</p>

            <div
              class="p-2.5 rounded-lg bg-muted/30 border border-border text-xs font-mono space-y-1 text-foreground">
              <div class="flex items-center justify-between">
                <span class="text-muted-foreground">Trigger Threshold:</span>
                <span class="font-bold text-indigo-600 dark:text-indigo-300">{{ rule.metricLabel }} {{ rule.condition }} {{ rule.threshold }}
                  {{ rule.unit }}</span>
              </div>
              <div class="flex items-center justify-between">
                <span class="text-muted-foreground">Target Scope:</span>
                <span class="text-foreground">{{ rule.targetType === 'all' ? 'Entire Plant Fleet' : (rule.targetName
                  || rule.targetId) }}</span>
              </div>
              <div class="flex items-center justify-between">
                <span class="text-muted-foreground">Condition:</span>
                <span class="font-sans text-xs text-foreground">{{ conditionTypeLabel(rule.conditionType) }}{{ rule.organizationId === null ? ' · every organisation' : '' }}</span>
              </div>
              <div class="flex items-center justify-between text-2xs text-muted-foreground">
                <span>Cooldown & Triggers:</span>
                <span>{{ rule.cooldownMinutes }}m cooldown • {{ rule.triggerCount }} incidents</span>
              </div>
            </div>
          </div>

          <!-- Bottom rule actions -->
          <div class="flex items-center justify-between pt-2 border-t border-border text-xs">
            <div class="flex items-center gap-2">
              <button type="button" @click="runAction(() => toggleRule(rule.id))"
                      :class="rule.enabled ? 'bg-emerald-500/10 text-emerald-700 dark:text-emerald-300 border-emerald-500/30' : 'bg-muted text-muted-foreground border-border'"
                      class="px-2.5 py-1 rounded border text-xs font-medium cursor-pointer transition-colors">
                {{ rule.enabled ? 'Active' : 'Disabled' }}
              </button>
            </div>
            <div class="flex items-center gap-1">
              <button type="button" @click="runAction(() => deleteRule(rule.id))"
                      class="p-1.5 rounded hover:bg-rose-500/10 text-muted-foreground hover:text-rose-600 dark:hover:text-rose-400 transition-colors cursor-pointer"
                      title="Delete rule">
                <Trash2 class="w-3.5 h-3.5" />
              </button>
            </div>
          </div>
        </div>
      </div>
    </div>

    <!-- ========================================== -->
    <!-- SUBTAB: TELEMETRY METRICS REGISTRY -->
    <!-- ========================================== -->
    <div v-else-if="activeSubTab === 'metrics'" class="space-y-4">
      <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-3 text-xs text-muted-foreground">
        <div>
          <h4 class="text-sm font-semibold text-foreground flex items-center gap-2">
            <Activity class="w-4 h-4 text-indigo-600 dark:text-indigo-400" />
            <span>Industrial Telemetry Metrics Registry</span>
          </h4>
          <p class="text-xs text-muted-foreground mt-0.5">
            Configure telemetry metrics, nominal operating baselines, and tolerances. User-defined metrics dynamically
            feed the rule evaluation engine and cached timeseries trend models.
          </p>
        </div>

        <div class="flex items-center gap-2 shrink-0">
          <span class="font-medium">Filter Origin:</span>
          <button type="button" @click="metricOriginFilter = 'all'"
                  :class="metricOriginFilter === 'all' ? 'bg-card text-foreground' : 'text-muted-foreground hover:text-foreground'"
                  class="px-2.5 py-1 rounded text-2xs border border-border cursor-pointer transition-colors">
            All ({{ telemetryMetrics.length }})
          </button>
          <button type="button" @click="metricOriginFilter = 'builtin'"
                  :class="metricOriginFilter === 'builtin' ? 'bg-card text-foreground' : 'text-muted-foreground hover:text-foreground'"
                  class="px-2.5 py-1 rounded text-2xs border border-border cursor-pointer transition-colors">
            Built-in ({{ telemetryMetrics.filter(m => !m.isUserDefined).length }})
          </button>
          <button type="button" @click="metricOriginFilter = 'custom'"
                  :class="metricOriginFilter === 'custom' ? 'bg-card text-foreground' : 'text-muted-foreground hover:text-foreground'"
                  class="px-2.5 py-1 rounded text-2xs border border-border cursor-pointer transition-colors">
            User Defined ({{ userDefinedMetrics.length }})
          </button>
        </div>
      </div>

      <div class="grid grid-cols-1 md:grid-cols-2 lg:grid-cols-3 gap-4">
        <div v-for="m in filteredMetricsList" :key="m.key"
             class="p-4 rounded-lg bg-card border border-border flex flex-col justify-between gap-4 hover:border-border/80 transition-colors group">
          <div class="space-y-2">
            <div class="flex items-start justify-between gap-2">
              <div class="space-y-0.5">
                <div class="flex items-center gap-2">
                  <span class="text-sm font-semibold text-foreground group-hover:text-indigo-600 dark:group-hover:text-indigo-300 transition-colors">{{
                    m.name }}</span>
                  <Badge
                    :class="m.isUserDefined ? 'bg-indigo-500/15 text-indigo-700 dark:text-indigo-300 border-indigo-500/30' : 'bg-muted text-muted-foreground border-border'"
                    class="text-2xs border">
                    {{ m.isUserDefined ? 'User Defined' : 'Built-in' }}
                  </Badge>
                </div>
                <div class="font-mono text-2xs text-muted-foreground">{{ m.key }}</div>
              </div>
              <component :is="getCategoryIcon(m.category)" class="w-4 h-4 text-muted-foreground shrink-0 mt-1" />
            </div>

            <p class="text-xs text-muted-foreground line-clamp-2">
              {{ m.description || 'Custom industrial telemetry metric' }}
            </p>

            <div class="p-2.5 rounded-lg bg-muted/30 border border-border space-y-1.5 font-mono text-xs">
              <div class="flex items-center justify-between text-muted-foreground">
                <span>Protocol Source:</span>
                <span class="text-foreground">{{ m.sourceType }}</span>
              </div>
              <div v-if="m.pathOrSymbol" class="flex items-center justify-between text-muted-foreground">
                <span>PLC Symbol:</span>
                <span class="text-indigo-600 dark:text-indigo-400 truncate max-w-[170px]" :title="m.pathOrSymbol">{{ m.pathOrSymbol }}</span>
              </div>
              <div class="flex items-center justify-between text-muted-foreground pt-1 border-t border-border">
                <span>Nominal Value:</span>
                <span class="text-emerald-600 dark:text-emerald-400 font-bold">{{ m.nominalValue }} {{ m.unit }}</span>
              </div>
              <div class="flex items-center justify-between text-muted-foreground/70 text-xs">
                <span>Tolerances:</span>
                <span>MIN {{ m.lowerTolerance }} {{ m.unit }} • MAX {{ m.upperTolerance }} {{ m.unit }}</span>
              </div>
            </div>
          </div>

          <div class="flex items-center justify-between pt-2 border-t border-border text-xs">
            <button type="button" @click="openCreateRuleForMetric(m)"
                    class="px-2.5 py-1 rounded bg-indigo-500/10 hover:bg-indigo-500/20 text-indigo-600 dark:text-indigo-300 border border-indigo-500/30 text-xs font-medium transition-colors flex items-center gap-1.5 cursor-pointer">
              <Sliders class="w-3 h-3" />
              <span>Create Rule</span>
            </button>

            <button v-if="m.isUserDefined" type="button" @click="handleDeleteCustomMetric(m.key)"
                    class="p-1.5 rounded hover:bg-rose-500/10 text-muted-foreground hover:text-rose-600 dark:hover:text-rose-400 transition-colors cursor-pointer"
                    title="Delete custom metric">
              <Trash2 class="w-3.5 h-3.5" />
            </button>
            <span v-else class="text-xs text-muted-foreground/70 font-mono">Standard Catalog</span>
          </div>
        </div>
      </div>
    </div>

    <!-- ========================================== -->
    <!-- SUBTAB 3: TRIGGER SANDBOX & EVALUATOR -->
    <!-- ========================================== -->
    <AlertRuleSandbox v-else-if="AlertRuleSandbox && sandboxAllowed && activeSubTab === 'sandbox'" :preview="previewTelemetry" />

    <!-- CREATE RULE MODAL -->
    <Dialog :open="isAddRuleOpen" @update:open="isAddRuleOpen = $event">
      <DialogContent class="max-w-lg bg-card border-border text-foreground rounded-lg">
        <DialogHeader>
          <DialogTitle class="text-base font-semibold text-foreground flex items-center gap-2">
            <Sliders class="w-4 h-4 text-indigo-600 dark:text-indigo-400" />
            <span>Configure New Telemetry Alert Rule</span>
          </DialogTitle>
          <DialogDescription class="text-xs text-muted-foreground">
            Stored in the backend for your active organisation and evaluated on ingestion (metric) or in the alert sweep.
          </DialogDescription>
        </DialogHeader>

        <div class="space-y-3.5 py-3 text-xs">
          <div>
            <label class="block text-foreground font-medium mb-1">Rule Name</label>
            <input v-model="newRuleForm.name" type="text" placeholder="e.g., High-Voltage Test Cell Temperature Warning"
                   class="w-full bg-background border border-input rounded-lg px-3 py-1.5 text-xs text-foreground focus:outline-none focus:ring-2 focus:ring-ring" />
          </div>

          <div>
            <label class="block text-foreground font-medium mb-1">Description / Operational Context</label>
            <textarea v-model="newRuleForm.description" rows="2"
                      placeholder="Explains what failure mode this rule protects against..."
                      class="w-full bg-background border border-input rounded-lg px-3 py-1.5 text-xs text-foreground focus:outline-none focus:ring-2 focus:ring-ring"></textarea>
          </div>

          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block text-foreground font-medium mb-1">Condition Type</label>
              <SegmentedControl
                v-model="newRuleForm.conditionType"
                data-testid="rule-condition-type"
                aria-label="Condition Type"
                :options="[{ value: 'MetricThreshold', label: 'Metric threshold' }, { value: 'TelemetryStale', label: 'Telemetry stale' }, { value: 'OpenTickets', label: 'Open tickets' }]"
                block
              />
            </div>
            <div>
              <label class="block text-foreground font-medium mb-1">Station (optional)</label>
              <input v-model="newRuleForm.targetId" type="text" placeholder="Station GUID; empty = all stations"
                     class="w-full bg-background border border-input rounded-lg px-3 py-1.5 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring" />
            </div>
          </div>

          <div v-if="newRuleForm.conditionType === 'TelemetryStale'">
            <label class="block text-foreground font-medium mb-1">Silence (seconds)</label>
            <input v-model.number="newRuleForm.staleAfterSeconds" type="number" min="10"
                   class="w-full bg-background border border-input rounded-lg px-3 py-1.5 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring" />
          </div>
          <div v-else-if="newRuleForm.conditionType === 'OpenTickets'" class="grid grid-cols-2 gap-3">
            <div>
              <label class="block text-foreground font-medium mb-1">Open tickets at or above</label>
              <input v-model.number="newRuleForm.openTicketThreshold" type="number" min="1"
                     class="w-full bg-background border border-input rounded-lg px-3 py-1.5 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring" />
            </div>
            <div>
              <label class="block text-foreground font-medium mb-1">Priority (optional)</label>
              <SegmentedControl
                v-model="newRuleForm.ticketPriority"
                aria-label="Priority (optional)"
                :options="[{ value: '', label: 'Any' }, ...priorityOptions(['Critical', 'High', 'Medium', 'Low'])]"
                block
              />
            </div>
          </div>

          <div class="grid grid-cols-2 gap-3">
            <div v-if="newRuleForm.conditionType === 'MetricThreshold'">
              <label class="block text-foreground font-medium mb-1">Telemetry Metric</label>
              <SearchableSelect
                :model-value="newRuleForm.metricKey"
                @update:model-value="handleMetricSelect($event)"
                aria-label="Telemetry Metric"
                :options="metricOptions.map(m => ({ id: m.key, label: `${m.label} (${m.unit})` }))"
                size="sm"
              />
            </div>

            <div>
              <label class="block text-foreground font-medium mb-1">Severity Level</label>
              <SegmentedControl
                v-model="newRuleForm.severity"
                aria-label="Severity Level"
                :options="[{ value: 'Critical', label: 'Critical', tone: 'danger' }, { value: 'Warning', label: 'Warning', tone: 'warning' }, { value: 'Info', label: 'Info', tone: 'info' }]"
                block
              />
            </div>
          </div>

          <div v-if="newRuleForm.conditionType === 'MetricThreshold'" class="grid grid-cols-3 gap-3">
            <div>
              <label class="block text-foreground font-medium mb-1">Condition</label>
              <SegmentedControl
                v-model="newRuleForm.condition"
                aria-label="Condition"
                :options="[{ value: '>', label: '>' }, { value: '>=', label: '≥' }, { value: '<', label: '<' }, { value: '<=', label: '≤' }]"
                block
                class="font-mono"
              />
            </div>

            <div>
              <label class="block text-foreground font-medium mb-1">Threshold</label>
              <input v-model.number="newRuleForm.threshold" type="number" step="any"
                     class="w-full bg-background border border-input rounded-lg px-3 py-1.5 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring" />
            </div>

            <div>
              <label class="block text-foreground font-medium mb-1">Unit</label>
              <input v-model="newRuleForm.unit" type="text" readonly
                     class="w-full bg-muted/40 border border-input rounded-lg px-3 py-1.5 text-xs text-muted-foreground font-mono select-none" />
            </div>
          </div>

          <div>
            <label class="block text-foreground font-medium mb-1">Cooldown per station (minutes)</label>
            <input v-model.number="newRuleForm.cooldownMinutes" type="number" min="1"
                   class="w-full bg-background border border-input rounded-lg px-3 py-1.5 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring" />
          </div>
        </div>

        <div class="flex items-center justify-end gap-2 pt-2 border-t border-border">
          <Button variant="outline" size="sm" @click="isAddRuleOpen = false"
                  class="border-border bg-card text-muted-foreground hover:text-foreground text-xs cursor-pointer">
            Cancel
          </Button>
          <Button size="sm" @click="handleCreateRule" :disabled="!newRuleForm.name"
                  class="bg-indigo-600 hover:bg-indigo-500 text-white text-xs disabled:opacity-40 cursor-pointer">
            Save Alert Rule
          </Button>
        </div>
      </DialogContent>
    </Dialog>

    <!-- REGISTER CUSTOM METRIC MODAL -->
    <Dialog :open="isAddMetricOpen" @update:open="isAddMetricOpen = $event">
      <DialogContent class="max-w-lg bg-card border-border text-foreground rounded-lg">
        <DialogHeader>
          <DialogTitle class="text-base font-semibold text-foreground flex items-center gap-2">
            <Activity class="w-4 h-4 text-indigo-600 dark:text-indigo-400" />
            <span>Register User-Defined Telemetry Metric</span>
          </DialogTitle>
          <DialogDescription class="text-xs text-muted-foreground">
            Define a custom process signal from PLC, sensor terminal, or CIM host. This metric becomes immediately
            available in rules, trend charts, and cached analytics.
          </DialogDescription>
        </DialogHeader>

        <div class="space-y-3.5 py-3 text-xs">
          <div class="grid grid-cols-2 gap-3">
            <div>
              <label class="block text-foreground font-medium mb-1">Metric Key (Identifier)</label>
              <input v-model="newMetricForm.key" type="text" placeholder="e.g., coolant_flow_lpm"
                     class="w-full bg-background border border-input rounded-lg px-3 py-1.5 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring" />
            </div>
            <div>
              <label class="block text-foreground font-medium mb-1">Display Name</label>
              <input v-model="newMetricForm.name" type="text" placeholder="e.g., Chiller Coolant Flow Rate"
                     class="w-full bg-background border border-input rounded-lg px-3 py-1.5 text-xs text-foreground focus:outline-none focus:ring-2 focus:ring-ring" />
            </div>
          </div>

          <div>
            <label class="block text-foreground font-medium mb-1">Description / Functional Intent</label>
            <textarea v-model="newMetricForm.description" rows="2"
                      placeholder="Explains physical instrumentation, sensor type, and process limits..."
                      class="w-full bg-background border border-input rounded-lg px-3 py-1.5 text-xs text-foreground focus:outline-none focus:ring-2 focus:ring-ring"></textarea>
          </div>

          <div class="grid grid-cols-3 gap-3">
            <div>
              <label class="block text-foreground font-medium mb-1">Category</label>
              <NativeSelect
                v-model="newMetricForm.category"
                aria-label="Category"
                size="sm"
                block
              >
                <option value="thermal">Thermal</option>
                <option value="vibration">Vibration</option>
                <option value="jitter">Jitter</option>
                <option value="pneumatics">Pneumatics</option>
                <option value="fieldbus">Fieldbus</option>
                <option value="resources">Resources</option>
                <option value="cycle">Cycle</option>
                <option value="custom">Custom</option>
              </NativeSelect>
            </div>

            <div>
              <label class="block text-foreground font-medium mb-1">Unit of Measure</label>
              <input v-model="newMetricForm.unit" type="text" placeholder="e.g. °C, bar, L/min"
                     class="w-full bg-background border border-input rounded-lg px-3 py-1.5 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring" />
            </div>

            <div>
              <label class="block text-foreground font-medium mb-1">Source Protocol</label>
              <NativeSelect
                v-model="newMetricForm.sourceType"
                aria-label="Source Protocol"
                size="sm"
                block
              >
                <option value="BeckhoffAds">Beckhoff ADS</option>
                <option value="BeckhoffEtherCat">Beckhoff EtherCAT</option>
                <option value="OpcUaSubscription">OPC-UA Sub</option>
                <option value="SystemCim">CIM / WMI Host</option>
                <option value="ModbusTcp">Modbus TCP</option>
                <option value="TcpSocket">Raw TCP Socket</option>
              </NativeSelect>
            </div>
          </div>

          <div>
            <label class="block text-foreground font-medium mb-1">PLC Variable / Symbol Path</label>
            <input v-model="newMetricForm.pathOrSymbol" type="text"
                   placeholder="e.g., MAIN.fbCoolant.fActualFlowLpm or ns=2;s=Chiller.Flow"
                   class="w-full bg-background border border-input rounded-lg px-3 py-1.5 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring" />
          </div>

          <div class="grid grid-cols-3 gap-3 p-3 rounded-lg bg-muted/30 border border-border">
            <div>
              <label class="block text-2xs text-muted-foreground mb-1">Nominal Target</label>
              <input v-model.number="newMetricForm.nominalValue" type="number" step="any"
                     class="w-full bg-background border border-input rounded px-2.5 py-1 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring" />
            </div>
            <div>
              <label class="block text-2xs text-muted-foreground mb-1">Lower Tolerance</label>
              <input v-model.number="newMetricForm.lowerTolerance" type="number" step="any"
                     class="w-full bg-background border border-input rounded px-2.5 py-1 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring" />
            </div>
            <div>
              <label class="block text-2xs text-muted-foreground mb-1">Upper Tolerance</label>
              <input v-model.number="newMetricForm.upperTolerance" type="number" step="any"
                     class="w-full bg-background border border-input rounded px-2.5 py-1 text-xs text-foreground font-mono focus:outline-none focus:ring-2 focus:ring-ring" />
            </div>
          </div>
        </div>

        <div class="flex items-center justify-end gap-2 pt-2 border-t border-border">
          <Button variant="outline" size="sm" @click="isAddMetricOpen = false"
                  class="border-border bg-card text-muted-foreground hover:text-foreground text-xs cursor-pointer">
            Cancel
          </Button>
          <Button size="sm" @click="handleCreateCustomMetric" :disabled="!newMetricForm.key || !newMetricForm.name"
                  class="bg-indigo-600 hover:bg-indigo-500 text-white text-xs disabled:opacity-40 cursor-pointer">
            Save Telemetry Metric
          </Button>
        </div>
      </DialogContent>
    </Dialog>
  </div>
</template>
