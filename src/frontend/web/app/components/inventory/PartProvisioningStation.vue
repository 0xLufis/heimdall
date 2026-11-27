<script setup lang="ts">
import { SearchableSelect } from '~/components/ui/searchable-select'
import { ref, computed, watch } from 'vue'
import {
  Wrench,
  Search,
  PackageCheck,
  QrCode,
  AlertTriangle,
  CheckCircle2,
  Building,
  FolderGit2,
  Layers,
  User,
  Hash,
  FileText,
  Cpu,
  ArrowRight,
  Printer,
  Check
} from 'lucide-vue-next'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import type { InventoryPart, PartUsageCostCenter, PartAuditRecord } from '~/types/inventory'
import { usePartsInventory } from '~/composables/usePartsInventory'
import { fetchErrorMessage } from '~/utils/fetchError'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
// i18n-allow: Tesla, Mod, Audi, e-tron
const { t, tEnum } = useAppI18n()

const props = defineProps<{
  parts: InventoryPart[]
  preselectedPartId?: string
}>()

const emit = defineEmits<{
  (e: 'partProvisioned', record: PartAuditRecord): void
  (e: 'scanRequested'): void
}>()

const { usePart, serializeOnUse, indexedFields, fetchIndexedFields, formatCurrency, fetchParts } = usePartsInventory()

// State
const searchQuery = ref('')
const selectedTrackingFilter = ref<'all' | 'serialized' | 'bulk'>('bulk')
const selectedPart = ref<InventoryPart | null>(null)
const quantityToUse = ref(1)

// Pagination State (Scalable Catalog)
const currentPage = ref(1)
const pageSize = ref(8)

// Serialize on Use state
const isSerializeOnUse = ref(false)
const targetMachineId = ref('')
const justification = ref('')
const serialNumber = ref('')
/** Identifier of the unit split off by serialize-on-use; empty keeps the backend's default. */
const unitIdentifier = ref('')
/** A bulk part logged from a template: the backend numbers the unit from the template when this stays empty. */
const unitIdentifierPlaceholder = computed(() => selectedPart.value?.templateUuid
  ? t('inventory.provisioning.unitIdTemplate')
  : t('inventory.provisioning.unitIdDefault', { id: selectedPart.value?.customIdentifier || t('inventory.provisioning.bulkId') }))
const wbsElement = ref('')

// Cost Center Fields (Strict OR relation: at least one of prodLine, project, department)
const prodLine = ref('')
const project = ref('')
const department = ref('')
const technician = ref('')
const ticketNumber = ref('')
const notes = ref('')

const isSubmitting = ref(false)
const errorMessage = ref<string | null>(null)
const lastAuditRecord = ref<PartAuditRecord | null>(null)
const showSuccessBanner = ref(false)

const selectPart = (part: InventoryPart) => {
  selectedPart.value = part
  quantityToUse.value = 1
  isSerializeOnUse.value = Boolean(part.serializeOnUse)
  targetMachineId.value = part.linkedMachineId || ''
  justification.value = ''
  serialNumber.value = `SN-${Date.now().toString().slice(-6)}`
  unitIdentifier.value = ''
  wbsElement.value = ''
  errorMessage.value = null
  showSuccessBanner.value = false
  lastAuditRecord.value = null
  fetchIndexedFields()
}

// Reset page when search or tracking filter changes
watch([searchQuery, selectedTrackingFilter], () => {
  currentPage.value = 1
})

// Initialize or react to preselectedPartId
watch(() => props.preselectedPartId, (id) => {
  if (id) {
    const found = props.parts.find(p => p.id === id)
    if (found) selectPart(found)
  }
}, { immediate: true })

// Filtered parts catalog
const filteredCatalog = computed(() => {
  let list = props.parts.filter(p => p.condition !== 'scrap')

  if (selectedTrackingFilter.value !== 'all') {
    list = list.filter(p => p.trackingType === selectedTrackingFilter.value)
  }

  if (searchQuery.value.trim()) {
    const q = searchQuery.value.toLowerCase().trim()
    list = list.filter(p =>
      p.name.toLowerCase().includes(q) ||
      p.customIdentifier.toLowerCase().includes(q) ||
      (p.serialNumber && p.serialNumber.toLowerCase().includes(q)) ||
      (p.location && p.location.toLowerCase().includes(q)) ||
      (p.manufacturer?.name && p.manufacturer.name.toLowerCase().includes(q)) ||
      (p.category && p.category.toLowerCase().includes(q))
    )
  }

  return list
})

const totalPages = computed(() => Math.max(1, Math.ceil(filteredCatalog.value.length / pageSize.value)))

const paginatedCatalog = computed(() => {
  const start = (currentPage.value - 1) * pageSize.value
  return filteredCatalog.value.slice(start, start + pageSize.value)
})

// Cost center OR condition check
const isCostCenterValid = computed(() => {
  const hasLine = Boolean(prodLine.value && prodLine.value.trim())
  const hasProject = Boolean(project.value && project.value.trim())
  const hasDept = Boolean(department.value && department.value.trim())
  return hasLine || hasProject || hasDept
})

const activeCostCenterTarget = computed(() => {
  const parts: string[] = []
  if (prodLine.value.trim()) parts.push(`Line: ${prodLine.value.trim()}`)
  if (project.value.trim()) parts.push(`Project: ${project.value.trim()}`)
  if (department.value.trim()) parts.push(`Dept: ${department.value.trim()}`)
  return parts.join(' | ')
})

const canSubmit = computed(() => {
  if (!selectedPart.value) return false
  if (selectedPart.value.quantity <= 0) return false
  if (!isSerializeOnUse.value && (quantityToUse.value <= 0 || quantityToUse.value > selectedPart.value.quantity)) return false
  if (isSerializeOnUse.value) {
    const hasMachine = Boolean(targetMachineId.value && targetMachineId.value.trim())
    const hasJust = Boolean(justification.value && justification.value.trim())
    if (!hasMachine && !hasJust) return false
  }
  if (!isCostCenterValid.value) return false
  return true
})

const applyQuickLine = (line: string) => {
  prodLine.value = line
}

const applyQuickProject = (prj: string) => {
  project.value = prj
}

const applyQuickDept = (dept: string) => {
  department.value = dept
}

const handleProvision = async () => {
  if (!canSubmit.value || !selectedPart.value) return

  isSubmitting.value = true
  errorMessage.value = null

  try {
    const costCenterPayload: PartUsageCostCenter = {
      prodLine: prodLine.value.trim() || undefined,
      project: project.value.trim() || undefined,
      department: department.value.trim() || undefined,
      technician: technician.value.trim() || undefined,
      notes: notes.value.trim() ? (ticketNumber.value.trim() ? `[${ticketNumber.value.trim()}] ${notes.value.trim()}` : notes.value.trim()) : (ticketNumber.value.trim() ? `Ticket: ${ticketNumber.value.trim()}` : undefined)
    }

    let res: { record: PartAuditRecord }
    if (isSerializeOnUse.value && selectedPart.value.trackingType === 'bulk') {
      const targetMachine = indexedFields.value.machines.find(m => m.id === targetMachineId.value)
      res = await serializeOnUse(selectedPart.value.id, {
        machineId: targetMachineId.value || undefined,
        machineName: targetMachine?.name || undefined,
        serialNumber: serialNumber.value.trim() || undefined,
        customIdentifier: unitIdentifier.value.trim() || undefined,
        justification: justification.value.trim() || undefined,
        costCenter: costCenterPayload,
        wbsElement: wbsElement.value.trim() || undefined
      })
    } else {
      res = await usePart(selectedPart.value.id, costCenterPayload, quantityToUse.value)
    }

    lastAuditRecord.value = res.record
    showSuccessBanner.value = true
    emit('partProvisioned', res.record)
    await fetchParts()

    // Update selected part reference with newly fetched data
    const updated = props.parts.find(p => p.id === selectedPart.value?.id)
    if (updated) {
      selectedPart.value = updated
      if (updated.quantity === 0) {
        quantityToUse.value = 0
      }
    }
  } catch (caught) {
    errorMessage.value = fetchErrorMessage(caught, t('inventory.provisioning.failed'))
  } finally {
    isSubmitting.value = false
  }
}

const machineOptions = computed(() => indexedFields.value.machines.map(m => ({ id: m.id, label: `${m.name} (${m.id})` })))
const isLastPage = computed(() => currentPage.value >= totalPages.value)
const hasPages = computed(() => totalPages.value > 1)

const printDispatchSlip = () => {
  window.print()
}

const resetWorkstation = () => {
  selectedPart.value = null
  prodLine.value = ''
  project.value = ''
  department.value = ''
  ticketNumber.value = ''
  notes.value = ''
  showSuccessBanner.value = false
  lastAuditRecord.value = null
}
</script>

<template>
  <div class="space-y-4">
    <!-- Workstation Top Header Banner -->
    <div class="p-4 rounded-lg bg-card border border-border flex flex-col md:flex-row md:items-center justify-between gap-3">
      <div class="flex items-center gap-3">
        <Wrench class="size-5 shrink-0 text-amber-600 dark:text-amber-400" />
        <div>
          <h2 class="text-base font-bold text-foreground flex items-center gap-2">
            <span>{{ t('inventory.provisioning.title') }}</span>
            <span class="px-2 py-0.5 rounded text-xs font-semibold bg-primary/10 text-primary border border-primary/20">
              {{ t('inventory.provisioning.live') }}
            </span>
          </h2>
          <p class="text-xs text-muted-foreground mt-0.5">
            {{ t('inventory.provisioning.subtitle') }}
          </p>
        </div>
      </div>

      <div class="flex items-center gap-2">
        <Button
          variant="outline"
          size="sm"
          @click="$emit('scanRequested')"
          class="h-8 px-3 text-xs gap-1.5 border-primary/30 text-primary hover:bg-primary/10 cursor-pointer"
        >
          <QrCode class="size-3.5" />
          <span>{{ t('inventory.provisioning.scan') }}</span>
        </Button>

        <Button
          v-if="selectedPart"
          variant="ghost"
          size="sm"
          @click="resetWorkstation"
          class="h-8 px-2.5 text-xs text-muted-foreground hover:text-foreground cursor-pointer"
        >
          {{ t('inventory.provisioning.clear') }}
        </Button>
      </div>
    </div>

    <!-- Main Two-Column Layout -->
    <div class="grid grid-cols-1 lg:grid-cols-12 gap-5">
      <!-- LEFT COLUMN: Search & Select On-Hand Inventory (5 Cols) -->
      <div class="lg:col-span-5 space-y-3">
        <div class="p-3.5 rounded-lg bg-card border border-border space-y-3">
          <!-- Search & Filter Header -->
          <div class="relative">
            <Search class="absolute left-2.5 top-2.5 size-4 text-muted-foreground" />
            <Input
              v-model="searchQuery"
              :placeholder="t('inventory.provisioning.searchPlaceholder')"
              class="pl-9 text-xs h-9"
            />
          </div>

          <!-- Tracking Type Switcher -->
          <div class="flex items-center gap-1 p-1 bg-muted/60 rounded-lg border border-border text-xs">
            <button
              type="button"
              @click="selectedTrackingFilter = 'all'"
              class="flex-1 py-1 rounded-md font-medium text-center transition-colors cursor-pointer"
              :class="selectedTrackingFilter === 'all' ? 'bg-primary text-primary-foreground font-semibold' : 'text-muted-foreground hover:text-foreground'"
            >
              {{ t('inventory.provisioning.allParts', { count: parts.length }) }}
            </button>
            <button
              type="button"
              @click="selectedTrackingFilter = 'serialized'"
              class="flex-1 py-1 rounded-md font-medium text-center transition-colors cursor-pointer"
              :class="selectedTrackingFilter === 'serialized' ? 'bg-primary text-primary-foreground font-semibold' : 'text-muted-foreground hover:text-foreground'"
            >
              {{ t('inventory.stock.serialized') }}
            </button>
            <button
              type="button"
              @click="selectedTrackingFilter = 'bulk'"
              class="flex-1 py-1 rounded-md font-medium text-center transition-colors cursor-pointer"
              :class="selectedTrackingFilter === 'bulk' ? 'bg-primary text-primary-foreground font-semibold' : 'text-muted-foreground hover:text-foreground'"
            >
              {{ t('inventory.provisioning.bulk') }}
            </button>
          </div>
        </div>

        <!-- Catalog List (Paginated & Scalable) -->
        <div class="space-y-2 max-h-[580px] overflow-y-auto custom-scrollbar pr-1">
          <div
            v-for="part in paginatedCatalog"
            :key="part.id"
            v-ctx:inventory="part"
            @click="selectPart(part)"
            class="p-3 rounded-lg border transition-colors cursor-pointer select-none space-y-2"
            :class="selectedPart?.id === part.id
              ? 'border-primary bg-primary/5 ring-1 ring-primary'
              : 'border-border bg-card hover:bg-muted/30'"
            data-testid="provisioning-part-item"
          >
            <div class="flex items-start justify-between gap-2">
              <div class="space-y-0.5">
                <div class="flex items-center gap-1.5 flex-wrap">
                  <span class="font-mono text-xs font-bold text-primary">{{ part.customIdentifier }}</span>
                  <span
                    class="px-1.5 py-0.2 rounded text-xs font-semibold"
                    :class="part.trackingType === 'serialized' ? 'bg-muted text-muted-foreground border border-border' : 'bg-blue-500/10 text-blue-600 dark:text-blue-400 border border-blue-500/20'"
                  >
                    {{ tEnum('inventory.tracking', part.trackingType) }}
                  </span>
                  <span
                    v-if="part.serializeOnUse"
                    class="px-1.5 py-0.2 rounded text-xs font-semibold bg-indigo-500/10 text-indigo-600 dark:text-indigo-400 border border-indigo-500/20"
                    :title="t('inventory.provisioning.sOuTitle')"
                  >
                    {{ t('inventory.usePart.serializeOnUse') }}
                  </span>
                  <span
                    v-if="part.stockAlertStatus === 'low_stock'"
                    class="px-1.5 py-0.2 rounded text-xs font-semibold bg-amber-500/10 text-amber-600 dark:text-amber-400 border border-amber-500/20"
                  >
                    {{ t('inventory.stock.low') }}
                  </span>
                  <span
                    v-else-if="part.stockAlertStatus === 'out_of_stock' || part.quantity === 0"
                    class="px-1.5 py-0.2 rounded text-xs font-semibold bg-destructive/10 text-destructive border border-destructive/20"
                  >
                    {{ t('inventory.stock.depleted') }}
                  </span>
                </div>
                <div class="text-xs font-semibold text-foreground leading-tight line-clamp-1">
                  {{ part.name }}
                </div>
              </div>

              <!-- Available Stock Count Pill -->
              <div class="text-right shrink-0">
                <span class="font-mono text-xs font-bold text-foreground">
                  {{ part.quantity }}
                </span>
                <span class="text-2xs text-muted-foreground ml-1">{{ t('inventory.provisioning.inStock') }}</span>
              </div>
            </div>

            <div class="flex items-center justify-between text-2xs text-muted-foreground pt-1 border-t border-border/60">
              <span class="truncate">{{ part.location || t('inventory.table.defaultLocation') }}</span>
              <span class="font-mono font-medium text-foreground">€{{ formatCurrency(part.priceEur, 'EUR') }}</span>
            </div>
          </div>

          <div v-if="filteredCatalog.length === 0" class="p-8 text-center border border-dashed border-border rounded-lg bg-card text-muted-foreground text-xs">
            {{ t('inventory.provisioning.empty') }}
          </div>
        </div>

        <!-- Catalog Pagination Controls -->
        <div v-if="hasPages" class="flex items-center justify-between pt-2 border-t border-border/60 text-xs">
          <Button
            variant="outline"
            size="sm"
            :disabled="currentPage <= 1"
            @click="currentPage--"
            class="h-7 text-xs px-2.5 cursor-pointer"
          >
            {{ t('inventory.provisioning.prev') }}
          </Button>
          <span class="text-muted-foreground text-2xs">
            {{ t('inventory.provisioning.page', { page: currentPage, total: totalPages }) }}
          </span>
          <Button
            variant="outline"
            size="sm"
            :disabled="isLastPage"
            @click="currentPage++"
            class="h-7 text-xs px-2.5 cursor-pointer"
          >
            {{ t('common.actions.next') }}
          </Button>
        </div>
      </div>

      <!-- RIGHT COLUMN: Active Provisioning Station Form (7 Cols) -->
      <div class="lg:col-span-7">
        <!-- Case 1: No Part Selected -->
        <div
          v-if="!selectedPart"
          class="h-full min-h-[420px] p-8 rounded-lg border border-dashed border-border bg-card flex flex-col items-center justify-center text-center space-y-3 text-muted-foreground"
        >
          <div class="p-4 rounded-lg bg-muted/60 border border-border text-muted-foreground">
            <PackageCheck class="size-8" />
          </div>
          <div class="space-y-1">
            <h3 class="text-sm font-bold text-foreground">{{ t('inventory.provisioning.noneTitle') }}</h3>
            <p class="text-xs max-w-sm text-muted-foreground leading-relaxed">
              {{ t('inventory.provisioning.noneHint') }}
            </p>
          </div>
          <Button
            variant="outline"
            size="sm"
            @click="$emit('scanRequested')"
            class="text-xs gap-1.5 cursor-pointer mt-2"
          >
            <QrCode class="size-3.5" />
            <span>{{ t('inventory.provisioning.openScanner') }}</span>
          </Button>
        </div>

        <!-- Case 2: Part Selected & Form Active -->
        <div v-else class="space-y-4">
          <!-- Success Confirmation Banner -->
          <div
            v-if="showSuccessBanner && lastAuditRecord"
            class="p-4 rounded-lg bg-emerald-500/10 border border-emerald-500/30 text-emerald-800 dark:text-emerald-200 space-y-2"
          >
            <div class="flex items-center justify-between">
              <div class="flex items-center gap-2">
                <CheckCircle2 class="size-4 text-emerald-600 dark:text-emerald-400" />
                <span class="text-xs font-bold">{{ t('inventory.provisioning.success') }}</span>
              </div>
              <span class="font-mono text-xs px-2 py-0.5 rounded bg-emerald-500/20 font-semibold">
                {{ lastAuditRecord.id }}
              </span>
            </div>
            <p class="text-xs text-muted-foreground">
              {{ t('inventory.provisioning.successText', { id: lastAuditRecord.partIdentifier, part: lastAuditRecord.partName, target: activeCostCenterTarget }) }}
            </p>
            <div class="flex items-center gap-2 pt-1">
              <Button
                variant="outline"
                size="sm"
                @click="printDispatchSlip"
                class="h-7 text-xs gap-1 border-emerald-500/40 text-emerald-700 dark:text-emerald-300 hover:bg-emerald-500/20 cursor-pointer"
              >
                <Printer class="size-3" />
                <span>{{ t('inventory.provisioning.print') }}</span>
              </Button>
              <Button
                variant="ghost"
                size="sm"
                @click="showSuccessBanner = false"
                class="h-7 text-xs text-muted-foreground hover:text-foreground cursor-pointer"
              >
                {{ t('common.actions.close') }}
              </Button>
            </div>
          </div>

          <!-- Error Alert Banner -->
          <div
            v-if="errorMessage"
            class="p-3 rounded-lg bg-destructive/15 border border-destructive/30 text-destructive text-xs flex items-center gap-2"
          >
            <AlertTriangle class="size-4 shrink-0" />
            <span>{{ errorMessage }}</span>
          </div>

          <!-- Selected Part Inspection Card -->
          <div class="p-4 rounded-lg bg-card border border-border space-y-3">
            <div class="flex items-start justify-between gap-3">
              <div>
                <div class="flex items-center gap-2">
                  <span class="font-mono text-sm font-bold text-primary">{{ selectedPart.customIdentifier }}</span>
                  <span class="px-2 py-0.5 rounded text-2xs font-semibold bg-muted text-muted-foreground border border-border">
                    {{ tEnum('inventory.category', selectedPart.category) }}
                  </span>
                  <span
                    class="px-2 py-0.5 rounded text-xs font-semibold"
                    :class="selectedPart.condition === 'new' ? 'bg-emerald-500/10 text-emerald-600 dark:text-emerald-400 border border-emerald-500/20' : 'bg-amber-500/10 text-amber-600 dark:text-amber-400 border border-amber-500/20'"
                  >
                    {{ t('inventory.audit.conditionNote', { condition: tEnum('inventory.condition', selectedPart.condition) }) }}
                  </span>
                </div>
                <h3 class="text-sm font-bold text-foreground mt-1">{{ selectedPart.name }}</h3>
                <p class="text-xs text-muted-foreground">
                  {{ t('inventory.provisioning.location') }} <span class="font-medium text-foreground">{{ selectedPart.location || t('inventory.table.defaultLocation') }}</span>
                </p>
              </div>

              <!-- Available Stock & Buffer Gauge -->
              <div class="p-3 rounded-lg bg-muted/30 border border-border text-right shrink-0">
                <div class="text-xs text-muted-foreground font-medium">{{ t('inventory.provisioning.available') }}</div>
                <div class="font-mono text-lg font-bold" :class="selectedPart.quantity ? 'text-foreground' : 'text-destructive'">
                  {{ selectedPart.quantity }}
                </div>
                <div class="text-2xs text-muted-foreground">
                  {{ t('inventory.provisioning.bufferMin', { min: selectedPart.effectiveMinQuantity ?? selectedPart.minQuantity, scalar: selectedPart.minQuantityScalar ?? 1.0 }) }}
                </div>
              </div>
            </div>

            <!-- Valuation & Depreciation Grid -->
            <div class="grid grid-cols-2 sm:grid-cols-4 gap-2 pt-2 border-t border-border text-xs">
              <div>
                <span class="text-2xs text-muted-foreground">{{ t('inventory.provisioning.trackingMode') }}</span>
                <div class="font-semibold text-foreground text-xs">{{ tEnum('inventory.tracking', selectedPart.trackingType) }}</div>
              </div>
              <div>
                <span class="text-2xs text-muted-foreground">{{ t('inventory.provisioning.basePrice') }}</span>
                <div class="font-mono font-semibold text-foreground">€{{ formatCurrency(selectedPart.priceEur, 'EUR') }}</div>
              </div>
              <div>
                <span class="text-2xs text-muted-foreground">{{ t('inventory.provisioning.wear') }}</span>
                <div class="font-mono font-semibold text-amber-600 dark:text-amber-400">
                  {{ selectedPart.wearDepreciationPercentage || 0 }}%
                </div>
              </div>
              <div>
                <span class="text-2xs text-muted-foreground">{{ t('inventory.provisioning.resell') }}</span>
                <div class="font-mono font-bold text-emerald-600 dark:text-emerald-400">
                  €{{ formatCurrency(selectedPart.estimatedResellPriceEur || selectedPart.priceEur, 'EUR') }}
                </div>
              </div>
            </div>
          </div>

          <!-- Quantity to Provision / Serialize on Use -->
          <div class="p-4 rounded-lg bg-card border border-border space-y-3">
            <!-- Serialize on Use Toggle for Bulk Items -->
            <div v-if="selectedPart.trackingType === 'bulk'" class="p-3 rounded-lg bg-muted/40 border border-border flex items-center justify-between gap-3">
              <div class="flex items-center gap-2">
                <Cpu class="size-4 text-primary" />
                <div>
                  <div class="text-xs font-semibold text-foreground">{{ t('inventory.usePart.serializeOnUse') }}</div>
                  <div class="text-2xs text-muted-foreground">{{ t('inventory.usePart.serializeHint') }}</div>
                </div>
              </div>
              <button
                type="button"
                @click="isSerializeOnUse = !isSerializeOnUse"
                class="px-2.5 py-1 rounded-md text-xs font-semibold cursor-pointer transition-colors"
                :class="isSerializeOnUse ? 'bg-primary text-primary-foreground' : 'bg-secondary text-secondary-foreground hover:bg-secondary/80'"
              >
                {{ isSerializeOnUse ? t('inventory.usePart.active') : t('inventory.usePart.enable') }}
              </button>
            </div>

            <!-- Target Machine OR Justification for Serialize on Use -->
            <div v-if="isSerializeOnUse" class="p-3 rounded-lg bg-primary/5 border border-primary/20 space-y-2">
              <div class="text-xs font-semibold text-primary">{{ t('inventory.provisioning.machineAllocation') }}</div>
              <div class="space-y-1">
                <Label class="text-xs text-foreground">{{ t('inventory.provisioning.targetMachine') }}</Label>
                <SearchableSelect
                  v-model="targetMachineId"
                  :aria-label="t('inventory.provisioning.targetMachine')"
                  :options="machineOptions"
                  :placeholder="t('inventory.provisioning.machinePlaceholder')"
                  clearable
                  empty-value=""
                  size="sm"
                />
              </div>
              <div class="space-y-1">
                <Label class="text-xs text-foreground">{{ t('inventory.provisioning.reason') }}</Label>
                <Input
                  v-model="justification"
                  :placeholder="t('inventory.provisioning.reasonPlaceholder')"
                  class="h-8 text-xs"
                />
              </div>
              <div class="space-y-1">
                <Label class="text-xs text-foreground">{{ t('inventory.provisioning.unitSerial') }}</Label>
                <Input v-model="serialNumber" class="h-8 text-xs font-mono" />
              </div>
              <div class="space-y-1">
                <Label class="text-xs text-foreground">{{ t('inventory.provisioning.unitId') }}</Label>
                <Input
                  v-model="unitIdentifier"
                  :placeholder="unitIdentifierPlaceholder"
                  class="h-8 text-xs font-mono"
                  data-testid="serialize-unit-identifier"
                />
              </div>
              <div class="space-y-1">
                <Label class="text-xs text-foreground">{{ t('inventory.provisioning.wbs') }}</Label>
                <Input v-model="wbsElement" :placeholder="t('inventory.usePart.wbsPlaceholder')" class="h-8 text-xs font-mono" />
              </div>
            </div>

            <div v-if="!isSerializeOnUse" class="flex items-center justify-between">
              <Label class="text-xs font-bold text-foreground">{{ t('inventory.provisioning.quantity') }}</Label>
              <span class="text-2xs text-muted-foreground">
                {{ t('inventory.provisioning.maxAvailable', { count: selectedPart.quantity }) }}
              </span>
            </div>

            <div v-if="selectedPart.trackingType === 'bulk' && !isSerializeOnUse" class="flex items-center gap-2">
              <Button
                type="button"
                variant="outline"
                size="sm"
                @click="quantityToUse = Math.max(1, quantityToUse - 1)"
                class="h-8 w-8 p-0 cursor-pointer"
              >
                -
              </Button>
              <Input
                v-model.number="quantityToUse"
                type="number"
                min="1"
                :max="selectedPart.quantity"
                class="w-24 text-center font-mono text-xs h-8"
              />
              <Button
                type="button"
                variant="outline"
                size="sm"
                @click="quantityToUse = Math.min(selectedPart.quantity, quantityToUse + 1)"
                class="h-8 w-8 p-0 cursor-pointer"
              >
                +
              </Button>
              <Button
                type="button"
                variant="ghost"
                size="sm"
                @click="quantityToUse = selectedPart.quantity"
                class="text-xs text-primary hover:bg-primary/10 h-8 px-2 cursor-pointer"
              >
                {{ t('inventory.provisioning.maxAll', { count: selectedPart.quantity }) }}
              </Button>
            </div>

            <div v-else class="text-xs p-2 rounded-lg bg-muted/40 border border-border flex items-center gap-2 text-muted-foreground">
              <Cpu class="size-4 text-primary shrink-0" />
              <span>
                {{ t('inventory.provisioning.serializedNote') }}
              </span>
            </div>
          </div>

          <!-- Mandatory Cost Center Tagging Section (Strict OR Relation Enforced) -->
          <div class="p-4 rounded-lg bg-card border border-border space-y-4">
            <div>
              <div class="flex items-center justify-between">
                <div class="flex items-center gap-2">
                  <Building class="size-4 text-primary" />
                  <span class="text-xs font-bold text-foreground">{{ t('inventory.provisioning.costCenter') }}</span>
                </div>

                <!-- Live OR validation indicator badge -->
                <span
                  class="px-2.5 py-0.5 rounded text-xs font-bold flex items-center gap-1"
                  :class="isCostCenterValid
                    ? 'bg-emerald-500/15 text-emerald-600 dark:text-emerald-400 border border-emerald-500/30'
                    : 'bg-amber-500/15 text-amber-600 dark:text-amber-400 border border-amber-500/30'"
                >
                  <Check v-if="isCostCenterValid" class="size-3" />
                  <AlertTriangle v-else class="size-3" />
                  <span>{{ isCostCenterValid ? t('inventory.provisioning.tagged') : t('inventory.provisioning.tagRequired') }}</span>
                </span>
              </div>

              <p class="text-2xs text-muted-foreground mt-1">
                {{ t('inventory.provisioning.policy') }}
              </p>
            </div>

            <!-- Cost Center OR Inputs -->
            <div class="space-y-3 pt-1">
              <!-- 1. Production Line -->
              <div class="space-y-1.5">
                <div class="flex items-center justify-between">
                  <Label class="text-xs font-semibold text-foreground flex items-center gap-1.5">
                    <Layers class="size-3.5 text-muted-foreground" />
                    <span>{{ t('inventory.usePart.prodLine') }}</span>
                  </Label>
                  <div class="flex items-center gap-1 text-xs">
                    <span class="text-muted-foreground">{{ t('inventory.provisioning.presets') }}</span>
                    <button type="button" @click="applyQuickLine('Line 1 - Battery Pack')" class="text-primary hover:underline cursor-pointer">{{ t('inventory.provisioning.line', { n: 1 }) }}</button>
                    <span class="text-muted-foreground">|</span>
                    <button type="button" @click="applyQuickLine('Line 2 - Stamping')" class="text-primary hover:underline cursor-pointer">{{ t('inventory.provisioning.line', { n: 2 }) }}</button>
                    <span class="text-muted-foreground">|</span>
                    <button type="button" @click="applyQuickLine('Line 3 - Packaging')" class="text-primary hover:underline cursor-pointer">{{ t('inventory.provisioning.line', { n: 3 }) }}</button>
                  </div>
                </div>
                <Input
                  v-model="prodLine"
                  :placeholder="t('inventory.provisioning.linePlaceholder')"
                  class="text-xs h-8"
                />
              </div>

              <!-- 2. Project ID -->
              <div class="space-y-1.5">
                <div class="flex items-center justify-between">
                  <Label class="text-xs font-semibold text-foreground flex items-center gap-1.5">
                    <FolderGit2 class="size-3.5 text-muted-foreground" />
                    <span>{{ t('inventory.provisioning.project') }}</span>
                  </Label>
                  <div class="flex items-center gap-1 text-xs">
                    <span class="text-muted-foreground">{{ t('inventory.provisioning.presets') }}</span>
                    <button type="button" @click="applyQuickProject('PRJ-TESLA-MOD3')" class="text-primary hover:underline cursor-pointer">Tesla Mod3</button>
                    <span class="text-muted-foreground">|</span>
                    <button type="button" @click="applyQuickProject('PRJ-AUDI-E-TRON')" class="text-primary hover:underline cursor-pointer">Audi e-tron</button>
                  </div>
                </div>
                <Input
                  v-model="project"
                  :placeholder="t('inventory.provisioning.projectPlaceholder')"
                  class="text-xs h-8 font-mono"
                />
              </div>

              <!-- 3. Department -->
              <div class="space-y-1.5">
                <div class="flex items-center justify-between">
                  <Label class="text-xs font-semibold text-foreground flex items-center gap-1.5">
                    <Building class="size-3.5 text-muted-foreground" />
                    <span>{{ t('inventory.provisioning.department') }}</span>
                  </Label>
                  <div class="flex items-center gap-1 text-xs">
                    <span class="text-muted-foreground">{{ t('inventory.provisioning.presets') }}</span>
                    <button type="button" @click="applyQuickDept('Automation & Robotics')" class="text-primary hover:underline cursor-pointer">{{ t('inventory.provisioning.presetRobotics') }}</button>
                    <span class="text-muted-foreground">|</span>
                    <button type="button" @click="applyQuickDept('Pneumatics & Fluid Maintenance')" class="text-primary hover:underline cursor-pointer">{{ t('inventory.provisioning.presetPneumatics') }}</button>
                  </div>
                </div>
                <Input
                  v-model="department"
                  :placeholder="t('inventory.provisioning.departmentPlaceholder')"
                  class="text-xs h-8"
                />
              </div>
            </div>

            <!-- Supplementary Details (Technician, Ticket, Reason) -->
            <div class="pt-3 border-t border-border grid grid-cols-1 sm:grid-cols-2 gap-3 text-xs">
              <div class="space-y-1">
                <Label class="text-2xs text-muted-foreground flex items-center gap-1">
                  <User class="size-3" />
                  <span>{{ t('inventory.provisioning.technician') }}</span>
                </Label>
                <Input
                  v-model="technician"
                  :placeholder="t('inventory.provisioning.technicianPlaceholder')"
                  class="text-xs h-8"
                />
              </div>

              <div class="space-y-1">
                <Label class="text-2xs text-muted-foreground flex items-center gap-1">
                  <Hash class="size-3" />
                  <span>{{ t('inventory.provisioning.ticket') }}</span>
                </Label>
                <Input
                  v-model="ticketNumber"
                  :placeholder="t('inventory.provisioning.ticketPlaceholder')"
                  class="text-xs h-8 font-mono"
                />
              </div>

              <div class="sm:col-span-2 space-y-1">
                <Label class="text-2xs text-muted-foreground flex items-center gap-1">
                  <FileText class="size-3" />
                  <span>{{ t('inventory.provisioning.notes') }}</span>
                </Label>
                <textarea
                  v-model="notes"
                  rows="2"
                  :placeholder="t('inventory.provisioning.notesPlaceholder')"
                  class="w-full p-2 bg-background border border-border rounded-md text-xs text-foreground focus:outline-hidden focus:border-primary"
                />
              </div>
            </div>
          </div>

          <!-- Bottom Action Bar -->
          <div class="p-4 rounded-lg bg-card border border-border flex flex-col sm:flex-row items-center justify-between gap-3">
            <div class="text-xs text-muted-foreground">
              <div v-if="isCostCenterValid" class="flex items-center gap-1.5 text-emerald-600 dark:text-emerald-400 font-medium">
                <CheckCircle2 class="size-3.5" />
                <span>{{ t('inventory.provisioning.ready', { target: activeCostCenterTarget }) }}</span>
              </div>
              <div v-else class="text-amber-600 dark:text-amber-400 flex items-center gap-1.5">
                <AlertTriangle class="size-3.5" />
                <span>{{ t('inventory.provisioning.specify') }}</span>
              </div>
            </div>

            <Button
              type="button"
              :disabled="!canSubmit || isSubmitting"
              @click="handleProvision"
              class="w-full sm:w-auto h-9 px-5 text-xs font-semibold gap-2 bg-primary text-primary-foreground hover:bg-primary/90 cursor-pointer disabled:opacity-40"
            >
              <PackageCheck class="size-4" />
              <span>{{ t('inventory.provisioning.submit') }}</span>
              <ArrowRight class="size-3.5" />
            </Button>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>
