<script setup lang="ts">
import { ChipGroup } from '~/components/ui/chip'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { ref, computed, onMounted } from 'vue'
import { toast } from 'vue-sonner'
import {
  PackagePlus,
  Boxes,
  Cpu,
  FileSpreadsheet,
  Upload,
  ArrowLeft,
  CheckCircle2,
  AlertTriangle,
  Building,
  Barcode,
  Plus,
  Trash2,
  Hash,
  FileText,
  RotateCcw,
  ShieldCheck,
  SlidersHorizontal
} from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { Input } from '~/components/ui/input'
import { Label } from '~/components/ui/label'
import { usePartsInventory } from '~/composables/usePartsInventory'
import type { InventoryPart, PartLifecycleCondition, PartOperationalState } from '~/types/inventory'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'
import { useAppI18n } from '~/composables/useAppI18n'

definePageMeta({
  layout: 'shadcn-dashboard'
})

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

const router = typeof useRouter === 'function' ? useRouter() : null
const navigate = (path: string) => {
  if (router?.push) {
    router.push(path)
  } else if (typeof navigateTo === 'function') {
    navigateTo(path)
  }
}

const {
  templates,
  indexedFields,
  fetchTemplates,
  fetchIndexedFields,
  logPart,
  bulkLogParts
} = usePartsInventory()

// Intake Mode: Single Asset Intake vs Batch CSV/JSON Import
type IntakeMode = 'single' | 'batch'
const activeMode = ref<IntakeMode>('single')

// Currencies
const currencies = ['EUR', 'USD', 'HUF'] as const
type Currency = typeof currencies[number]
const selectedCurrency = ref<Currency>('EUR')
const exchangeRates: Record<Currency, number> = {
  EUR: 1.0,
  USD: 1.08,
  HUF: 400.0
}

// ─────────────────────────────────────────────────────────────────────────────
// 1. SINGLE ITEM INTAKE FORM
// ─────────────────────────────────────────────────────────────────────────────
const selectedTemplateId = ref('')

const singleForm = ref({
  sku: '',
  name: '',
  description: '',
  classification: 'Hardware' as 'Hardware' | 'Software' | 'Spare Part',
  trackingType: 'serialized' as 'serialized' | 'bulk',
  condition: 'new' as 'new' | 'used' | 'donor' | 'obsolete' | 'scrap',
  operationalState: 'working' as 'working' | 'in_service' | 'evaluation' | 'broken',
  serialNumber: '',
  // Every value starts empty: the examples are placeholders, never values a hurried user saves (r9 B1).
  location: '',
  quantity: 1,
  minSafetyStock: 2,
  maxSafetyStock: 10,
  manufacturerName: '',
  supplierName: '',
  purchasePrice: undefined as number | undefined,
  specs: [] as Array<{ key: string; value: string }>,
  schemaValues: {} as Record<string, any>
})

const isSingleSubmitting = ref(false)
// The empty name is not reported on a form nobody has typed into yet: only once the field was
// edited or left (the Save button stays disabled either way).
const nameTouched = ref(false)

// Instant Validation Feedback
const singleErrors = computed(() => {
  const errors: Record<string, string> = {}
  // From a numbered template the identifier may stay empty: the backend reserves the next one on save.
  if (!singleForm.value.sku.trim() && !templateNumbersIdentifier.value) {
    errors.sku = t('inventory.new.errSku')
  }
  if (!singleForm.value.name.trim()) {
    errors.name = t('inventory.new.errName')
  }
  if (singleForm.value.quantity < 1) {
    errors.quantity = t('inventory.new.errQuantity')
  }
  if (singleForm.value.minSafetyStock < 0) {
    errors.minSafetyStock = t('inventory.new.errSafetyStock')
  }
  if ((singleForm.value.purchasePrice ?? 0) < 0) {
    errors.purchasePrice = t('inventory.new.errPrice')
  }
  if (singleForm.value.trackingType === 'serialized' && !singleForm.value.serialNumber.trim()) {
    errors.serialNumber = t('inventory.new.errSerial')
  }
  return errors
})

/** The classification as shown (the value sent stays `Hardware`, `Software` or `Spare Part`). */
const classificationLabel = computed(() => singleForm.value.classification === 'Spare Part'
  ? t('inventory.new.sparePart')
  : tEnum('inventory.category', singleForm.value.classification))

const isSingleFormValid = computed(() => Object.keys(singleErrors.value).length === 0)

// Quick SKU Generator
const generateSku = () => {
  const prefix = singleForm.value.classification === 'Hardware'
    ? 'HW'
    : singleForm.value.classification === 'Software'
      ? 'SW'
      : 'SP'
  const randomNum = Math.floor(1000 + Math.random() * 9000)
  singleForm.value.sku = `${prefix}-${randomNum}`
}

// Quick Serial Generator
const generateSerialNumber = () => {
  const yr = new Date().getFullYear()
  const rand = Math.floor(100000 + Math.random() * 900000)
  singleForm.value.serialNumber = `SN-${yr}-${rand}`
}

// Specs Management
const addSpec = () => {
  singleForm.value.specs.push({ key: '', value: '' })
}

const removeSpec = (index: number) => {
  singleForm.value.specs.splice(index, 1)
}

// Template Application
const selectedTemplate = computed(() => {
  if (!selectedTemplateId.value) return null
  return templates.value.find(tmpl => tmpl.id === selectedTemplateId.value) || null
})
/** The selected template numbers its instances (`IPC-{number}`): an empty SKU gets the next number on save. */
const templateNumbersIdentifier = computed(() => !!selectedTemplate.value?.identifierPattern)
const skuPlaceholder = computed(() => templateNumbersIdentifier.value
  ? t('inventory.new.skuAuto', { pattern: selectedTemplate.value!.identifierPattern.replace('{number}', '####') })
  : t('inventory.new.skuPlaceholder'))

const handleTemplateChange = (templateId: string) => {
  selectedTemplateId.value = templateId
  if (!templateId) return

  const tmpl = templates.value.find(candidate => candidate.id === templateId)
  if (!tmpl) return

  // Inherit specifications & classifications
  if (tmpl.name) singleForm.value.name = tmpl.name
  if (tmpl.description) singleForm.value.description = tmpl.description
  if (tmpl.topLevelCategory) {
    singleForm.value.classification = tmpl.topLevelCategory === 'Hardware' ? 'Hardware' : 'Software'
  }

  // Identifier from the template's pattern: not guessed here (two intakes would get the same number);
  // left empty, the BFF reserves the next one atomically in the backend (next-identifier) on save.
  if (tmpl.identifierPattern) singleForm.value.sku = ''

  // Inherit fixed specs
  if (tmpl.fixedFields) {
    if (tmpl.fixedFields.manufacturer) {
      singleForm.value.manufacturerName = String(tmpl.fixedFields.manufacturer)
    }
    if (tmpl.fixedFields.supplier) {
      singleForm.value.supplierName = String(tmpl.fixedFields.supplier)
    }
    if (tmpl.fixedFields.basePriceEur !== undefined) {
      singleForm.value.purchasePrice = tmpl.fixedFields.basePriceEur
    }

    if (tmpl.fixedFields.specs && typeof tmpl.fixedFields.specs === 'object') {
      const inheritedSpecs: Array<{ key: string; value: string }> = []
      for (const [k, v] of Object.entries(tmpl.fixedFields.specs)) {
        if (k && v !== undefined) {
          inheritedSpecs.push({ key: k, value: String(v) })
        }
      }
      if (inheritedSpecs.length > 0) {
        singleForm.value.specs = inheritedSpecs
      }
    }
  }

  // Reset & prepare schema fields
  singleForm.value.schemaValues = {}
  if (tmpl.instanceSpecificFieldsSchema && Array.isArray(tmpl.instanceSpecificFieldsSchema)) {
    for (const field of tmpl.instanceSpecificFieldsSchema) {
      singleForm.value.schemaValues[field.key] = field.defaultValue || ''
    }
  }

  toast.info(t('inventory.new.inherited', { name: tmpl.name }))
}

// Price Conversion
const convertedPrice = computed(() => {
  const rate = exchangeRates[selectedCurrency.value] || 1.0
  const eurVal = singleForm.value.purchasePrice || 0
  return (eurVal * rate).toFixed(selectedCurrency.value === 'HUF' ? 0 : 2)
})

// Submit Single Part
const handleSubmitSingle = async () => {
  if (!isSingleFormValid.value) {
    toast.error(t('inventory.new.fixErrors'))
    return
  }

  isSingleSubmitting.value = true
  try {
    // Pack specs into object
    const specsMap: Record<string, any> = {}
    for (const spec of singleForm.value.specs) {
      if (spec.key.trim()) {
        specsMap[spec.key.trim()] = spec.value
      }
    }

    // Merge instance schema values
    Object.assign(specsMap, singleForm.value.schemaValues)

    const payload: Partial<InventoryPart> = {
      id: `prt-${Date.now()}-${Math.floor(100 + Math.random() * 900)}`,
      customIdentifier: singleForm.value.sku.trim() || undefined,
      templateId: selectedTemplateId.value || undefined,
      name: singleForm.value.name.trim(),
      displayName: singleForm.value.name.trim(),
      category: (singleForm.value.classification === 'Software' ? 'Software' : 'Hardware') as 'Hardware' | 'Software',
      subCategory: singleForm.value.classification === 'Spare Part' ? 'Spare Part' : undefined,
      trackingType: singleForm.value.trackingType,
      condition: singleForm.value.condition,
      operationalState: singleForm.value.operationalState,
      location: singleForm.value.location.trim(),
      // Euro and cents as typed (12.50 stays 12.50).
      priceEur: Number(singleForm.value.purchasePrice) || 0,
      estimatedResellPriceEur: Number(singleForm.value.purchasePrice) || 0,
      quantity: Number(singleForm.value.quantity) || 1,
      minQuantity: Number(singleForm.value.minSafetyStock) || 1,
      maxQuantity: Number(singleForm.value.maxSafetyStock) || 10,
      // Only what was entered: no stand-in manufacturer or supplier name (the BFF matches registered ones by name).
      ...(singleForm.value.manufacturerName.trim() ? { manufacturer: { name: singleForm.value.manufacturerName.trim() } } : {}),
      ...(singleForm.value.supplierName.trim() ? { supplier: { name: singleForm.value.supplierName.trim() } } : {}),
      serialNumber: singleForm.value.trackingType === 'serialized' ? singleForm.value.serialNumber.trim() : undefined,
      tags: [singleForm.value.classification.toLowerCase().replace(' ', '-')],
      createdAt: new Date().toISOString(),
      updatedAt: new Date().toISOString()
    }

    const created = await logPart(payload)
    toast.success(t('inventory.new.ingested', { name: payload.name ?? '', id: created?.customIdentifier || payload.customIdentifier || '' }))
    // The new part's page, where stock, installation and history continue (r9 E6); the list when no id came back.
    navigate(created?.id ? `/dashboard/inventory/${encodeURIComponent(created.id)}` : '/dashboard/inventory')
  } catch (caught) {
    const err = asFetchError(caught)
    console.error('Failed to log part:', caught)
    toast.error(fetchErrorMessage(err, t('inventory.new.ingestFailed')))
  } finally {
    isSingleSubmitting.value = false
  }
}

// ─────────────────────────────────────────────────────────────────────────────
// 2. BATCH CSV / JSON IMPORT WORKBENCH
// ─────────────────────────────────────────────────────────────────────────────
type BatchFormat = 'json' | 'csv'
const batchFormat = ref<BatchFormat>('json')
const rawBatchContent = ref('')
const isBatchSubmitting = ref(false)

const sampleJson = `[
  {
    "sku": "IPC-SERVO-101",
    "name": "Beckhoff CX5140 Modular Controller IPC",
    "category": "Hardware",
    "trackingType": "serialized",
    "serialNumber": "SN-BKF-99014",
    "location": "Crib A - Bin 12",
    "quantity": 1,
    "minSafetyStock": 1,
    "supplierName": "Beckhoff Automation",
    "purchasePrice": 2850,
    "specs": { "Voltage": "24V DC", "Torque": "N/A", "Form Factor": "DIN Rail" }
  },
  {
    "sku": "FST-VLV-M5",
    "name": "Festo Compact Solenoid Valve M5",
    "category": "Hardware",
    "trackingType": "bulk",
    "location": "Crib B - Bin 44",
    "quantity": 25,
    "minSafetyStock": 10,
    "supplierName": "Festo Pneumatics",
    "purchasePrice": 85,
    "specs": { "Voltage": "24V DC", "Pressure": "6 Bar", "Form Factor": "Manifold Sub-base" }
  },
  {
    "sku": "SW-TWINCAT-03",
    "name": "TwinCAT 3 NC PTP Runtime License",
    "category": "Software",
    "trackingType": "serialized",
    "serialNumber": "LIC-TC3-88712",
    "location": "Virtual License Pool",
    "quantity": 1,
    "minSafetyStock": 1,
    "supplierName": "Beckhoff Automation",
    "purchasePrice": 620,
    "specs": { "License Type": "Runtime Floating", "Platform": "Windows 10 IoT" }
  }
]`

const sampleCsv = `sku,name,category,trackingType,serialNumber,location,quantity,minSafetyStock,supplierName,purchasePrice
IPC-SERVO-101,Beckhoff CX5140 Modular Controller IPC,Hardware,serialized,SN-BKF-99014,Crib A - Bin 12,1,1,Beckhoff Automation,2850
FST-VLV-M5,Festo Compact Solenoid Valve M5,Hardware,bulk,,Crib B - Bin 44,25,10,Festo Pneumatics,85
SW-TWINCAT-03,TwinCAT 3 NC PTP Runtime License,Software,serialized,LIC-TC3-88712,Virtual License Pool,1,1,Beckhoff Automation,620`

const loadSample = () => {
  rawBatchContent.value = batchFormat.value === 'json' ? sampleJson : sampleCsv
  toast.info(t('inventory.new.sampleLoaded', { format: batchFormat.value.toUpperCase() }))
}

// Parse CSV Helper
const parseCsv = (csvText: string): any[] => {
  const lines = csvText.trim().split('\n').filter(l => l.trim().length > 0)
  if (lines.length < 2) return []

  const [headerLine = '', ...dataLines] = lines
  const headers = headerLine.split(',').map(h => h.trim().replace(/^"|"$/g, ''))

  const rows: any[] = []
  for (const line of dataLines) {
    const values = line.split(',').map(v => v.trim().replace(/^"|"$/g, ''))
    const obj: Record<string, any> = {}
    headers.forEach((h, idx) => {
      obj[h] = values[idx] || ''
    })
    rows.push(obj)
  }
  return rows
}

// Parsed Batch Items
const parsedBatchResult = computed(() => {
  const text = rawBatchContent.value.trim()
  if (!text) {
    return { items: [], error: null }
  }

  try {
    if (batchFormat.value === 'json') {
      const parsed = JSON.parse(text)
      if (!Array.isArray(parsed)) {
        return { items: [], error: t('inventory.new.errRootArray') }
      }
      return { items: parsed, error: null }
    } else {
      const items = parseCsv(text)
      if (items.length === 0) {
        return { items: [], error: t('inventory.new.errNoCsvRows') }
      }
      return { items, error: null }
    }
  } catch (caught) {
    const err = asFetchError(caught)
    return { items: [], error: t('inventory.new.errParsing', { message: err.message }) }
  }
})

// File Drag & Drop / Upload
const handleFileUpload = (event: Event) => {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  if (!file) return

  const isCsv = file.name.endsWith('.csv')
  const isJson = file.name.endsWith('.json')

  if (!isCsv && !isJson) {
    toast.error(t('inventory.new.errFileFormat'))
    return
  }

  batchFormat.value = isCsv ? 'csv' : 'json'
  const reader = new FileReader()
  reader.onload = (e) => {
    rawBatchContent.value = String(e.target?.result || '')
    toast.success(t('inventory.new.fileLoaded', { name: file.name }))
  }
  reader.readAsText(file)
}

// Submit Batch Intake
const handleSubmitBatch = async () => {
  const { items, error } = parsedBatchResult.value
  if (error || items.length === 0) {
    toast.error(error || t('inventory.new.errNoItems'))
    return
  }

  isBatchSubmitting.value = true
  try {
    const normalizedParts: Array<Partial<InventoryPart>> = items.map((raw: any, index: number) => {
      const sku = raw.sku || raw.customIdentifier || raw.partNumber || `IMP-${Date.now()}-${index + 1}`
      const name = raw.name || raw.displayName || `Imported Item ${index + 1}`
      const cat = (String(raw.category || raw.classification).toLowerCase() === 'software' ? 'Software' : 'Hardware') as 'Hardware' | 'Software'
      const tracking = raw.trackingType === 'bulk' ? 'bulk' : 'serialized'
      const qty = Number(raw.quantity) || 1
      const price = Number(raw.purchasePrice || raw.priceEur || raw.price) || 0

      return {
        id: `prt-batch-${Date.now()}-${index}`,
        customIdentifier: String(sku),
        name: String(name),
        displayName: String(name),
        category: cat,
        trackingType: tracking,
        condition: (raw.condition || 'new') as PartLifecycleCondition,
        operationalState: (raw.operationalState || 'working') as PartOperationalState,
        location: String(raw.location || 'Central Crib'),
        quantity: qty,
        minQuantity: Number(raw.minSafetyStock || raw.minQuantity) || 1,
        priceEur: price,
        estimatedResellPriceEur: price,
        serialNumber: tracking === 'serialized' ? String(raw.serialNumber || `SN-${sku}-${index}`) : undefined,
        manufacturer: { name: String(raw.manufacturerName || raw.manufacturer || 'OEM') },
        supplier: { name: String(raw.supplierName || raw.supplier || 'Vendor') },
        tags: ['batch-import'],
        createdAt: new Date().toISOString(),
        updatedAt: new Date().toISOString()
      }
    })

    await bulkLogParts(normalizedParts)
    toast.success(t('inventory.new.batchImported', { count: normalizedParts.length }))
    navigate('/dashboard/inventory')
  } catch (caught) {
    const err = asFetchError(caught)
    console.error('Batch import failed:', caught)
    toast.error(fetchErrorMessage(err, t('inventory.new.batchFailed')))
  } finally {
    isBatchSubmitting.value = false
  }
}

onMounted(async () => {
  // No identifier or serial number is made up on load: Generate is a deliberate click.
  await Promise.all([
    fetchTemplates(),
    fetchIndexedFields()
  ])
})
</script>

<template>
  <div class="space-y-6 pb-20">
    <!-- Page Header -->
    <div class="border-b border-border pb-5">
      <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4">
        <div>
          <h1 class="text-2xl font-semibold tracking-tight text-foreground flex items-center gap-2.5">
            <PackagePlus class="w-7 h-7 text-primary" />
            <span>{{ t('inventory.new.title') }}</span>
          </h1>
          <p class="text-xs text-muted-foreground mt-1">
            {{ t('inventory.new.subtitle') }}
          </p>
        </div>

        <div class="flex items-center gap-2">
          <NuxtLink to="/dashboard/inventory">
            <Button variant="outline" size="sm" class="h-8 text-xs gap-1.5 cursor-pointer">
              <ArrowLeft class="w-3.5 h-3.5" />
              <span>{{ t('inventory.new.back') }}</span>
            </Button>
          </NuxtLink>
        </div>
      </div>
    </div>

    <!-- Mode Selector Tabs: Single Item vs Batch Import -->
    <div class="flex items-center justify-between gap-3 p-1.5 bg-muted/30 border border-border rounded-lg">
      <div class="flex items-center gap-1.5">
        <button
          type="button"
          @click="activeMode = 'single'"
          class="px-4 py-2 text-xs font-bold rounded-lg transition-colors flex items-center gap-2 cursor-pointer"
          :class="activeMode === 'single' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
        >
          <Cpu class="w-4 h-4" />
          <span>{{ t('inventory.new.single') }}</span>
        </button>

        <button
          type="button"
          @click="activeMode = 'batch'"
          class="px-4 py-2 text-xs font-bold rounded-lg transition-colors flex items-center gap-2 cursor-pointer"
          :class="activeMode === 'batch' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
        >
          <FileSpreadsheet class="w-4 h-4" />
          <span>{{ t('inventory.new.batch') }}</span>
          <Badge v-if="parsedBatchResult.items.length > 0" variant="outline" class="text-xs px-1 py-0 font-mono">
            {{ parsedBatchResult.items.length }}
          </Badge>
        </button>
      </div>

      <div class="hidden sm:flex items-center gap-2 text-xs text-muted-foreground pr-2 font-mono">
        <ShieldCheck class="w-3.5 h-3.5 text-emerald-500" />
        <span>{{ t('inventory.new.certified') }}</span>
      </div>
    </div>

    <!-- ===================================================================== -->
    <!-- 1. SINGLE ITEM INTAKE FORM                                            -->
    <!-- ===================================================================== -->
    <div v-if="activeMode === 'single'" class="space-y-6">
      <!-- Blueprint Template Inheritor Banner -->
      <div class="p-4 rounded-lg bg-card border border-border space-y-3">
        <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-2">
          <div class="flex items-center gap-2">
            <h3 class="text-xs font-bold text-foreground">
              {{ t('inventory.new.inheritTitle') }}
            </h3>
          </div>
          <span class="text-2xs text-muted-foreground">
            {{ t('inventory.new.inheritHint') }}
          </span>
        </div>

        <div class="grid grid-cols-1 sm:grid-cols-3 gap-3">
          <div class="sm:col-span-2">
            <SearchableSelect
              v-model="selectedTemplateId"
              @change="handleTemplateChange(selectedTemplateId)"
              :aria-label="t('inventory.new.template')"
              data-testid="intake-template"
              :options="templates.map(tmpl => ({ id: tmpl.id, label: `${tmpl.name} (${tEnum('inventory.category', tmpl.topLevelCategory)} - ${tmpl.identifierPattern})` }))"
              :placeholder="t('inventory.new.noTemplate')"
              clearable
              empty-value=""
            />
          </div>

          <div v-if="selectedTemplate" class="flex items-center gap-2 text-xs text-muted-foreground">
            <Badge variant="outline" class="font-mono text-xs text-primary border-primary/30">
              {{ t('inventory.new.pattern', { pattern: selectedTemplate.identifierPattern }) }}
            </Badge>
            <span class="truncate">{{ t('inventory.new.oem', { name: selectedTemplate.fixedFields?.manufacturer || t('inventory.new.generic') }) }}</span>
          </div>
        </div>
      </div>

      <!-- Main Form Grid -->
      <div class="grid grid-cols-1 lg:grid-cols-12 gap-6">
        <!-- Left Column: Core Identity & Classification (Col 7) -->
        <div class="lg:col-span-7 space-y-6">
          <!-- Section 1: Identification & Naming -->
          <div class="p-5 rounded-lg bg-card border border-border space-y-4">
            <h3 class="text-sm font-bold text-foreground flex items-center gap-2">
              <Hash class="w-4 h-4 text-primary" />
              <span>{{ t('inventory.new.identity') }}</span>
            </h3>

            <div class="grid grid-cols-1 sm:grid-cols-2 gap-4">
              <!-- Part Number / SKU -->
              <div class="space-y-1.5">
                <div class="flex items-center justify-between">
                  <Label class="text-xs font-bold text-foreground">{{ t('inventory.new.sku') }}</Label>
                  <button
                    type="button"
                    @click="generateSku"
                    class="text-xs text-primary hover:underline font-mono cursor-pointer"
                  >
                    {{ t('inventory.new.generateSku') }}
                  </button>
                </div>
                <Input
                  v-model="singleForm.sku"
                  :placeholder="skuPlaceholder"
                  class="font-mono text-xs"
                  :class="singleErrors.sku ? 'border-rose-500' : ''"
                />
                <p v-if="singleErrors.sku" class="text-xs text-rose-500 font-medium">
                  {{ singleErrors.sku }}
                </p>
              </div>

              <!-- Classification -->
              <div class="space-y-1.5">
                <Label class="text-xs font-bold text-foreground">{{ t('inventory.new.classification') }}</Label>
                <div class="grid grid-cols-3 gap-1 p-0.5 bg-muted/40 border border-border rounded-lg text-xs">
                  <button
                    type="button"
                    @click="singleForm.classification = 'Hardware'"
                    class="py-1 rounded-md transition-colors cursor-pointer text-center font-medium"
                    :class="singleForm.classification === 'Hardware' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
                  >
                    {{ tEnum('inventory.category', 'Hardware') }}
                  </button>
                  <button
                    type="button"
                    @click="singleForm.classification = 'Software'"
                    class="py-1 rounded-md transition-colors cursor-pointer text-center font-medium"
                    :class="singleForm.classification === 'Software' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
                  >
                    {{ tEnum('inventory.category', 'Software') }}
                  </button>
                  <button
                    type="button"
                    @click="singleForm.classification = 'Spare Part'"
                    class="py-1 rounded-md transition-colors cursor-pointer text-center font-medium"
                    :class="singleForm.classification === 'Spare Part' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
                  >
                    {{ t('inventory.new.sparePart') }}
                  </button>
                </div>
              </div>
            </div>

            <!-- Name -->
            <div class="space-y-1.5">
              <Label class="text-xs font-bold text-foreground">{{ t('inventory.new.name') }}</Label>
              <Input
                v-model="singleForm.name"
                :placeholder="t('inventory.new.namePlaceholder')"
                class="text-xs"
                :class="singleErrors.name && nameTouched ? 'border-rose-500' : ''"
                @update:model-value="nameTouched = true"
                @blur="nameTouched = true"
              />
              <p v-if="singleErrors.name && nameTouched" class="text-xs text-rose-500 font-medium">
                {{ singleErrors.name }}
              </p>
            </div>

            <!-- Description -->
            <div class="space-y-1.5">
              <Label class="text-xs font-bold text-foreground">{{ t('inventory.new.description') }}</Label>
              <textarea
                v-model="singleForm.description"
                rows="2"
                :placeholder="t('inventory.new.descriptionPlaceholder')"
                class="w-full bg-background border border-border rounded-lg p-2.5 text-xs text-foreground focus:outline-hidden focus:border-primary resize-none"
              />
            </div>
          </div>

          <!-- Section 2: Serialization & Tracking -->
          <div class="p-5 rounded-lg bg-card border border-border space-y-4">
            <h3 class="text-sm font-bold text-foreground flex items-center gap-2">
              <Barcode class="w-4 h-4 text-cyan-500" />
              <span>{{ t('inventory.new.tracking') }}</span>
            </h3>

            <div class="grid grid-cols-1 sm:grid-cols-2 gap-4">
              <div class="space-y-1.5">
                <Label class="text-xs font-bold text-foreground">{{ t('inventory.new.trackingType') }}</Label>
                <SegmentedControl
                  v-model="singleForm.trackingType"
                  :aria-label="t('inventory.new.trackingType')"
                  :options="[{ value: 'serialized', label: t('inventory.trackingOption.serialized') }, { value: 'bulk', label: t('inventory.new.bulkConsumable') }]"
                  block
                />
              </div>

              <!-- Serial Number -->
              <div class="space-y-1.5">
                <div class="flex items-center justify-between">
                  <Label class="text-xs font-bold text-foreground">
                    {{ singleForm.trackingType === 'serialized' ? t('inventory.new.serialRequired') : t('inventory.new.serialOptional') }}
                  </Label>
                  <button
                    v-if="singleForm.trackingType === 'serialized'"
                    type="button"
                    @click="generateSerialNumber"
                    class="text-xs text-primary hover:underline font-mono cursor-pointer"
                  >
                    {{ t('inventory.new.autoGenerate') }}
                  </button>
                </div>
                <Input
                  v-model="singleForm.serialNumber"
                  :placeholder="t('inventory.new.serialPlaceholder')"
                  class="font-mono text-xs"
                  :disabled="singleForm.trackingType === 'bulk'"
                  :class="singleErrors.serialNumber ? 'border-rose-500' : ''"
                />
                <p v-if="singleErrors.serialNumber" class="text-xs text-rose-500 font-medium">
                  {{ singleErrors.serialNumber }}
                </p>
              </div>
            </div>

            <!-- Condition & Operational State -->
            <div class="grid grid-cols-1 sm:grid-cols-2 gap-4">
              <div class="space-y-1.5">
                <Label class="text-xs font-bold text-foreground">{{ t('inventory.new.condition') }}</Label>
                <SegmentedControl
                  v-model="singleForm.condition"
                  :aria-label="t('inventory.new.condition')"
                  :options="(['new', 'used', 'donor', 'obsolete', 'scrap'] as const).map(value => ({ value, label: t(`inventory.conditionGrade.${value}`) }))"
                  block
                />
              </div>

              <div class="space-y-1.5">
                <Label class="text-xs font-bold text-foreground">{{ t('inventory.new.operational') }}</Label>
                <ChipGroup
                  v-model="singleForm.operationalState"
                  :aria-label="t('inventory.new.operational')"
                  :options="[{ value: 'working', label: t('inventory.new.stateWorking') }, { value: 'in_service', label: t('inventory.new.stateInService') }, { value: 'evaluation', label: t('inventory.new.stateEvaluation') }, { value: 'broken', label: t('inventory.new.stateBroken') }]"
                />
              </div>
            </div>
          </div>

          <!-- Section 3: Technical Specifications (Voltage, Torque, Form Factor, etc.) -->
          <div class="p-5 rounded-lg bg-card border border-border space-y-4">
            <div class="flex items-center justify-between">
              <h3 class="text-sm font-bold text-foreground flex items-center gap-2">
                <SlidersHorizontal class="w-4 h-4 text-amber-500" />
                <span>{{ t('inventory.new.specs') }}</span>
              </h3>
              <Button
                type="button"
                variant="outline"
                size="sm"
                @click="addSpec"
                class="h-7 text-xs gap-1 cursor-pointer"
              >
                <Plus class="w-3.5 h-3.5" />
                <span>{{ t('inventory.new.addSpec') }}</span>
              </Button>
            </div>

            <p class="text-2xs text-amber-700 dark:text-amber-300" data-testid="intake-specs-not-stored">
              {{ t('inventory.new.specsNotStored') }}
            </p>

            <div class="space-y-2.5">
              <div
                v-for="(spec, index) in singleForm.specs"
                :key="index"
                class="flex items-center gap-2.5"
              >
                <Input
                  v-model="spec.key"
                  :placeholder="t('inventory.new.specKey')"
                  class="w-1/3 text-xs font-mono font-medium"
                />
                <Input
                  v-model="spec.value"
                  :placeholder="t('inventory.new.specValue')"
                  class="flex-1 text-xs font-mono"
                />
                <Button
                  type="button"
                  variant="ghost"
                  size="sm"
                  @click="removeSpec(index)"
                  class="h-8 w-8 p-0 text-muted-foreground hover:text-rose-500 cursor-pointer"
                  :title="t('inventory.new.removeSpec')"
                >
                  <Trash2 class="w-3.5 h-3.5" />
                </Button>
              </div>

              <div v-if="singleForm.specs.length === 0" class="p-4 text-center text-xs text-muted-foreground border border-dashed border-border rounded-lg">
                {{ t('inventory.new.noSpecs') }}
              </div>
            </div>

            <!-- Dynamic Instance Schema Fields from Selected Template -->
            <div v-if="selectedTemplate?.instanceSpecificFieldsSchema && selectedTemplate.instanceSpecificFieldsSchema.length > 0" class="pt-3 border-t border-border space-y-3">
              <span class="text-xs font-bold text-foreground block">
                {{ t('inventory.new.instanceFields', { name: selectedTemplate.name }) }}
              </span>
              <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
                <div
                  v-for="field in selectedTemplate.instanceSpecificFieldsSchema"
                  :key="field.key"
                  class="space-y-1"
                >
                  <Label class="text-xs text-muted-foreground font-mono">
                    {{ field.label || field.key }} {{ field.required ? '*' : '' }}
                  </Label>
                  <Input
                    v-model="singleForm.schemaValues[field.key]"
                    :placeholder="field.description || t('inventory.new.enterField', { field: field.label || field.key })"
                    class="text-xs font-mono"
                  />
                </div>
              </div>
            </div>
          </div>
        </div>

        <!-- Right Column: Warehouse Logistics, Vendor & Valuation (Col 5) -->
        <div class="lg:col-span-5 space-y-6">
          <!-- Section 4: Physical Warehouse Location & Quantities -->
          <div class="p-5 rounded-lg bg-card border border-border space-y-4">
            <h3 class="text-sm font-bold text-foreground flex items-center gap-2">
              <Boxes class="w-4 h-4 text-primary" />
              <span>{{ t('inventory.new.storage') }}</span>
            </h3>

            <!-- Storage Crib / Bin Location -->
            <div class="space-y-1.5">
              <Label class="text-xs font-bold text-foreground">{{ t('inventory.new.location') }}</Label>
              <Input
                v-model="singleForm.location"
                :placeholder="t('inventory.new.locationPlaceholder')"
                class="text-xs font-mono"
              />
              <div class="flex flex-wrap gap-1.5 pt-1">
                <button
                  v-for="loc in indexedFields.locations.slice(0, 6)"
                  :key="loc"
                  type="button"
                  @click="singleForm.location = loc"
                  class="text-2xs px-2 py-0.5 rounded-md bg-muted/60 hover:bg-muted text-muted-foreground hover:text-foreground font-mono transition-colors cursor-pointer"
                >
                  {{ loc }}
                </button>
              </div>
            </div>

            <!-- Quantity & Safety Stock Buffers -->
            <div class="grid grid-cols-2 gap-3">
              <div class="space-y-1.5">
                <Label class="text-xs font-bold text-foreground">{{ t('inventory.new.quantity') }}</Label>
                <Input
                  v-model.number="singleForm.quantity"
                  type="number"
                  :min="1"
                  class="font-mono text-xs font-bold"
                  :disabled="singleForm.trackingType === 'serialized'"
                  :class="singleErrors.quantity ? 'border-rose-500' : ''"
                />
                <span class="text-2xs text-muted-foreground block">
                  {{ singleForm.trackingType === 'serialized' ? t('inventory.new.quantityFixed') : t('inventory.new.quantityCurrent') }}
                </span>
              </div>

              <div class="space-y-1.5">
                <Label class="text-xs font-bold text-foreground">{{ t('inventory.new.minStock') }}</Label>
                <Input
                  v-model.number="singleForm.minSafetyStock"
                  type="number"
                  :min="0"
                  class="font-mono text-xs font-bold"
                  :class="singleErrors.minSafetyStock ? 'border-rose-500' : ''"
                />
                <span class="text-2xs text-muted-foreground block">
                  {{ t('inventory.new.minStockHint') }}
                </span>
              </div>
            </div>
          </div>

          <!-- Section 5: Procurement, Supplier & Valuation -->
          <div class="p-5 rounded-lg bg-card border border-border space-y-4">
            <h3 class="text-sm font-bold text-foreground flex items-center gap-2">
              <Building class="w-4 h-4 text-emerald-500" />
              <span>{{ t('inventory.new.procurement') }}</span>
            </h3>

            <!-- Manufacturer and supplier: matched to the registered ones by name; an unknown name is not saved -->
            <div class="space-y-1.5">
              <Label for="intake-manufacturer" class="text-xs font-bold text-foreground">{{ t('inventory.new.manufacturer') }}</Label>
              <Input
                id="intake-manufacturer"
                v-model="singleForm.manufacturerName"
                list="intake-manufacturers"
                :placeholder="t('inventory.new.manufacturerPlaceholder')"
                class="text-xs"
                data-testid="intake-manufacturer"
              />
              <datalist id="intake-manufacturers">
                <option v-for="m in indexedFields.manufacturers" :key="m" :value="m" />
              </datalist>
            </div>

            <div class="space-y-1.5">
              <Label for="intake-supplier" class="text-xs font-bold text-foreground">{{ t('inventory.new.supplier') }}</Label>
              <Input
                id="intake-supplier"
                v-model="singleForm.supplierName"
                list="intake-suppliers"
                :placeholder="t('inventory.new.supplierPlaceholder')"
                class="text-xs"
                data-testid="intake-supplier"
              />
              <datalist id="intake-suppliers">
                <option v-for="sup in indexedFields.suppliers" :key="sup" :value="sup" />
              </datalist>
              <p class="text-2xs text-muted-foreground">
                {{ t('inventory.new.supplierHint') }}
              </p>
            </div>

            <!-- Purchase Price & Live Currency Conversion -->
            <div class="space-y-2 pt-2 border-t border-border">
              <div class="flex items-center justify-between">
                <Label class="text-xs font-bold text-foreground">{{ t('inventory.new.price') }}</Label>
                <div class="flex items-center p-0.5 bg-muted/50 rounded-md border border-border text-xs">
                  <button
                    v-for="curr in currencies"
                    :key="curr"
                    type="button"
                    @click="selectedCurrency = curr"
                    class="px-2 py-0.5 rounded font-mono font-bold cursor-pointer transition-colors"
                    :class="selectedCurrency === curr ? 'bg-background text-foreground' : 'text-muted-foreground hover:text-foreground'"
                  >
                    {{ curr }}
                  </button>
                </div>
              </div>

              <div class="grid grid-cols-2 gap-3 items-center">
                <div class="relative">
                  <span class="absolute left-3 top-2.5 text-xs font-bold text-muted-foreground">€</span>
                  <Input
                    v-model.number="singleForm.purchasePrice"
                    type="number"
                    :min="0"
                    step="0.01"
                    :placeholder="'0.00'"
                    :aria-label="t('inventory.new.priceAria')"
                    class="pl-7 font-mono text-xs font-bold"
                  />
                </div>

                <div class="p-2.5 rounded-lg bg-muted/30 border border-border text-right">
                  <span class="text-2xs text-muted-foreground font-mono block">{{ t('inventory.new.converted') }}</span>
                  <span class="text-sm font-mono font-semibold text-foreground">
                    {{ convertedPrice }} {{ selectedCurrency }}
                  </span>
                </div>
              </div>
            </div>
          </div>

          <!-- Section 6: Ingestion Summary & Final Submission -->
          <div class="p-5 rounded-lg bg-card border-2 border-primary/20 space-y-4">
            <h4 class="text-xs font-bold uppercase tracking-wide text-primary flex items-center gap-2">
              <ShieldCheck class="w-4 h-4 text-primary" />
              <span>{{ t('inventory.new.summary') }}</span>
            </h4>

            <div class="space-y-1.5 text-xs divide-y divide-border/60">
              <div class="py-1 flex justify-between">
                <span class="text-muted-foreground">{{ t('inventory.new.summarySku') }}</span>
                <span class="font-mono font-bold text-foreground">{{ singleForm.sku || t('inventory.new.notAvailable') }}</span>
              </div>
              <div class="py-1 flex justify-between">
                <span class="text-muted-foreground">{{ t('inventory.new.summaryClassification') }}</span>
                <span class="font-medium text-foreground">{{ classificationLabel }} ({{ tEnum('inventory.tracking', singleForm.trackingType) }})</span>
              </div>
              <div class="py-1 flex justify-between">
                <span class="text-muted-foreground">{{ t('inventory.new.summaryLocation') }}</span>
                <span class="font-mono text-foreground">{{ singleForm.location }}</span>
              </div>
              <div class="py-1 flex justify-between">
                <span class="text-muted-foreground">{{ t('inventory.new.summaryTotal') }}</span>
                <span class="font-mono font-bold text-emerald-500">{{ t('inventory.new.units', { count: singleForm.quantity }) }}</span>
              </div>
            </div>

            <Button
              type="button"
              @click="handleSubmitSingle"
              :disabled="isSingleSubmitting || !isSingleFormValid"
              class="w-full bg-primary hover:bg-primary/90 text-primary-foreground font-bold text-xs gap-2 py-2.5 cursor-pointer"
            >
              <PackagePlus v-if="!isSingleSubmitting" class="w-4 h-4" />
              <RotateCcw v-else class="w-4 h-4 animate-spin" />
              <span>{{ isSingleSubmitting ? t('inventory.new.ingesting') : t('inventory.new.ingest') }}</span>
            </Button>
          </div>
        </div>
      </div>
    </div>

    <!-- ===================================================================== -->
    <!-- 2. BATCH CSV / JSON IMPORT WORKBENCH                                  -->
    <!-- ===================================================================== -->
    <div v-else-if="activeMode === 'batch'" class="space-y-6">
      <div class="grid grid-cols-1 lg:grid-cols-12 gap-6 items-start">
        <!-- Left: Upload & Raw Editor Pane (Col 7) -->
        <div class="lg:col-span-7 space-y-5">
          <div class="p-5 rounded-lg bg-card border border-border space-y-4">
            <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-3">
              <div>
                <h3 class="text-sm font-bold text-foreground flex items-center gap-2">
                  <Upload class="w-4 h-4 text-primary" />
                  <span>{{ t('inventory.new.batchTitle') }}</span>
                </h3>
                <p class="text-xs text-muted-foreground mt-0.5">
                  {{ t('inventory.new.batchHint') }}
                </p>
              </div>

              <!-- Format Switcher & Load Sample -->
              <div class="flex items-center gap-2">
                <div class="flex items-center p-0.5 bg-muted/40 border border-border rounded-lg text-xs">
                  <button
                    type="button"
                    @click="batchFormat = 'json'"
                    class="px-2.5 py-1 rounded-md font-mono cursor-pointer transition-colors"
                    :class="batchFormat === 'json' ? 'bg-background text-foreground font-bold' : 'text-muted-foreground hover:text-foreground'"
                  >
                    {{ 'JSON' }}
                  </button>
                  <button
                    type="button"
                    @click="batchFormat = 'csv'"
                    class="px-2.5 py-1 rounded-md font-mono cursor-pointer transition-colors"
                    :class="batchFormat === 'csv' ? 'bg-background text-foreground font-bold' : 'text-muted-foreground hover:text-foreground'"
                  >
                    CSV
                  </button>
                </div>

                <Button
                  type="button"
                  variant="outline"
                  size="sm"
                  @click="loadSample"
                  class="h-7 text-xs gap-1 cursor-pointer font-medium"
                >
                  <span>{{ t('inventory.new.loadSample') }}</span>
                </Button>
              </div>
            </div>

            <!-- Drag & Drop Zone -->
            <label
              class="border-2 border-dashed border-border rounded-lg p-5 flex flex-col items-center justify-center gap-2 hover:border-primary/60 hover:bg-muted/10 transition-colors cursor-pointer text-center"
            >
              <Upload class="w-6 h-6 text-muted-foreground" />
              <div class="text-xs text-foreground font-semibold">
                {{ t('inventory.new.dropTitle') }}
              </div>
              <p class="text-2xs text-muted-foreground font-mono">
                {{ t('inventory.new.dropHint') }}
              </p>
              <input
                type="file"
                accept=".csv,.json"
                @change="handleFileUpload"
                class="hidden"
              />
            </label>

            <!-- Raw Textarea Editor -->
            <div class="space-y-1.5">
              <div class="flex items-center justify-between text-xs">
                <Label class="font-bold text-foreground">{{ t('inventory.new.raw') }}</Label>
                <span class="text-muted-foreground font-mono text-2xs">
                  {{ t('inventory.new.format', { format: batchFormat.toUpperCase() }) }}
                </span>
              </div>
              <textarea
                v-model="rawBatchContent"
                rows="14"
                :placeholder="t('inventory.new.rawPlaceholder')"
                class="w-full bg-background border border-border rounded-lg p-3 font-mono text-xs text-foreground focus:outline-hidden focus:border-primary resize-y"
              />
            </div>
          </div>
        </div>

        <!-- Right: Real-time Parser Validation & Preview Pane (Col 5) -->
        <div class="lg:col-span-5 space-y-5">
          <!-- Parsing Status Card -->
          <div class="p-5 rounded-lg bg-card border border-border space-y-4">
            <h3 class="text-sm font-bold text-foreground flex items-center justify-between">
              <span class="flex items-center gap-2">
                <CheckCircle2 v-if="!parsedBatchResult.error && parsedBatchResult.items.length > 0" class="w-4 h-4 text-emerald-500" />
                <AlertTriangle v-else-if="parsedBatchResult.error" class="w-4 h-4 text-rose-500" />
                <FileText v-else class="w-4 h-4 text-primary" />
                <span>{{ t('inventory.new.diagnostics') }}</span>
              </span>

              <Badge
                variant="outline"
                class="text-xs font-mono"
                :class="parsedBatchResult.error ? 'border-rose-500/40 text-rose-500' : 'border-emerald-500/40 text-emerald-500'"
              >
                {{ parsedBatchResult.error ? t('inventory.new.syntaxError') : t('inventory.new.ready', { count: parsedBatchResult.items.length }) }}
              </Badge>
            </h3>

            <!-- Error Banner -->
            <div v-if="parsedBatchResult.error" class="p-3 rounded-lg bg-rose-950/20 border border-rose-500/30 text-rose-400 text-xs">
              <p class="font-bold flex items-center gap-1.5">
                <AlertTriangle class="w-3.5 h-3.5" />
                <span>{{ t('inventory.new.parseFailure') }}</span>
              </p>
              <p class="font-mono text-xs mt-1 break-all">{{ parsedBatchResult.error }}</p>
            </div>

            <!-- Ready Summary -->
            <div v-else-if="parsedBatchResult.items.length > 0" class="p-3 rounded-lg bg-emerald-950/20 border border-emerald-500/30 text-emerald-400 text-xs space-y-1.5">
              <div class="flex items-center justify-between font-bold">
                <span>{{ t('inventory.new.validated') }}</span>
                <span class="font-mono">{{ t('inventory.new.detected', { count: parsedBatchResult.items.length }) }}</span>
              </div>
              <p class="text-xs text-emerald-300/80">
                {{ t('inventory.new.readyHint') }}
              </p>
            </div>

            <div v-else class="p-6 text-center text-xs text-muted-foreground border border-dashed border-border rounded-lg">
              {{ t('inventory.new.noData') }}
            </div>

            <!-- Commit Button -->
            <Button
              type="button"
              @click="handleSubmitBatch"
              :disabled="isBatchSubmitting || parsedBatchResult.items.length === 0 || !!parsedBatchResult.error"
              class="w-full bg-cyan-600 hover:bg-cyan-500 text-white font-bold text-xs gap-2 py-2.5 cursor-pointer"
            >
              <Upload v-if="!isBatchSubmitting" class="w-4 h-4" />
              <RotateCcw v-else class="w-4 h-4 animate-spin" />
              <span>{{ isBatchSubmitting ? t('inventory.new.importing') : t('inventory.intake.batchSubmit', { count: parsedBatchResult.items.length }) }}</span>
            </Button>
          </div>

          <!-- Parsed Records Table Preview -->
          <div v-if="parsedBatchResult.items.length > 0" class="p-4 rounded-lg bg-card border border-border space-y-3">
            <h4 class="text-xs font-bold text-foreground uppercase tracking-wide flex items-center justify-between">
              <span>{{ t('inventory.new.previewTitle') }}</span>
              <span class="font-mono text-2xs text-muted-foreground">{{ t('inventory.new.showing', { shown: Math.min(5, parsedBatchResult.items.length), total: parsedBatchResult.items.length }) }}</span>
            </h4>

            <div class="space-y-2 overflow-x-auto max-h-96">
              <div
                v-for="(item, idx) in parsedBatchResult.items.slice(0, 5)"
                :key="idx"
                class="p-2.5 rounded-lg bg-muted/20 border border-border text-xs space-y-1"
              >
                <div class="flex items-center justify-between">
                  <Badge variant="outline" class="font-mono text-xs text-primary">
                    {{ item.sku || item.customIdentifier || `REC-${idx + 1}` }}
                  </Badge>
                  <span class="font-mono text-xs font-bold text-foreground">
                    {{ t('inventory.new.qty', { count: item.quantity || 1 }) }}
                  </span>
                </div>
                <div class="font-bold text-foreground truncate">
                  {{ item.name || t('inventory.new.unnamed') }}
                </div>
                <div class="flex items-center justify-between text-2xs text-muted-foreground font-mono pt-1 border-t border-border/40">
                  <span>{{ item.location || 'Central Crib' }}</span>
                  <span>{{ item.supplierName || item.manufacturer || 'OEM' }}</span>
                </div>
              </div>
            </div>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>
