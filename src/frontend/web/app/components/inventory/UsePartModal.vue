<script setup lang="ts">
import { Sheet, SheetContent, SheetTitle } from '~/components/ui/sheet'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { ref, computed, watch } from 'vue'
import {
  X,
  Send,
  AlertTriangle,
  Building,
  Briefcase,
  Layers,
  User,
  FileText,
  Boxes,
  CheckCircle2,
  Cpu,
  Barcode,
  HelpCircle
} from 'lucide-vue-next'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import type { InventoryPart, PartUsageCostCenter } from '~/types/inventory'
import { usePartsInventory } from '~/composables/usePartsInventory'
import { asFetchError } from '~/utils/fetchError'

const props = defineProps<{
  open: boolean
  part: InventoryPart | null
}>()

const emit = defineEmits<{
  (e: 'update:open', val: boolean): void
  (
    e: 'used',
    data: {
      partId: string
      costCenter: PartUsageCostCenter
      quantity: number
      isSerializeOnUse?: boolean
      machineId?: string
      machineName?: string
      justification?: string
      serialNumber?: string
      wbsElement?: string
    }
  ): void
}>()

const { indexedFields, fetchIndexedFields } = usePartsInventory()

const isSerializeOnUse = ref(false)
const selectedMachineId = ref('')
const justification = ref('')
const serialNumber = ref('')
const wbsElement = ref('')

const form = ref<PartUsageCostCenter & { quantity: number }>({
  prodLine: '',
  project: '',
  department: '',
  technician: '',
  notes: '',
  quantity: 1
})

const errorMessage = ref('')
const isSubmitting = ref(false)
const showSuccess = ref(false)

// Production lines are the plant's machine groups (`/api/machine-groups`), not a built-in list; departments are typed.
const productionLines = ref<string[]>([])
async function loadProductionLines() {
  try {
    const groups = await $fetch<Array<{ name?: string | null }>>('/api/machine-groups')
    productionLines.value = [...new Set((Array.isArray(groups) ? groups : []).map(g => (g.name || '').trim()).filter(Boolean))].sort((a, b) => a.localeCompare(b))
  } catch {
    productionLines.value = []
  }
}

watch(
  () => props.open,
  async (val) => {
    if (val) {
      errorMessage.value = ''
      showSuccess.value = false
      isSerializeOnUse.value = false
      selectedMachineId.value = props.part?.linkedMachineId || ''
      justification.value = ''
      serialNumber.value = ''
      wbsElement.value = ''
      form.value = {
        prodLine: '',
        project: '',
        department: '',
        technician: '',
        notes: '',
        quantity: 1
      }
      await Promise.all([fetchIndexedFields(), loadProductionLines()])
    }
  },
  // The detail page mounts the dialog already open (v-if), so the form is filled on mount too:
  // without this it opened empty there.
  { immediate: true }
)

const hasCostCenter = computed(() => {
  return Boolean(
    (form.value.prodLine && form.value.prodLine.trim().length > 0) ||
    (form.value.project && form.value.project.trim().length > 0) ||
    (form.value.department && form.value.department.trim().length > 0)
  )
})

const hasMachineOrJustification = computed(() => {
  const hasMachine = Boolean(selectedMachineId.value && selectedMachineId.value.trim().length > 0)
  const hasJust = Boolean(justification.value && justification.value.trim().length > 0)
  return hasMachine || hasJust
})

const isFormValid = computed(() => {
  // If serialize-on-use is active, mandatory linkage OR justification is required
  if (isSerializeOnUse.value && !hasMachineOrJustification.value) {
    return false
  }
  return hasCostCenter.value && form.value.quantity > 0
})

const handleSubmit = async () => {
  if (!props.part) return

  if (isSerializeOnUse.value && !hasMachineOrJustification.value) {
    errorMessage.value = 'Mandatory linkage required: select an installed machine OR provide a documented text justification.'
    return
  }

  if (!hasCostCenter.value) {
    errorMessage.value = 'Mandatory cost center tagging required: provide at least one of Production Line, Project, or Department.'
    return
  }

  if (!isSerializeOnUse.value && props.part.trackingType === 'bulk' && form.value.quantity > props.part.quantity) {
    errorMessage.value = `Cannot use ${form.value.quantity} items. Stock has only ${props.part.quantity} units available.`
    return
  }

  isSubmitting.value = true
  errorMessage.value = ''

  try {
    const selectedMachine = indexedFields.value.machines.find(m => m.id === selectedMachineId.value)

    emit('used', {
      partId: props.part.id,
      costCenter: {
        prodLine: form.value.prodLine?.trim() || undefined,
        project: form.value.project?.trim() || undefined,
        department: form.value.department?.trim() || undefined,
        technician: form.value.technician?.trim() || undefined,
        notes: form.value.notes?.trim() || undefined
      },
      quantity: isSerializeOnUse.value ? 1 : (props.part.trackingType === 'serialized' ? 1 : form.value.quantity),
      isSerializeOnUse: isSerializeOnUse.value,
      machineId: selectedMachineId.value || undefined,
      machineName: selectedMachine?.name || undefined,
      justification: justification.value.trim() || undefined,
      serialNumber: serialNumber.value.trim() || undefined,
      wbsElement: wbsElement.value.trim() || undefined
    })

    // The page closes the sheet once the server took the movement (and says so); on a refusal it stays open
    // with the input, so no success is shown here before the answer.
  } catch (caught) {
    const err = asFetchError(caught)
    errorMessage.value = err.message || 'Failed to use part.'
  } finally {
    isSubmitting.value = false
  }
}
</script>

<template>
  <!-- A real dialog sheet (r9 A5): Escape and the overlay close it, focus stays inside and returns to the opener. -->
  <Sheet :open="open" @update:open="(value: boolean) => emit('update:open', value)">
    <SheetContent side="right" hide-close :aria-describedby="undefined" class="w-full sm:max-w-lg p-0 gap-0 bg-card flex flex-col" data-testid="UsePartModal-sheet">
      <!-- Header -->
      <div class="flex items-center justify-between px-6 py-4 border-b border-border bg-muted/30">
        <div class="flex items-center gap-3">
          <Send class="size-5 shrink-0 text-amber-500" />
          <div>
            <SheetTitle class="text-base font-semibold text-foreground">
              {{ isSerializeOnUse ? 'Serialize on Use (Dynamic Conversion)' : 'Use Part / Consume from Stock' }}
            </SheetTitle>
            <p class="text-xs text-muted-foreground mt-0.5">
              Requires mandatory cost center tagging and machine linkage validation
            </p>
          </div>
        </div>
        <button
          type="button"
          @click="emit('update:open', false)"
          class="p-1 rounded-lg text-muted-foreground hover:text-foreground hover:bg-muted transition-colors cursor-pointer"
        >
          <X class="size-5" />
        </button>
      </div>

      <!-- Part Summary Banner -->
      <div v-if="part" class="px-6 py-3 bg-muted/20 border-b border-border flex items-center justify-between text-xs">
        <div class="flex items-center gap-2">
          <span class="font-mono font-bold text-primary">{{ part.customIdentifier }}</span>
          <span class="text-foreground font-medium truncate max-w-[200px]">{{ part.name }}</span>
        </div>
        <div class="flex items-center gap-2">
          <span class="px-2 py-0.5 rounded text-xs font-semibold"
                :class="part.trackingType === 'serialized' ? 'bg-teal-500/15 text-teal-600 dark:text-teal-400' : 'bg-muted text-muted-foreground'">
            {{ part.trackingType }}
          </span>
          <span class="font-mono text-muted-foreground">Avail: {{ part.quantity }}</span>
        </div>
      </div>

      <!-- Form Body -->
      <form @submit.prevent="handleSubmit" class="p-6 space-y-4 overflow-y-auto flex-1 custom-scrollbar">
        <!-- Error Banner -->
        <div v-if="errorMessage" class="p-3 rounded-lg bg-destructive/10 border border-destructive/20 text-destructive text-xs flex items-center gap-2">
          <AlertTriangle class="size-4 shrink-0" />
          <span>{{ errorMessage }}</span>
        </div>

        <div v-if="showSuccess" class="p-3 rounded-lg bg-emerald-500/10 border border-emerald-500/20 text-emerald-600 dark:text-emerald-400 text-xs flex items-center gap-2">
          <CheckCircle2 class="size-4 shrink-0" />
          <span>Part successfully allocated and cost center recorded!</span>
        </div>

        <!-- Mode Toggle for Bulk Items: Standard vs Serialize On Use -->
        <div v-if="part?.trackingType === 'bulk'" class="p-3 rounded-lg bg-muted/40 border border-border flex items-center justify-between gap-3">
          <div class="flex items-center gap-2.5">
            <Cpu class="size-4 text-primary" />
            <div>
              <div class="text-xs font-semibold text-foreground">Serialize on Use</div>
              <div class="text-2xs text-muted-foreground">Convert 1 bulk unit into a discrete machine-linked asset</div>
            </div>
          </div>
          <button
            type="button"
            @click="isSerializeOnUse = !isSerializeOnUse"
            class="px-3 py-1 rounded-md text-xs font-semibold transition-colors cursor-pointer"
            :class="isSerializeOnUse ? 'bg-primary text-primary-foreground' : 'bg-secondary text-secondary-foreground hover:bg-secondary/80'"
          >
            {{ isSerializeOnUse ? 'Active' : 'Enable' }}
          </button>
        </div>

        <!-- Machine Linkage OR Justification -->
        <div class="p-3.5 rounded-lg border space-y-3" :class="isSerializeOnUse ? 'bg-primary/5 border-primary/20' : 'bg-muted/20 border-border'">
          <div class="flex items-center justify-between text-xs font-semibold" :class="isSerializeOnUse ? 'text-primary' : 'text-foreground'">
            <span class="flex items-center gap-1.5">
              <Cpu class="size-3.5" />
              <span>Machine Linkage & Allocation</span>
            </span>
            <span v-if="isSerializeOnUse" class="text-xs text-destructive font-bold">Mandatory Machine OR Reason</span>
          </div>

          <div class="space-y-1.5">
            <Label class="text-xs text-foreground">Target Machine (from active registry)</Label>
            <SearchableSelect
              v-model="selectedMachineId"
              aria-label="Target Machine (from active registry)"
              :options="indexedFields.machines.map(m => ({ id: m.id, label: m.name }))"
              placeholder="Select target machine (optional if justification given)..."
              clearable
              empty-value=""
            />
          </div>

          <div class="space-y-1.5">
            <Label class="text-xs text-foreground">Non-Machine Allocation Justification</Label>
            <Input
              v-model="justification"
              placeholder="e.g. Off-line test bench, training rig, or custom line fixture"
              class="h-9 text-xs"
            />
          </div>

          <!-- Dynamic Serial Number Input for Serialize on Use -->
          <div v-if="isSerializeOnUse" class="space-y-1.5 pt-2 border-t border-border/50">
            <Label class="text-xs text-foreground flex items-center gap-1.5">
              <Barcode class="size-3.5 text-primary" />
              <span>Assigned Serial Number / Barcode Scan</span>
            </Label>
            <Input
              v-model="serialNumber"
              placeholder="Scan or type the unit's serial number"
              class="h-9 text-xs font-mono"
            />
          </div>
        </div>

        <!-- Cost Center Policy Banner -->
        <div class="p-2.5 rounded-lg bg-primary/5 border border-primary/20 text-primary text-xs">
          <span class="font-semibold">Cost Center Accounting Policy:</span>
          At least one cost center tagging field is strictly mandatory: Production Line, Project ID, or Department (OR relation).
        </div>

        <!-- Production Line -->
        <div class="space-y-1.5">
          <Label class="text-xs font-semibold flex items-center justify-between text-foreground">
            <span class="flex items-center gap-1.5">
              <Layers class="size-3.5 text-primary" />
              <span>Production Line</span>
            </span>
            <span class="text-2xs text-muted-foreground font-normal">OR relation</span>
          </Label>
          <SearchableSelect
            v-model="form.prodLine"
            aria-label="Production Line OR relation"
            :options="productionLines.map(line => ({ id: line, label: line }))"
            placeholder="Select target production line (optional)..."
            clearable
            empty-value=""
          />
        </div>

        <!-- Project ID -->
        <div class="space-y-1.5">
          <Label class="text-xs font-semibold flex items-center justify-between text-foreground">
            <span class="flex items-center gap-1.5">
              <Briefcase class="size-3.5 text-primary" />
              <span>Project Identifier / Cost Code</span>
            </span>
            <span class="text-2xs text-muted-foreground font-normal">OR relation</span>
          </Label>
          <Input
            v-model="form.project"
            placeholder="e.g. PRJ-2026-NMC-STACKING or LINE1-UPGRADE"
            class="h-9 text-xs font-mono"
          />
        </div>

        <!-- Department -->
        <div class="space-y-1.5">
          <Label class="text-xs font-semibold flex items-center justify-between text-foreground">
            <span class="flex items-center gap-1.5">
              <Building class="size-3.5 text-primary" />
              <span>Department</span>
            </span>
            <span class="text-2xs text-muted-foreground font-normal">OR relation</span>
          </Label>
          <Input
            v-model="form.department"
            aria-label="Department OR relation"
            placeholder="e.g. Mechanical maintenance (optional)"
            class="h-9 text-xs"
          />
        </div>

        <!-- WBS Element (Work Breakdown Structure for Financial Auditing) -->
        <div class="space-y-1.5">
          <Label class="text-xs font-semibold flex items-center gap-1.5 text-foreground">
            <HelpCircle class="size-3.5 text-muted-foreground" />
            <span>WBS Element (Optional Financial Audit)</span>
          </Label>
          <Input
            v-model="wbsElement"
            placeholder="e.g. WBS-HU-2026-AUT-441"
            class="h-9 text-xs font-mono"
          />
        </div>

        <!-- Quantity (if bulk and NOT serializing on use) -->
        <div v-if="part?.trackingType === 'bulk' && !isSerializeOnUse" class="space-y-1.5">
          <Label class="text-xs font-semibold flex items-center gap-1.5 text-foreground">
            <Boxes class="size-3.5 text-primary" />
            <span>Quantity to Consume <span class="text-destructive">*</span></span>
          </Label>
          <Input
            v-model.number="form.quantity"
            type="number"
            min="1"
            :max="part?.quantity || 1"
            class="h-9 text-xs font-mono"
            required
          />
          <p class="text-2xs text-muted-foreground">
            Available in warehouse: {{ part?.quantity }} units
          </p>
        </div>

        <!-- Technician / User Assigned -->
        <div class="space-y-1.5">
          <Label class="text-xs font-semibold flex items-center gap-1.5 text-foreground">
            <User class="size-3.5 text-muted-foreground" />
            <span>Technician / Authorized Requester</span>
          </Label>
          <Input
            v-model="form.technician"
            placeholder="e.g. Elena Rostova or Gábor Varga"
            class="h-9 text-xs"
          />
        </div>

        <!-- Notes / Ticket Reference -->
        <div class="space-y-1.5">
          <Label class="text-xs font-semibold flex items-center gap-1.5 text-foreground">
            <FileText class="size-3.5 text-muted-foreground" />
            <span>Maintenance Ticket / Reason</span>
          </Label>
          <Input
            v-model="form.notes"
            placeholder="e.g. Emergency spindle replacement for Ticket TCK-1092"
            class="h-9 text-xs"
          />
        </div>
      </form>

      <!-- Footer -->
      <div class="flex items-center justify-end gap-3 px-6 py-4 border-t border-border bg-muted/20">
        <Button
          type="button"
          variant="outline"
          size="sm"
          @click="emit('update:open', false)"
          class="text-xs h-8 cursor-pointer"
        >
          Cancel
        </Button>
        <Button
          type="button"
          size="sm"
          :disabled="!isFormValid || isSubmitting"
          @click="handleSubmit"
          class="bg-amber-600 hover:bg-amber-700 text-white text-xs h-8 gap-1.5 cursor-pointer disabled:opacity-50"
        >
          <Send class="size-3.5" />
          <span>{{ isSerializeOnUse ? 'Serialize & Deploy' : 'Confirm Use Part' }}</span>
        </Button>
      </div>
    </SheetContent>
  </Sheet>
</template>
