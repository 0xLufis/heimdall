<script setup lang="ts">
import { ref } from 'vue'
import {
  Wrench,
  ShieldCheck,
  AlertTriangle,
  X,
  Sliders
} from 'lucide-vue-next'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { toast } from 'vue-sonner'
import type { MachineSparePartItem, SparePartsReportingSummary } from '~/types/inventory'
import { usePartsInventory } from '~/composables/usePartsInventory'
import { listItemContext } from '~/utils/contextMenuActions'
import { asFetchError } from '~/utils/fetchError'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
// i18n-allow: HUF
const { t, tEnum } = useAppI18n()

defineProps<{
  spareParts: MachineSparePartItem[]
  reporting: SparePartsReportingSummary | null
}>()

const emit = defineEmits<{
  (e: 'refresh'): void
}>()

const { formatCurrency, updateSparePartPolicy } = usePartsInventory()

const editingPolicy = ref<MachineSparePartItem | null>(null)
const editFractionalRatio = ref<number>(0.333)
const editUpperBoundQty = ref<number | undefined>(undefined)
const editUpperBoundCost = ref<number | undefined>(undefined)
const editActiveMachines = ref<number>(6)

const startEdit = (item: MachineSparePartItem) => {
  editingPolicy.value = item
  editFractionalRatio.value = item.fractionalRatio
  editUpperBoundQty.value = item.upperBoundQuantity
  editUpperBoundCost.value = item.upperBoundCostEur
  editActiveMachines.value = item.activeMachinesInProduction
}

/** Right-click menu of a policy row. */
const policyContext = (item: MachineSparePartItem) =>
  listItemContext(t('inventory.policy.contextTitle'), { id: item.id, name: item.partName, code: item.customIdentifier }, [
    { id: 'edit', label: t('inventory.policy.contextEdit'), icon: 'edit', run: () => startEdit(item) }
  ])

const onHandClass = (sp: MachineSparePartItem) => {
  if (sp.onHandSpares === null || sp.onHandSpares === undefined) return 'text-muted-foreground'
  return sp.onHandSpares >= sp.requiredSparesCalculated ? 'text-emerald-600' : 'text-amber-600'
}

const cancelEdit = () => {
  editingPolicy.value = null
}

const savePolicy = async () => {
  if (!editingPolicy.value) return
  try {
    await updateSparePartPolicy(editingPolicy.value.id, {
      fractionalRatio: editFractionalRatio.value,
      upperBoundQuantity: editUpperBoundQty.value,
      upperBoundCostEur: editUpperBoundCost.value,
      activeMachinesInProduction: editActiveMachines.value
    })
    toast.success(t('inventory.policy.updated', { part: editingPolicy.value.partName }))
    editingPolicy.value = null
    emit('refresh')
  } catch (caught) {
    const err = asFetchError(caught)
    toast.error(err?.message || t('inventory.policy.updateFailed'))
  }
}
</script>

<template>
  <div class="space-y-4">
    <!-- Reporting KPI Overview -->
    <div v-if="reporting" class="grid grid-cols-2 sm:grid-cols-4 gap-3">
      <div class="p-3.5 rounded-lg bg-card border border-border space-y-1">
        <div class="text-xs text-muted-foreground font-medium">{{ t('inventory.policy.kpiTotal') }}</div>
        <div class="text-xl font-bold font-mono text-foreground">{{ reporting.totalDefinedSpareParts }}</div>
        <div class="text-2xs text-muted-foreground">{{ t('inventory.policy.kpiTotalHint') }}</div>
      </div>

      <div class="p-3.5 rounded-lg bg-card border border-border space-y-1">
        <div class="text-xs text-muted-foreground font-medium">{{ t('inventory.policy.kpiCoverage') }}</div>
        <div class="text-xl font-bold font-mono text-emerald-600 dark:text-emerald-400">
          {{ Math.round((reporting.totalCovered / (reporting.totalDefinedSpareParts || 1)) * 100) }}%
        </div>
        <div class="text-xs text-emerald-600/80">{{ t('inventory.policy.kpiCovered', { covered: reporting.totalCovered, total: reporting.totalDefinedSpareParts }) }}</div>
      </div>

      <div class="p-3.5 rounded-lg bg-card border border-border space-y-1">
        <div class="text-xs text-muted-foreground font-medium">{{ t('inventory.policy.kpiShortages') }}</div>
        <div class="text-xl font-bold font-mono" :class="reporting.totalShortages ? 'text-amber-600 dark:text-amber-400' : 'text-foreground'">
          {{ reporting.totalShortages }}
        </div>
        <div class="text-xs text-destructive font-medium">{{ t('inventory.policy.kpiCritical', { count: reporting.criticalShortages }) }}</div>
      </div>

      <div class="p-3.5 rounded-lg bg-card border border-border space-y-1">
        <div class="text-xs text-muted-foreground font-medium">{{ t('inventory.policy.kpiHolding') }}</div>
        <div class="text-xl font-bold font-mono text-foreground">
          €{{ formatCurrency(reporting.totalHoldingValuationEur, 'EUR') }}
        </div>
        <div class="text-2xs text-muted-foreground">
          ≈ {{ formatCurrency(reporting.currencyConversions.HUF, 'HUF') }} HUF
        </div>
      </div>
    </div>

    <!-- Machine Spare Parts Cross-Reference Table -->
    <div class="rounded-lg border border-border bg-card overflow-hidden">
      <div class="p-4 border-b border-border flex flex-col sm:flex-row sm:items-center justify-between gap-3 bg-muted/20">
        <div>
          <h3 class="text-sm font-bold text-foreground flex items-center gap-2">
            <Wrench class="size-4 text-primary" />
            <span>{{ t('inventory.policy.heading') }}</span>
          </h3>
          <p class="text-xs text-muted-foreground mt-0.5">
            {{ t('inventory.policy.subtitle') }}
          </p>
        </div>
      </div>

      <div class="overflow-x-auto">
        <table class="w-full text-xs text-left">
          <thead class="bg-muted/40 text-muted-foreground border-b border-border font-medium">
            <tr>
              <th class="p-3">{{ t('inventory.policy.colPart') }}</th>
              <th class="p-3 text-center">{{ t('inventory.policy.colActive') }}</th>
              <th class="p-3 text-center">{{ t('inventory.policy.colFractional') }}</th>
              <th class="p-3 text-center">{{ t('inventory.policy.colBounds') }}</th>
              <th class="p-3 text-center">{{ t('inventory.policy.colRequired') }}</th>
              <th class="p-3 text-center">{{ t('inventory.policy.colOnHand') }}</th>
              <th class="p-3 text-center">{{ t('inventory.policy.colAlternatives') }}</th>
              <th class="p-3 text-center">{{ t('inventory.policy.colCoverage') }}</th>
              <th class="p-3 text-right">{{ t('inventory.policy.colHolding') }}</th>
              <th class="p-3 text-right">{{ t('inventory.policy.colPolicy') }}</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-border">
            <tr v-for="sp in spareParts" :key="sp.id" v-ctx="policyContext(sp)" class="hover:bg-muted/20">
              <td class="p-3">
                <div class="font-semibold text-foreground">{{ sp.partName }}</div>
                <div class="flex items-center gap-2 text-2xs text-muted-foreground">
                  <span class="font-mono text-primary">{{ sp.customIdentifier }}</span>
                  <span>·</span>
                  <span>{{ sp.machineName }}</span>
                </div>
              </td>

              <td class="p-3 text-center font-mono font-medium">
                {{ sp.activeMachinesInProduction }}
              </td>

              <td class="p-3 text-center font-mono">
                1 / {{ Math.round(1 / (sp.fractionalRatio || 1)) }}
                <div class="text-2xs text-muted-foreground font-normal">({{ Math.round(sp.fractionalRatio * 100) }}%)</div>
              </td>

              <td class="p-3 text-center">
                <div v-if="sp.upperBoundQuantity || sp.upperBoundCostEur" class="text-xs font-mono text-amber-600 dark:text-amber-400 font-medium">
                  <span v-if="sp.upperBoundQuantity">{{ t('inventory.policy.maxQty', { count: sp.upperBoundQuantity }) }}</span>
                  <span v-if="sp.upperBoundCostEur"> · €{{ sp.upperBoundCostEur }}</span>
                </div>
                <span v-else class="text-2xs text-muted-foreground">{{ t('inventory.policy.noCap') }}</span>
              </td>

              <td class="p-3 text-center">
                <span class="font-mono font-bold text-foreground bg-muted px-2 py-0.5 rounded border border-border">
                  {{ sp.requiredSparesCalculated }}
                </span>
              </td>

              <td class="p-3 text-center font-mono font-bold" :class="onHandClass(sp)">
                {{ sp.onHandSpares ?? '—' }}
              </td>

              <td class="p-3 text-center">
                <span v-if="sp.alternativeSparesAvailable" class="px-2 py-0.5 rounded text-xs font-mono font-semibold bg-teal-500/10 text-teal-600 dark:text-teal-400">
                  {{ t('inventory.policy.altAvailable', { count: sp.alternativeSparesAvailable }) }}
                </span>
                <span v-else class="text-2xs text-muted-foreground">{{ t('common.words.none') }}</span>
              </td>

              <td class="p-3 text-center">
                <span
                  class="px-2.5 py-1 rounded-full text-xs font-semibold inline-flex items-center gap-1"
                  :class="{
                    'bg-emerald-500/15 text-emerald-600 dark:text-emerald-400 border border-emerald-500/20': sp.coverageStatus === 'covered',
                    'bg-blue-500/15 text-blue-600 dark:text-blue-400 border border-blue-500/20': sp.coverageStatus === 'surplus',
                    'bg-amber-500/15 text-amber-600 dark:text-amber-400 border border-amber-500/20': sp.coverageStatus === 'shortage',
                    'bg-destructive/15 text-destructive border border-destructive/20': sp.coverageStatus === 'critical'
                  }"
                >
                  <ShieldCheck v-if="sp.coverageStatus === 'covered' || sp.coverageStatus === 'surplus'" class="size-3" />
                  <AlertTriangle v-else class="size-3" />
                  <span>{{ tEnum('inventory.coverage', sp.coverageStatus) }}</span>
                </span>
              </td>

              <td class="p-3 text-right font-mono font-medium text-foreground">
                €{{ formatCurrency(sp.totalHoldingValuationEur, 'EUR') }}
              </td>

              <td class="p-3 text-right">
                <Button
                  variant="ghost"
                  size="sm"
                  @click="startEdit(sp)"
                  class="h-7 text-2xs gap-1 cursor-pointer text-muted-foreground hover:text-foreground"
                >
                  <Sliders class="size-3" />
                  <span>{{ t('inventory.policy.tune') }}</span>
                </Button>
              </td>
            </tr>
          </tbody>
        </table>
      </div>
    </div>

    <!-- Tune Policy Slide-out Drawer (Zero Blocking Backdrop) -->
    <div
      v-if="editingPolicy"
      class="fixed inset-y-0 right-0 z-50 w-full max-w-md bg-card border-l border-border shadow-2xl p-6 space-y-4 overflow-y-auto animate-in slide-in-from-right duration-200 select-none"
    >
      <div class="flex items-center justify-between pb-3 border-b border-border">
        <div>
          <h4 class="text-sm font-bold text-foreground">{{ t('inventory.policy.tuneTitle') }}</h4>
          <p class="text-xs text-muted-foreground mt-0.5">
            {{ editingPolicy.partName }} ({{ editingPolicy.machineName }})
          </p>
        </div>
        <button type="button" :aria-label="t('common.actions.close')" @click="cancelEdit" class="p-1 rounded text-muted-foreground hover:text-foreground cursor-pointer">
          <X class="size-4" />
        </button>
      </div>

      <div class="space-y-3 text-xs">
        <div class="space-y-1">
          <label class="font-semibold text-foreground">{{ t('inventory.policy.activeMachines') }}</label>
          <Input v-model.number="editActiveMachines" type="number" min="1" class="h-9 text-xs font-mono" />
        </div>

        <div class="space-y-1">
          <label class="font-semibold text-foreground">
            {{ t('inventory.policy.ratio') }}
          </label>
          <Input v-model.number="editFractionalRatio" type="number" step="0.05" min="0.05" max="2" class="h-9 text-xs font-mono" />
          <p class="text-2xs text-muted-foreground">
            {{ t('inventory.policy.formula', { machines: editActiveMachines, ratio: editFractionalRatio, result: Math.ceil(editActiveMachines * editFractionalRatio) }) }}
          </p>
        </div>

        <div class="space-y-1">
          <label class="font-semibold text-foreground">{{ t('inventory.policy.upperQty') }}</label>
          <Input v-model.number="editUpperBoundQty" type="number" min="1" :placeholder="t('inventory.policy.upperQtyPlaceholder')" class="h-9 text-xs font-mono" />
        </div>

        <div class="space-y-1">
          <label class="font-semibold text-foreground">{{ t('inventory.policy.upperCost') }}</label>
          <Input v-model.number="editUpperBoundCost" type="number" min="0" :placeholder="t('inventory.policy.upperCostPlaceholder')" class="h-9 text-xs font-mono" />
        </div>
      </div>

      <div class="flex items-center justify-end gap-2 pt-3 border-t border-border">
        <Button variant="outline" size="sm" @click="cancelEdit" class="h-8 text-xs cursor-pointer">
          {{ t('common.actions.cancel') }}
        </Button>
        <Button size="sm" @click="savePolicy" class="h-8 text-xs bg-primary text-primary-foreground hover:bg-primary/90 cursor-pointer">
          {{ t('inventory.policy.apply') }}
        </Button>
      </div>
    </div>
  </div>
</template>
