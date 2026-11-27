<script setup lang="ts">
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { ref, computed } from 'vue'
import {
  X,
  PackagePlus,
  Layers,
  QrCode,
  CheckCircle2,
  Upload,
  Camera,
  ArrowRight
} from 'lucide-vue-next'
import { toast } from 'vue-sonner'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { Input } from '~/components/ui/input'
import type { AssetTemplateDefinition } from '~/types/inventory'
import { asFetchError } from '~/utils/fetchError'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

const props = defineProps<{
  open: boolean
  templates?: AssetTemplateDefinition[]
  machines?: Array<{ id: string; name: string }>
}>()

const emit = defineEmits<{
  'close': []
  'partLogged': [part: any]
  'bulkLogged': [parts: any[]]
}>()

type IntakeMode = 'single' | 'batch' | 'scanner'
const activeMode = ref<IntakeMode>('single')

// ── 1. Single Part Intake Form ──────────────────────────────────────────────
const singleForm = ref({
  customIdentifier: '',
  name: '',
  category: 'Hardware',
  trackingType: 'serialized' as 'serialized' | 'bulk',
  condition: 'new' as 'new' | 'used' | 'donor' | 'obsolete',
  location: 'Warehouse Central / Rack 1',
  priceEur: 150,
  quantity: 1,
  minQuantity: 1,
  manufacturerName: 'Generic OEM',
  serialNumber: '',
  templateId: ''
})

const isSingleSubmitting = ref(false)
/** The selected template numbers its instances: an empty identifier gets its next number on save. */
const numberedTemplate = computed(() => !!props.templates?.find(t => t.id === singleForm.value.templateId)?.identifierPattern)

const handleTemplateSelect = (tmplId: string) => {
  singleForm.value.templateId = tmplId
  if (!props.templates) return
  const found = props.templates.find(t => t.id === tmplId)
  if (found) {
    if (found.name) singleForm.value.name = found.name
    if (found.topLevelCategory) singleForm.value.category = found.topLevelCategory
    if (found.fixedFields?.manufacturer) singleForm.value.manufacturerName = String(found.fixedFields.manufacturer)
    // A numbered template's identifier is reserved in the backend on save (next-identifier), not guessed here.
    if (found.identifierPattern) singleForm.value.customIdentifier = ''
  }
}

const submitSinglePart = () => {
  isSingleSubmitting.value = true
  try {
    const payload = {
      id: `prt-${Date.now()}`,
      customIdentifier: singleForm.value.customIdentifier
        || (numberedTemplate.value ? undefined : `PRT-${Math.floor(1000 + Math.random() * 9000)}`),
      templateId: singleForm.value.templateId || undefined,
      name: singleForm.value.name || 'New Industrial Component',
      displayName: singleForm.value.name || 'New Industrial Component',
      category: singleForm.value.category,
      trackingType: singleForm.value.trackingType,
      condition: singleForm.value.condition,
      operationalState: 'working',
      location: singleForm.value.location,
      priceEur: Number(singleForm.value.priceEur) || 0,
      estimatedResellPriceEur: Number(singleForm.value.priceEur) || 0,
      quantity: Number(singleForm.value.quantity) || 1,
      minQuantity: Number(singleForm.value.minQuantity) || 1,
      manufacturer: { name: singleForm.value.manufacturerName || 'OEM' },
      serialNumber: singleForm.value.serialNumber || (singleForm.value.trackingType === 'serialized' ? `SN-${Date.now()}` : undefined),
      createdAt: new Date().toISOString(),
      updatedAt: new Date().toISOString()
    }

    emit('partLogged', payload)
    toast.success(t('inventory.intake.registered', { name: payload.displayName, id: payload.customIdentifier || t('inventory.intake.nextNumber') }))
    // Reset form
    singleForm.value.name = ''
    singleForm.value.customIdentifier = ''
    singleForm.value.serialNumber = ''
  } catch (caught) {
    const err = asFetchError(caught)
    toast.error(err?.message || t('inventory.intake.registerFailed'))
  } finally {
    isSingleSubmitting.value = false
  }
}

// ── 2. Batch & Document AI Intake ───────────────────────────────────────────
const rawBatchInput = ref(`[
  { "customIdentifier": "SMC-PNEU-VALVE-01", "name": "SMC 5-Port Solenoid Valve", "category": "Hardware", "quantity": 10, "priceEur": 85, "location": "Crib 3B" },
  { "customIdentifier": "KEYENCE-LR-TB-02", "name": "Keyence Laser Sensor Head", "category": "Hardware", "quantity": 2, "priceEur": 420, "location": "Cabinet A" }
]`)
const batchItemsCount = computed(() => {
  try {
    const parsed = JSON.parse(rawBatchInput.value)
    return Array.isArray(parsed) ? parsed.length : 0
  } catch {
    return 0
  }
})

const submitBatchIntake = () => {
  try {
    const parsed = JSON.parse(rawBatchInput.value)
    if (Array.isArray(parsed) && parsed.length > 0) {
      emit('bulkLogged', parsed)
      toast.success(t('inventory.intake.batchImported', { count: parsed.length }))
    } else {
      toast.error(t('inventory.intake.batchEmpty'))
    }
  } catch (caught) {
    const e = asFetchError(caught)
    console.error('Invalid JSON batch payload', caught)
    toast.error(t('inventory.intake.batchInvalid', { reason: e.message }))
  }
}

// ── 3. Barcode / QR Optical Scanner ────────────────────────────────────────
const scannedCode = ref('')
const templateOptions = computed(() => (props.templates ?? []).map(tpl => ({ id: tpl.id, label: `${tpl.name} (${tpl.topLevelCategory})` })))
const trackingOptions = computed(() => [
  { value: 'serialized', label: tEnum('inventory.trackingOption', 'serialized') },
  { value: 'bulk', label: tEnum('inventory.trackingOption', 'bulk') }
])
const scanSimulateList = ['IPC-1001', 'FST-VLV-M5', 'BOSCH-SERVO-REX', 'SICK-W16-SENSOR']

const handleSimulatedScan = (code: string) => {
  scannedCode.value = code
  singleForm.value.customIdentifier = code
  activeMode.value = 'single'
}
</script>

<template>
  <div v-if="open" class="fixed inset-y-0 right-0 z-50 w-full max-w-xl bg-card border-l border-border shadow-2xl flex flex-col select-none animate-in slide-in-from-right duration-200">
    <!-- Drawer Top Header -->
    <div class="p-4 border-b border-border bg-muted/30 flex items-center justify-between">
      <div class="flex items-center gap-2.5">
        <PackagePlus class="w-4 h-4 shrink-0 text-muted-foreground" />
        <div>
          <h2 class="text-sm font-bold text-foreground">{{ t('inventory.intake.title') }}</h2>
          <p class="text-2xs text-muted-foreground">{{ t('inventory.intake.subtitle') }}</p>
        </div>
      </div>

      <div class="flex items-center gap-2">
        <NuxtLink
          to="/dashboard/inventory/new"
          @click="emit('close')"
          class="text-xs font-semibold text-primary hover:underline flex items-center gap-1 px-2.5 py-1 rounded-lg bg-primary/10 border border-primary/20 transition-colors"
          :title="t('inventory.intake.fullPageTitle')"
        >
          <span>{{ t('inventory.intake.fullPage') }}</span>
          <ArrowRight class="w-3 h-3" />
        </NuxtLink>

        <button
          type="button"
          @click="emit('close')"
          class="p-1 rounded-lg text-muted-foreground hover:text-foreground hover:bg-muted transition-colors cursor-pointer"
          :title="t('inventory.intake.close')"
        >
          <X class="w-4 h-4" />
        </button>
      </div>
    </div>

    <!-- Mode Selector Tabs -->
    <div class="px-4 pt-3 pb-2 bg-muted/10 border-b border-border">
      <div class="flex items-center p-1 bg-muted/50 rounded-lg border border-border gap-1">
        <button
          type="button"
          @click="activeMode = 'single'"
          class="flex-1 py-1.5 px-3 text-xs font-semibold rounded-md transition-colors cursor-pointer flex items-center justify-center gap-1.5"
          :class="activeMode === 'single' ? 'bg-background text-foreground font-bold' : 'text-muted-foreground hover:text-foreground'"
        >
          <PackagePlus class="w-3.5 h-3.5 text-primary" />
          <span>{{ t('inventory.intake.single') }}</span>
        </button>

        <button
          type="button"
          @click="activeMode = 'batch'"
          class="flex-1 py-1.5 px-3 text-xs font-semibold rounded-md transition-colors cursor-pointer flex items-center justify-center gap-1.5"
          :class="activeMode === 'batch' ? 'bg-background text-foreground font-bold' : 'text-muted-foreground hover:text-foreground'"
        >
          <Layers class="w-3.5 h-3.5 text-cyan-400" />
          <span>{{ t('inventory.intake.batch') }}</span>
        </button>

        <button
          type="button"
          @click="activeMode = 'scanner'"
          class="flex-1 py-1.5 px-3 text-xs font-semibold rounded-md transition-colors cursor-pointer flex items-center justify-center gap-1.5"
          :class="activeMode === 'scanner' ? 'bg-background text-foreground font-bold' : 'text-muted-foreground hover:text-foreground'"
        >
          <QrCode class="w-3.5 h-3.5 text-emerald-400" />
          <span>{{ t('inventory.intake.scan') }}</span>
        </button>
      </div>
    </div>

    <!-- Mode Content -->
    <div class="flex-1 overflow-y-auto p-5">
      <!-- 1. Single Item Registration -->
      <div v-if="activeMode === 'single'" class="space-y-4 text-xs">
        <!-- Blueprint Template Selector -->
        <div v-if="templates?.length" class="p-3 rounded-lg bg-muted/20 border border-border space-y-1.5">
          <label class="font-bold text-2xs text-muted-foreground block">
            {{ t('inventory.intake.template') }}
          </label>
          <SearchableSelect
            :model-value="singleForm.templateId"
            @update:model-value="handleTemplateSelect($event)"
            :aria-label="t('inventory.intake.template')"
            :options="templateOptions"
            :placeholder="t('inventory.intake.templateNone')"
            clearable
            empty-value=""
            size="sm"
            class="font-mono"
          />
        </div>

        <div class="grid grid-cols-2 gap-3">
          <div>
            <label class="font-bold text-2xs text-muted-foreground block mb-1">
              {{ t('inventory.intake.identifier') }}
            </label>
            <Input
              v-model="singleForm.customIdentifier"
              :placeholder="t('inventory.intake.identifierPlaceholder')"
              class="font-mono text-xs"
            />
          </div>

          <div>
            <label class="font-bold text-2xs text-muted-foreground block mb-1">
              {{ t('inventory.intake.manufacturer') }}
            </label>
            <Input
              v-model="singleForm.manufacturerName"
              :placeholder="t('inventory.intake.manufacturerPlaceholder')"
              class="text-xs"
            />
          </div>
        </div>

        <div>
          <label class="font-bold text-2xs text-muted-foreground block mb-1">
            {{ t('inventory.intake.name') }}
          </label>
          <Input
            v-model="singleForm.name"
            :placeholder="t('inventory.intake.namePlaceholder')"
            class="text-xs font-medium"
          />
        </div>

        <div class="grid grid-cols-3 gap-3">
          <div>
            <label class="font-bold text-2xs text-muted-foreground block mb-1">
              {{ t('inventory.inspector.tracking') }}
            </label>
            <SegmentedControl
              v-model="singleForm.trackingType"
              :aria-label="t('inventory.inspector.tracking')"
              :options="trackingOptions"
              block
              class="font-mono"
            />
          </div>

          <div>
            <label class="font-bold text-2xs text-muted-foreground block mb-1">
              {{ t('inventory.intake.quantity') }}
            </label>
            <input
              v-model.number="singleForm.quantity"
              type="number"
              min="1"
              class="w-full bg-background border border-border rounded-lg px-2.5 py-2 font-mono font-bold text-xs text-foreground focus:outline-none focus:border-primary"
            />
          </div>

          <div>
            <label class="font-bold text-2xs text-muted-foreground block mb-1">
              {{ t('inventory.intake.minThreshold') }}
            </label>
            <input
              v-model.number="singleForm.minQuantity"
              type="number"
              min="0"
              class="w-full bg-background border border-border rounded-lg px-2.5 py-2 font-mono font-bold text-xs text-foreground focus:outline-none focus:border-primary"
            />
          </div>
        </div>

        <div class="grid grid-cols-2 gap-3">
          <div>
            <label class="font-bold text-2xs text-muted-foreground block mb-1">
              {{ t('inventory.intake.price') }}
            </label>
            <input
              v-model.number="singleForm.priceEur"
              type="number"
              min="0"
              step="0.01"
              class="w-full bg-background border border-border rounded-lg px-3 py-2 font-mono font-bold text-xs text-foreground focus:outline-none focus:border-primary"
            />
          </div>

          <div>
            <label class="font-bold text-2xs text-muted-foreground block mb-1">
              {{ t('inventory.inspector.storageBin') }}
            </label>
            <Input
              v-model="singleForm.location"
              :placeholder="t('inventory.inspector.storageBinPlaceholder')"
              class="font-mono text-xs"
            />
          </div>
        </div>

        <div v-if="singleForm.trackingType === 'serialized'">
          <label class="font-bold text-2xs text-muted-foreground block mb-1">
            {{ t('inventory.intake.serial') }}
          </label>
          <Input
            v-model="singleForm.serialNumber"
            :placeholder="t('inventory.intake.serialPlaceholder')"
            class="font-mono text-xs"
          />
        </div>

        <div class="pt-4">
          <Button
            @click="submitSinglePart"
            :disabled="!singleForm.name.trim() || isSingleSubmitting"
            class="w-full bg-primary text-primary-foreground font-bold text-xs gap-2 cursor-pointer"
          >
            <CheckCircle2 class="w-4 h-4" />
            <span>{{ t('inventory.intake.submit') }}</span>
          </Button>
        </div>
      </div>

      <!-- 2. Batch / Document AI Intake -->
      <div v-else-if="activeMode === 'batch'" class="space-y-4 text-xs">
        <div class="p-3 rounded-lg bg-cyan-950/20 border border-cyan-500/30 text-cyan-400 text-xs flex items-start gap-2">
          <Layers class="w-4 h-4 shrink-0 mt-0.5 text-cyan-400" />
          <div>
            <strong class="font-bold">{{ t('inventory.intake.batchTitle') }}</strong>
            <p class="text-xs text-cyan-300/80 mt-0.5">
              {{ t('inventory.intake.batchHint') }}
            </p>
          </div>
        </div>

        <div>
          <div class="flex items-center justify-between mb-1">
            <label class="font-bold text-2xs text-muted-foreground">
              {{ t('inventory.intake.batchJson') }}
            </label>
            <span class="font-mono text-xs" :class="batchItemsCount ? 'text-emerald-400 font-bold' : 'text-muted-foreground'">
              {{ t('inventory.intake.detected', { count: batchItemsCount }) }}
            </span>
          </div>
          <textarea
            v-model="rawBatchInput"
            rows="10"
            class="w-full bg-background border border-border rounded-lg p-3 font-mono text-xs text-foreground focus:outline-none focus:border-cyan-500"
          />
        </div>

        <div>
          <Button
            @click="submitBatchIntake"
            :disabled="batchItemsCount === 0"
            class="w-full bg-cyan-600 hover:bg-cyan-500 text-white font-bold text-xs gap-2 cursor-pointer"
          >
            <Upload class="w-4 h-4" />
            <span>{{ t('inventory.intake.batchSubmit', { count: batchItemsCount }) }}</span>
          </Button>
        </div>
      </div>

      <!-- 3. Optical Barcode Scanner -->
      <div v-else-if="activeMode === 'scanner'" class="space-y-4 text-xs">
        <div class="p-6 rounded-lg bg-muted/20 border-2 border-dashed border-border text-center space-y-3">
          <Camera class="w-6 h-6 shrink-0 text-emerald-400" />
          <div>
            <h4 class="font-bold text-foreground">{{ t('inventory.intake.cameraReady') }}</h4>
            <p class="text-2xs text-muted-foreground mt-0.5">{{ t('inventory.intake.cameraHint') }}</p>
          </div>

          <div class="pt-2">
            <Badge variant="outline" class="font-mono text-xs px-2.5 py-1 text-emerald-400 border-emerald-500/40 bg-emerald-500/5">
              {{ t('inventory.intake.listening') }}
            </Badge>
          </div>
        </div>

        <!-- Simulation Quick-Select Chips -->
        <div class="p-3 rounded-lg bg-muted/20 border border-border space-y-2">
          <span class="text-2xs font-mono text-muted-foreground block font-bold">
            {{ t('inventory.intake.simulate') }}
          </span>
          <div class="flex flex-wrap gap-2">
            <button
              v-for="code in scanSimulateList"
              :key="code"
              type="button"
              @click="handleSimulatedScan(code)"
              class="px-2.5 py-1 rounded-md bg-muted border border-border text-xs font-mono text-foreground hover:border-primary hover:text-primary transition-colors cursor-pointer"
            >
              {{ code }}
            </button>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>
