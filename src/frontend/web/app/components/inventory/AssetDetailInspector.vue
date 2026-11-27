<script setup lang="ts">
import { formatDate, formatTime } from '~/utils/dateFormat'
import { NativeSelect } from '~/components/ui/native-select'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { ref, computed, watch } from 'vue'
import { toast } from 'vue-sonner'
import {
  X,
  Boxes,
  Cpu,
  History,
  Edit3,
  Send,
  CheckCircle2,
  MapPin,
  ShieldCheck,
  Maximize2
} from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { Input } from '~/components/ui/input'
import type { InventoryPart, InventoryAuditLog, PartAuditRecord, PartLifecycleCondition, PartOperationalState } from '~/types/inventory'
import { ledgerRowToAuditLog } from '~/utils/inventoryLedger'
import { asFetchError } from '~/utils/fetchError'
import { isSerializedItem, stockLevelLabel, stockLevelOf } from '~/utils/stockLevel'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t, tEnum, intlLocale } = useAppI18n()

const INSPECTOR_LEVEL_CLASS = {
  out_of_stock: 'text-rose-400 font-bold',
  low_stock: 'text-amber-400 font-bold',
  optimal: 'text-emerald-400',
  serialized: 'text-muted-foreground'
} as const

const props = defineProps<{
  part: InventoryPart | null
  currency: 'EUR' | 'USD' | 'HUF'
  exchangeRate: number
  machines?: Array<{ id: string; name: string }>
  costCenters?: Array<{ id: string; code: string; name: string }>
}>()

const emit = defineEmits<{
  'close': []
  'usePart': [data: any]
  'editPart': [updated: any]
  'selectStation': [stationId: string]
}>()

type InspectorTab = 'overview' | 'dispatch' | 'edit' | 'audit'
const activeTab = ref<InspectorTab>('overview')

// Format currency
const formatPrice = (val?: number) => {
  if (val === undefined || val === null || isNaN(val)) return '0 ' + props.currency
  const converted = val * (props.exchangeRate || 1.0)
  return new Intl.NumberFormat(intlLocale.value, {
    style: 'currency',
    currency: props.currency,
    maximumFractionDigits: props.currency === 'HUF' ? 0 : 2
  }).format(converted)
}

// ── Dispatch / Use Part State ───────────────────────────────────────────────
const dispatchQty = ref(1)
const dispatchCostCenter = ref('')
const dispatchMachineId = ref('')
const dispatchReason = ref(t('inventory.inspector.defaultReason'))
const dispatching = ref(false)
const dispatchSuccess = ref(false)

const maxDispatchQty = computed(() => {
  if (!props.part) return 1
  return Math.max(1, props.part.quantity || 1)
})

const dispatchQtyValid = computed(() => dispatchQty.value >= 1 && dispatchQty.value <= maxDispatchQty.value)
const machineOptions = computed(() => (props.machines ?? []).map(m => ({ id: m.id, label: `${m.name} (${m.id})` })))
const operationalOptions = computed(() => (['working', 'degraded', 'failed'] as const)
  .map(value => ({ value, label: tEnum('inventory.operationalState', value) })))
const conditionOptions = computed(() => (['new', 'used', 'donor', 'obsolete', 'scrap'] as const)
  .map(value => ({ value, label: tEnum('inventory.conditionGrade', value) })))

const handleExecuteDispatch = async () => {
  if (!props.part) return
  dispatching.value = true
  try {
    emit('usePart', {
      partId: props.part.id,
      quantity: dispatchQty.value,
      costCenter: dispatchCostCenter.value,
      machineId: dispatchMachineId.value,
      reason: dispatchReason.value,
      timestamp: new Date().toISOString()
    })
    dispatchSuccess.value = true
    toast.success(t('inventory.inspector.dispatchedToast', { count: dispatchQty.value, part: props.part.displayName || props.part.name || props.part.customIdentifier, target: dispatchCostCenter.value }))
    setTimeout(() => {
      dispatchSuccess.value = false
      activeTab.value = 'overview'
    }, 1200)
  } catch (caught) {
    const err = asFetchError(caught)
    toast.error(err?.message || t('inventory.inspector.dispatchFailed'))
  } finally {
    dispatching.value = false
  }
}

// ── Inline Edit State ──────────────────────────────────────────────────────
const editForm = ref({
  location: '',
  minQuantity: 1,
  resellPriceOverride: 0,
  operationalState: 'working' as PartOperationalState,
  condition: 'new' as PartLifecycleCondition
})
const savingEdit = ref(false)
const editSaved = ref(false)

const initEditForm = () => {
  if (!props.part) return
  editForm.value = {
    location: props.part.location || '',
    minQuantity: props.part.minQuantity ?? 1,
    resellPriceOverride: props.part.estimatedResellPriceEur ?? props.part.priceEur ?? 0,
    operationalState: props.part.operationalState || 'working',
    condition: props.part.condition || 'new'
  }
  editSaved.value = false
}

const handleSaveInlineEdit = async () => {
  if (!props.part) return
  savingEdit.value = true
  try {
    emit('editPart', {
      ...props.part,
      location: editForm.value.location,
      minQuantity: Number(editForm.value.minQuantity),
      estimatedResellPriceEur: Number(editForm.value.resellPriceOverride),
      operationalState: editForm.value.operationalState,
      condition: editForm.value.condition,
      updatedAt: new Date().toISOString()
    })
    editSaved.value = true
    toast.success(t('inventory.inspector.updatedToast', { part: props.part.displayName || props.part.name || props.part.customIdentifier }))
    setTimeout(() => {
      editSaved.value = false
      activeTab.value = 'overview'
    }, 1000)
  } catch (caught) {
    const err = asFetchError(caught)
    toast.error(err?.message || t('inventory.inspector.saveFailed'))
  } finally {
    savingEdit.value = false
  }
}

// ── Inline Audit Stream State ──────────────────────────────────────────────
const localAuditLogs = ref<InventoryAuditLog[]>([])
const loadingAudit = ref(false)

const loadAuditLogs = async () => {
  if (!props.part?.id) return
  loadingAudit.value = true
  try {
    // The backend usage ledger (GET /api/v1/inventory/{id}/usage); no invented history.
    const res = await $fetch<{ auditLog?: PartAuditRecord[] }>(`/api/inventory/parts/${encodeURIComponent(props.part.id)}/audit`)
    localAuditLogs.value = (res?.auditLog || []).map(ledgerRowToAuditLog)
  } catch {
    localAuditLogs.value = []
    toast.error(t('inventory.inspector.auditFailed'))
  } finally {
    loadingAudit.value = false
  }
}

// ── Lifecycle & Sync ───────────────────────────────────────────────────────
watch(() => props.part, (newP) => {
  if (newP) {
    dispatchQty.value = 1
    dispatchCostCenter.value = 'CC-PROD-LINE-01'
    dispatchMachineId.value = newP.stationId || ''
    dispatchSuccess.value = false
    activeTab.value = 'overview'
    initEditForm()
    loadAuditLogs()
  }
}, { immediate: true })
</script>

<template>
  <div v-if="part" class="h-full flex flex-col bg-card border-l border-border select-none animate-in slide-in-from-right-4 duration-200">
    <!-- Header: Identity & Close Button -->
    <div class="p-4 border-b border-border bg-muted/20">
      <div class="flex items-start justify-between gap-3">
        <div class="space-y-1 min-w-0">
          <div class="flex items-center gap-2">
            <Badge variant="outline" class="font-mono text-xs px-1.5 py-0 border-primary/30 text-primary bg-primary/5">
              {{ part.customIdentifier || part.id }}
            </Badge>
            <Badge
              variant="outline"
              class="text-xs capitalize px-1.5 py-0"
              :class="[
                part.condition === 'new' ? 'border-emerald-500/40 text-emerald-400 bg-emerald-500/10'
                : part.condition === 'used' ? 'border-blue-500/40 text-blue-400 bg-blue-500/10'
                  : part.condition === 'donor' ? 'border-amber-500/40 text-amber-400 bg-amber-500/10'
                    : 'border-rose-500/40 text-rose-400 bg-rose-500/10'
              ]"
            >
              {{ tEnum('inventory.condition', part.condition || 'new') }}
            </Badge>
            <span v-if="part.trackingType === 'serialized'" class="text-2xs font-mono text-muted-foreground">
              {{ t('inventory.inspector.serial', { serial: part.serialNumber || '—' }) }}
            </span>
          </div>

          <h3 class="text-base font-bold text-foreground truncate" :title="part.displayName || part.name">
            {{ part.displayName || part.name }}
          </h3>
          <p class="text-xs text-muted-foreground font-mono truncate">
            {{ typeof part.manufacturer === 'object' ? part.manufacturer?.name : part.manufacturer || t('inventory.table.defaultManufacturer') }}
          </p>
        </div>

        <div class="flex items-center gap-1 shrink-0">
          <!-- The full record page (identity, specs, dispatch, edit, audit drawers); the table view's only way there. -->
          <NuxtLink
            :to="`/dashboard/inventory/${part.id}`"
            class="p-1 rounded-lg text-muted-foreground hover:text-foreground hover:bg-muted transition-colors"
            :title="t('inventory.inspector.openRecord')"
            :aria-label="t('inventory.inspector.openRecord')"
            data-testid="inspector-open-record"
          >
            <Maximize2 class="w-4 h-4" />
          </NuxtLink>
          <button
            type="button"
            @click="emit('close')"
            class="p-1 rounded-lg text-muted-foreground hover:text-foreground hover:bg-muted transition-colors cursor-pointer"
            :title="t('inventory.inspector.close')"
          >
            <X class="w-4 h-4" />
          </button>
        </div>
      </div>

      <!-- Compact Navigation Tabs -->
      <div class="flex items-center gap-1 mt-4 p-1 bg-muted/50 rounded-lg border border-border">
        <button
          type="button"
          @click="activeTab = 'overview'"
          class="flex-1 py-1 px-2 text-xs font-semibold rounded-md transition-colors cursor-pointer flex items-center justify-center gap-1.5"
          :class="activeTab === 'overview' ? 'bg-background text-foreground font-bold' : 'text-muted-foreground hover:text-foreground'"
        >
          <Boxes class="w-3.5 h-3.5 text-primary" />
          <span>{{ t('inventory.inspector.tabSpecs') }}</span>
        </button>

        <button
          type="button"
          @click="activeTab = 'dispatch'"
          class="flex-1 py-1 px-2 text-xs font-semibold rounded-md transition-colors cursor-pointer flex items-center justify-center gap-1.5"
          :class="activeTab === 'dispatch' ? 'bg-background text-foreground font-bold' : 'text-muted-foreground hover:text-foreground'"
        >
          <Send class="w-3.5 h-3.5 text-emerald-400" />
          <span>{{ t('inventory.grid.dispatch') }}</span>
        </button>

        <button
          type="button"
          @click="activeTab = 'edit'"
          class="flex-1 py-1 px-2 text-xs font-semibold rounded-md transition-colors cursor-pointer flex items-center justify-center gap-1.5"
          :class="activeTab === 'edit' ? 'bg-background text-foreground font-bold' : 'text-muted-foreground hover:text-foreground'"
        >
          <Edit3 class="w-3.5 h-3.5 text-cyan-400" />
          <span>{{ t('inventory.inspector.tabEdit') }}</span>
        </button>

        <button
          type="button"
          @click="activeTab = 'audit'"
          class="flex-1 py-1 px-2 text-xs font-semibold rounded-md transition-colors cursor-pointer flex items-center justify-center gap-1.5"
          :class="activeTab === 'audit' ? 'bg-background text-foreground font-bold' : 'text-muted-foreground hover:text-foreground'"
        >
          <History class="w-3.5 h-3.5 text-amber-400" />
          <span>{{ t('inventory.inspector.tabAudit') }}</span>
        </button>
      </div>
    </div>

    <!-- Tab 1: Overview & Physical Node Specs -->
    <div v-if="activeTab === 'overview'" class="flex-1 overflow-y-auto p-4 space-y-4">
      <!-- Top Metrics Bento -->
      <div class="grid grid-cols-2 gap-2.5">
        <div class="p-3 rounded-lg bg-muted/30 border border-border space-y-1">
          <div class="text-2xs font-mono text-muted-foreground flex items-center justify-between">
            <span>{{ t('inventory.inspector.inStock') }}</span>
            <span :class="INSPECTOR_LEVEL_CLASS[isSerializedItem(part) ? 'serialized' : stockLevelOf(part)]">
              {{ stockLevelLabel(part) }}
            </span>
          </div>
          <div class="font-mono text-xl font-bold text-foreground">
            {{ part.quantity ?? 1 }} <span class="text-xs text-muted-foreground font-normal">{{ t('inventory.inspector.units', { count: part.quantity ?? 1 }) }}</span>
          </div>
          <div class="text-2xs text-muted-foreground">
            {{ t('inventory.inspector.thresholdMin', { count: part.minQuantity ?? 1 }) }}
          </div>
        </div>

        <div class="p-3 rounded-lg bg-muted/30 border border-border space-y-1">
          <div class="text-2xs font-mono text-muted-foreground flex items-center justify-between">
            <span>{{ t('inventory.inspector.unitValuation') }}</span>
            <span class="text-primary font-mono">{{ currency }}</span>
          </div>
          <div class="font-mono text-xl font-bold text-foreground">
            {{ formatPrice(part.estimatedResellPriceEur ?? part.priceEur) }}
          </div>
          <div class="text-2xs text-muted-foreground">
            {{ t('inventory.inspector.costBasis', { price: formatPrice(part.priceEur) }) }}
          </div>
        </div>
      </div>

      <!-- Physical Placement & Topology Link -->
      <div class="p-3 rounded-lg bg-muted/20 border border-border space-y-2">
        <h4 class="text-xs font-bold text-foreground uppercase tracking-wide flex items-center gap-1.5">
          <MapPin class="w-3.5 h-3.5 text-primary" />
          <span>{{ t('inventory.inspector.locationHeading') }}</span>
        </h4>

        <div class="grid grid-cols-2 gap-2 text-xs">
          <div>
            <span class="text-muted-foreground text-2xs block">{{ t('inventory.inspector.slot') }}</span>
            <span class="font-mono font-medium text-foreground">{{ part.location || t('inventory.table.defaultLocation') }}</span>
          </div>
          <div>
            <span class="text-muted-foreground text-2xs block">{{ t('inventory.inspector.station') }}</span>
            <button
              v-if="part.stationId"
              type="button"
              @click="emit('selectStation', part.stationId)"
              class="font-mono font-medium text-primary hover:underline text-left truncate block cursor-pointer"
            >
              {{ part.stationId }}
            </button>
            <span v-else class="text-muted-foreground italic font-mono">{{ t('inventory.inspector.unassigned') }}</span>
          </div>
        </div>
      </div>

      <!-- Technical Specifications List -->
      <div class="p-3 rounded-lg bg-muted/20 border border-border space-y-2 text-xs">
        <h4 class="text-xs font-bold text-foreground uppercase tracking-wide flex items-center gap-1.5">
          <Cpu class="w-3.5 h-3.5 text-cyan-400" />
          <span>{{ t('inventory.inspector.specsHeading') }}</span>
        </h4>

        <dl class="divide-y divide-border/60">
          <div class="py-1.5 flex justify-between">
            <dt class="text-muted-foreground">{{ t('inventory.inspector.classification') }}</dt>
            <dd class="font-mono font-semibold text-foreground">{{ tEnum('inventory.category', part.category || 'Hardware') }}</dd>
          </div>
          <div class="py-1.5 flex justify-between">
            <dt class="text-muted-foreground">{{ t('inventory.inspector.tracking') }}</dt>
            <dd class="font-mono text-foreground">{{ tEnum('inventory.tracking', part.trackingType || 'serialized') }}</dd>
          </div>
          <div class="py-1.5 flex justify-between">
            <dt class="text-muted-foreground">{{ t('inventory.inspector.operationalState') }}</dt>
            <dd class="font-mono font-semibold" :class="part.operationalState === 'working' ? 'text-emerald-400' : 'text-amber-400'">
              {{ tEnum('inventory.operationalState', part.operationalState || 'working') }}
            </dd>
          </div>
          <div class="py-1.5 flex justify-between">
            <dt class="text-muted-foreground">{{ t('inventory.inspector.owner') }}</dt>
            <dd class="font-mono text-foreground">{{ typeof part.owner === 'object' ? part.owner?.name : t('inventory.inspector.defaultOwner') }}</dd>
          </div>
          <div class="py-1.5 flex justify-between">
            <dt class="text-muted-foreground">{{ t('inventory.inspector.lastSync') }}</dt>
            <dd class="font-mono text-muted-foreground">{{ part.updatedAt ? formatDate(part.updatedAt) : '—' }}</dd>
          </div>
        </dl>
      </div>

      <!-- Fast Action Shortcut Buttons -->
      <div class="pt-2 flex gap-2">
        <Button
          size="sm"
          @click="activeTab = 'dispatch'"
          class="flex-1 bg-emerald-600 hover:bg-emerald-500 text-white font-bold text-xs gap-1.5 cursor-pointer"
        >
          <Send class="w-3.5 h-3.5" />
          <span>{{ t('inventory.actions.dispatch') }}</span>
        </Button>
        <Button
          size="sm"
          variant="outline"
          @click="activeTab = 'edit'"
          class="flex-1 text-xs gap-1.5 cursor-pointer"
        >
          <Edit3 class="w-3.5 h-3.5 text-cyan-400" />
          <span>{{ t('inventory.inspector.modify') }}</span>
        </Button>
      </div>
    </div>

    <!-- Tab 2: Inline Dispatch / Consumption (No Modal!) -->
    <div v-else-if="activeTab === 'dispatch'" class="flex-1 overflow-y-auto p-4 space-y-4">
      <div class="p-3 rounded-lg bg-emerald-950/20 border border-emerald-500/30 text-emerald-400 text-xs flex items-start gap-2">
        <ShieldCheck class="w-4 h-4 shrink-0 mt-0.5 text-emerald-400" />
        <div>
          <strong class="font-bold">{{ t('inventory.inspector.dispatchHeading') }}</strong>
          <p class="text-xs text-emerald-300/80 mt-0.5">
            {{ t('inventory.inspector.dispatchHint') }}
          </p>
        </div>
      </div>

      <div class="space-y-3 text-xs">
        <div>
          <label class="font-bold text-muted-foreground text-2xs block mb-1">
            {{ t('inventory.inspector.dispatchQty', { max: maxDispatchQty }) }}
          </label>
          <div class="flex items-center gap-2">
            <input
              v-model.number="dispatchQty"
              type="number"
              :min="1"
              :max="maxDispatchQty"
              class="w-24 bg-background border border-border rounded-lg px-3 py-2 font-mono font-bold text-foreground focus:outline-none focus:border-primary"
            />
            <span class="text-muted-foreground">{{ t('inventory.inspector.toConsume', { count: dispatchQty }) }}</span>
          </div>
        </div>

        <div>
          <label class="font-bold text-muted-foreground text-2xs block mb-1">
            {{ t('inventory.inspector.costCenter') }}
          </label>
          <NativeSelect
            v-model="dispatchCostCenter"
            :aria-label="t('inventory.inspector.costCenter')"
            size="sm"
            block
            wrapper-class="font-mono"
            class="font-mono"
          >
            <option value="CC-PROD-LINE-01">{{ t('inventory.inspector.cc1') }}</option>
            <option value="CC-PROD-LINE-02">{{ t('inventory.inspector.cc2') }}</option>
            <option value="CC-MAINT-EMERGENCY">{{ t('inventory.inspector.cc3') }}</option>
            <option value="CC-TOOLING-RND">{{ t('inventory.inspector.cc4') }}</option>
          </NativeSelect>
        </div>

        <div>
          <label class="font-bold text-muted-foreground text-2xs block mb-1">
            {{ t('inventory.inspector.targetStation') }}
          </label>
          <SearchableSelect
            v-model="dispatchMachineId"
            :aria-label="t('inventory.inspector.targetStation')"
            :options="machineOptions"
            :placeholder="t('inventory.inspector.genericPool')"
            clearable
            empty-value=""
            size="sm"
            class="font-mono"
          />
        </div>

        <div>
          <label class="font-bold text-muted-foreground text-2xs block mb-1">
            {{ t('inventory.inspector.justification') }}
          </label>
          <Input
            v-model="dispatchReason"
            :placeholder="t('inventory.inspector.justificationPlaceholder')"
            class="text-xs"
          />
        </div>
      </div>

      <div class="pt-3">
        <Button
          @click="handleExecuteDispatch"
          :disabled="dispatching || !dispatchQtyValid"
          class="w-full bg-emerald-600 hover:bg-emerald-500 text-white font-bold text-xs gap-2 cursor-pointer"
        >
          <CheckCircle2 v-if="dispatchSuccess" class="w-4 h-4 text-white" />
          <Send v-else class="w-4 h-4" />
          <span>{{ dispatchSuccess ? t('inventory.inspector.dispatched') : (dispatching ? t('common.state.saving') : t('inventory.inspector.confirmDispatch')) }}</span>
        </Button>
      </div>
    </div>

    <!-- Tab 3: Inline Quick Edit (No Modal!) -->
    <div v-else-if="activeTab === 'edit'" class="flex-1 overflow-y-auto p-4 space-y-4 text-xs">
      <div class="space-y-3">
        <div>
          <label class="font-bold text-muted-foreground text-2xs block mb-1">
            {{ t('inventory.inspector.storageBin') }}
          </label>
          <Input
            v-model="editForm.location"
            :placeholder="t('inventory.inspector.storageBinPlaceholder')"
            class="text-xs font-mono"
          />
        </div>

        <div>
          <label class="font-bold text-muted-foreground text-2xs block mb-1">
            {{ t('inventory.inspector.minThreshold') }}
          </label>
          <input
            v-model.number="editForm.minQuantity"
            type="number"
            min="0"
            class="w-full bg-background border border-border rounded-lg px-3 py-2 font-mono font-bold text-foreground focus:outline-none focus:border-primary"
          />
        </div>

        <div>
          <label class="font-bold text-muted-foreground text-2xs block mb-1">
            {{ t('inventory.inspector.resellOverride') }}
          </label>
          <input
            v-model.number="editForm.resellPriceOverride"
            type="number"
            min="0"
            step="0.01"
            class="w-full bg-background border border-border rounded-lg px-3 py-2 font-mono font-bold text-foreground focus:outline-none focus:border-primary"
          />
        </div>

        <div class="grid grid-cols-2 gap-2">
          <div>
            <label class="font-bold text-muted-foreground text-2xs block mb-1">
              {{ t('inventory.inspector.operationalState') }}
            </label>
            <SegmentedControl
              v-model="editForm.operationalState"
              :aria-label="t('inventory.inspector.operationalState')"
              :options="operationalOptions"
              block
              class="font-mono"
            />
          </div>

          <div>
            <label class="font-bold text-muted-foreground text-2xs block mb-1">
              {{ t('inventory.inspector.conditionGrade') }}
            </label>
            <SegmentedControl
              v-model="editForm.condition"
              :aria-label="t('inventory.inspector.conditionGrade')"
              :options="conditionOptions"
              block
              class="font-mono"
            />
          </div>
        </div>
      </div>

      <div class="pt-3">
        <Button
          @click="handleSaveInlineEdit"
          :disabled="savingEdit"
          class="w-full bg-primary text-primary-foreground font-bold text-xs gap-2 cursor-pointer"
        >
          <CheckCircle2 v-if="editSaved" class="w-4 h-4 text-emerald-400" />
          <Edit3 v-else class="w-4 h-4" />
          <span>{{ editSaved ? t('common.state.saved') : (savingEdit ? t('common.state.saving') : t('common.actions.save')) }}</span>
        </Button>
      </div>
    </div>

    <!-- Tab 4: Audit History Log Stream (No Modal!) -->
    <div v-else-if="activeTab === 'audit'" class="flex-1 overflow-y-auto p-4 space-y-3">
      <div class="flex items-center justify-between text-xs text-muted-foreground font-mono">
        <span>{{ t('inventory.inspector.auditHeading') }}</span>
        <span>{{ t('inventory.inspector.events', { count: localAuditLogs.length }) }}</span>
      </div>

      <div v-if="localAuditLogs.length === 0" class="text-center py-8 text-muted-foreground text-xs">
        {{ t('inventory.inspector.auditEmpty') }}
      </div>

      <div v-else class="space-y-2">
        <div
          v-for="log in localAuditLogs"
          :key="log.id"
          class="p-2.5 rounded-lg bg-muted/30 border border-border text-xs space-y-1"
        >
          <div class="flex items-center justify-between">
            <Badge variant="outline" class="text-xs font-mono px-1.5 py-0 border-primary/40 text-primary">
              {{ tEnum('inventory.auditAction', log.action) }}
            </Badge>
            <span class="text-2xs font-mono text-muted-foreground">
              {{ formatTime(log.timestamp, true) }}
            </span>
          </div>

          <p class="text-foreground text-xs font-medium">
            {{ log.details || t('inventory.inspector.quantityShift', { from: log.previousQuantity, to: log.newQuantity }) }}
          </p>

          <div class="flex items-center justify-between text-2xs text-muted-foreground font-mono pt-1 border-t border-border/40">
            <span>{{ t('inventory.inspector.by', { name: log.performedBy || t('inventory.inspector.operator') }) }}</span>
            <span v-if="log.costCenter" class="text-emerald-400">{{ log.costCenter }}</span>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>
