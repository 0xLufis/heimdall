<script setup lang="ts">
import { NativeSelect } from '~/components/ui/native-select'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { ref, computed, watch } from 'vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import {
  FolderTree,
  Cpu,
  Code,
  GitBranch,
  Plus,
  Trash2,
  Check,
  AlertCircle,
  Info,
  X
} from 'lucide-vue-next'
import { toast } from 'vue-sonner'
import type {
  AssetTemplateDefinition,
  AssetTemplateSchemaField,
  AssetTemplateFixedFields,
  AssetTemplateFieldType,
  PartOwnerType
} from '~/types/inventory'
import { usePartsInventory } from '~/composables/usePartsInventory'
import { asFetchError } from '~/utils/fetchError'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

const props = withDefaults(defineProps<{
  open: boolean
  mode?: 'create' | 'edit'
  template?: AssetTemplateDefinition | null
  availableTemplates?: AssetTemplateDefinition[]
  inline?: boolean
}>(), {
  mode: 'create',
  inline: false
})

const emit = defineEmits<{
  (e: 'update:open', val: boolean): void
  (e: 'saved', template: AssetTemplateDefinition): void
}>()

const { createTemplate, updateTemplate } = usePartsInventory()

const activeTab = ref<'basic' | 'fixed' | 'schema'>('basic')
const isSaving = ref(false)
const errorMessage = ref<string | null>(null)

// Form state
const formName = ref('')
const formTopLevelCategory = ref<'Hardware' | 'Software'>('Hardware')
const formExtendsTemplateId = ref<string>('')
const formIdentifierPattern = ref('AST-{number}')
const formSequentialCounter = ref(100)
const formDescription = ref('')
const formIcon = ref('Cpu')
const formTags = ref('')

// Fixed Fields
const formManufacturer = ref('')
const formSupplier = ref('')
const formCategory = ref('')
const formBasePriceEur = ref(0)
const formDefaultOwnerType = ref<PartOwnerType>('organization')
const formDefaultOwnerName = ref('Heimdall Manufacturing Org')
const dynamicSpecs = ref<Array<{ key: string; value: string }>>([])

// Schema Fields
const schemaFields = ref<Array<{
  key: string
  label: string
  type: AssetTemplateFieldType
  required: boolean
  defaultValue?: string
  options?: string
}>>([])

const availableParents = computed(() => {
  if (!props.availableTemplates) return []
  if (props.mode === 'edit' && props.template) {
    return props.availableTemplates.filter(t => t.id !== props.template!.id)
  }
  return props.availableTemplates
})

const initForm = () => {
  errorMessage.value = null
  activeTab.value = 'basic'

  if (props.mode === 'edit' && props.template) {
    const tpl = props.template
    formName.value = tpl.name
    formTopLevelCategory.value = tpl.topLevelCategory
    formExtendsTemplateId.value = tpl.extendsTemplateId || ''
    formIdentifierPattern.value = tpl.identifierPattern || 'AST-{number}'
    formSequentialCounter.value = tpl.sequentialCounter || 100
    formDescription.value = tpl.description || ''
    formIcon.value = tpl.icon || (tpl.topLevelCategory === 'Software' ? 'Code' : 'Cpu')
    formTags.value = (tpl.tags || []).join(', ')

    formManufacturer.value = tpl.fixedFields?.manufacturer || ''
    formSupplier.value = tpl.fixedFields?.supplier || ''
    formCategory.value = tpl.fixedFields?.category || ''
    formBasePriceEur.value = tpl.fixedFields?.basePriceEur || 0
    formDefaultOwnerType.value = tpl.fixedFields?.defaultOwner?.type || 'organization'
    formDefaultOwnerName.value = tpl.fixedFields?.defaultOwner?.name || 'Heimdall Manufacturing Org'

    dynamicSpecs.value = Object.entries(tpl.fixedFields?.specs || {}).map(([key, value]) => ({
      key,
      value: String(value)
    }))

    schemaFields.value = (tpl.instanceSpecificFieldsSchema || []).map(f => ({
      key: f.key,
      label: f.label,
      type: f.type,
      required: Boolean(f.required),
      defaultValue: f.defaultValue !== undefined ? String(f.defaultValue) : '',
      options: Array.isArray(f.options) ? f.options.join(', ') : ''
    }))
  } else {
    // Defaults for new template
    formName.value = ''
    formTopLevelCategory.value = 'Hardware'
    formExtendsTemplateId.value = ''
    formIdentifierPattern.value = 'AST-{number}'
    formSequentialCounter.value = 100
    formDescription.value = ''
    formIcon.value = 'Cpu'
    formTags.value = 'Industrial, Hardware'

    formManufacturer.value = ''
    formSupplier.value = ''
    formCategory.value = 'Hardware'
    formBasePriceEur.value = 500
    formDefaultOwnerType.value = 'organization'
    formDefaultOwnerName.value = 'Heimdall Manufacturing Org'

    dynamicSpecs.value = [
      { key: 'formFactor', value: 'DIN-Rail Mount' },
      { key: 'ipRating', value: 'IP65' }
    ]

    schemaFields.value = [
      { key: 'serialNumber', label: 'Serial Number', type: 'string', required: true, defaultValue: '' },
      { key: 'location', label: 'Storage / Bin Location', type: 'string', required: true, defaultValue: 'Cabinet-A' }
    ]
  }
}

watch(() => props.open, (isOpen) => {
  if (isOpen) {
    initForm()
  }
})

const addSpecRow = () => {
  dynamicSpecs.value.push({ key: '', value: '' })
}

const removeSpecRow = (idx: number) => {
  dynamicSpecs.value.splice(idx, 1)
}

const addSchemaField = () => {
  schemaFields.value.push({
    key: `field_${schemaFields.value.length + 1}`,
    label: 'New Field',
    type: 'string',
    required: false,
    defaultValue: ''
  })
}

const removeSchemaField = (idx: number) => {
  schemaFields.value.splice(idx, 1)
}

const onInheritChange = () => {
  if (!formExtendsTemplateId.value) return
  const parent = props.availableTemplates?.find(t => t.id === formExtendsTemplateId.value)
  if (parent) {
    if (!formManufacturer.value) formManufacturer.value = parent.fixedFields.manufacturer || ''
    if (!formSupplier.value) formSupplier.value = parent.fixedFields.supplier || ''
    if (formTopLevelCategory.value !== parent.topLevelCategory) {
      formTopLevelCategory.value = parent.topLevelCategory
    }
  }
}

const handleSave = async () => {
  errorMessage.value = null
  if (!formName.value.trim()) {
    errorMessage.value = t('inventory.templates.form.nameRequired')
    activeTab.value = 'basic'
    return
  }

  // Construct specs object
  const specsObj: Record<string, string | number | boolean> = {}
  for (const s of dynamicSpecs.value) {
    if (s.key.trim()) {
      specsObj[s.key.trim()] = s.value.trim()
    }
  }

  // Construct instance schema
  const constructedSchema: AssetTemplateSchemaField[] = schemaFields.value
    .filter(f => f.key.trim() && f.label.trim())
    .map((f) => {
      const field: AssetTemplateSchemaField = {
        key: f.key.trim(),
        label: f.label.trim(),
        type: f.type,
        required: f.required
      }
      if (f.defaultValue && f.defaultValue.trim()) {
        field.defaultValue = f.defaultValue.trim()
      }
      if (f.type === 'select' && f.options && f.options.trim()) {
        field.options = f.options.split(',').map(o => o.trim()).filter(Boolean)
      }
      return field
    })

  const fixedFields: AssetTemplateFixedFields = {
    manufacturer: formManufacturer.value.trim(),
    supplier: formSupplier.value.trim(),
    category: formCategory.value.trim() || formTopLevelCategory.value,
    basePriceEur: Number(formBasePriceEur.value) || 0,
    specs: specsObj,
    defaultOwner: {
      type: formDefaultOwnerType.value,
      id: formDefaultOwnerType.value === 'organization' ? 'org-root' : 'ent-custom',
      name: formDefaultOwnerName.value.trim() || 'Heimdall Manufacturing Org'
    }
  }

  const tagList = formTags.value
    .split(',')
    .map(t => t.trim())
    .filter(Boolean)

  const payload: Partial<AssetTemplateDefinition> = {
    name: formName.value.trim(),
    topLevelCategory: formTopLevelCategory.value,
    extendsTemplateId: formExtendsTemplateId.value || undefined,
    identifierPattern: formIdentifierPattern.value.trim() || 'AST-{number}',
    sequentialCounter: Number(formSequentialCounter.value) || 100,
    description: formDescription.value.trim(),
    icon: formIcon.value.trim() || (formTopLevelCategory.value === 'Software' ? 'Code' : 'Cpu'),
    fixedFields,
    instanceSpecificFieldsSchema: constructedSchema,
    tags: tagList
  }

  isSaving.value = true
  try {
    let result: AssetTemplateDefinition
    if (props.mode === 'edit' && props.template) {
      result = await updateTemplate(props.template.id, payload)
    } else {
      result = await createTemplate(payload)
    }
    toast.success(props.mode === 'edit' ? t('inventory.templates.form.updated', { name: result.name }) : t('inventory.templates.form.created', { name: result.name }))
    emit('saved', result)
    emit('update:open', false)
  } catch (caught) {
    const err = asFetchError(caught)
    const message: string = err.message || t('inventory.templates.form.saveFailed')
    errorMessage.value = message
    toast.error(message)
  } finally {
    isSaving.value = false
  }
}
</script>

<template>
  <!-- Slide-out Drawer for Production UI (Zero Blocking Backdrop) -->
  <div
    v-if="open"
    class="fixed inset-y-0 right-0 z-40 w-full max-w-2xl bg-card border-l border-border shadow-2xl flex flex-col select-none animate-in slide-in-from-right duration-200"
  >
    <!-- Drawer Header -->
    <div class="p-5 pb-3 border-b border-border bg-muted/20 relative">
      <div class="flex items-center justify-between gap-3">
        <div class="flex items-center gap-3">
          <FolderTree class="size-5 shrink-0 text-muted-foreground" />
          <div>
            <h3 class="text-base font-bold text-foreground">
              {{ mode === 'edit' ? t('inventory.templates.form.editTitle', { name: template?.name ?? '' }) : t('inventory.templates.form.createTitle') }}
            </h3>
            <p class="text-xs text-muted-foreground mt-0.5">
              {{ t('inventory.templates.form.subtitle') }}
            </p>
          </div>
        </div>
        <button
          type="button"
          :aria-label="t('common.actions.close')"
          @click="$emit('update:open', false)"
          class="p-1 rounded-lg text-muted-foreground hover:text-foreground hover:bg-muted transition-colors cursor-pointer"
        >
          <X class="size-4" />
        </button>
      </div>

      <!-- Navigation Sub-Tabs -->
      <div class="flex items-center gap-1.5 mt-4 p-1 bg-muted/60 rounded-lg border border-border w-fit text-xs">
        <button
          type="button"
          @click="activeTab = 'basic'"
          class="px-3 py-1 rounded-md font-semibold transition-colors cursor-pointer"
          :class="activeTab === 'basic' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
        >
          {{ t('inventory.templates.form.tabBasic') }}
        </button>
        <button
          type="button"
          @click="activeTab = 'fixed'"
          class="px-3 py-1 rounded-md font-semibold transition-colors cursor-pointer"
          :class="activeTab === 'fixed' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
        >
          {{ t('inventory.templates.form.tabFixed') }}
        </button>
        <button
          type="button"
          @click="activeTab = 'schema'"
          class="px-3 py-1 rounded-md font-semibold transition-colors cursor-pointer"
          :class="activeTab === 'schema' ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'"
        >
          {{ t('inventory.templates.form.tabSchema', { count: schemaFields.length }) }}
        </button>
      </div>
    </div>

    <div class="p-6 overflow-y-auto custom-scrollbar flex-1 space-y-5">
      <!-- Error Banner -->
      <div
        v-if="errorMessage"
        class="p-3 rounded-lg bg-destructive/15 border border-destructive/30 text-destructive text-xs flex items-center gap-2"
      >
        <AlertCircle class="size-4 shrink-0" />
        <span>{{ errorMessage }}</span>
      </div>

      <!-- TAB 1: Identity & Scheme -->
      <div v-show="activeTab === 'basic'" class="space-y-4">
        <div class="grid grid-cols-1 md:grid-cols-2 gap-4">
          <div class="space-y-1.5">
            <Label class="text-xs font-semibold text-foreground">{{ t('inventory.templates.form.name') }}</Label>
            <Input
              v-model="formName"
              :placeholder="t('inventory.templates.form.namePlaceholder')"
              class="text-xs"
            />
          </div>

          <div class="space-y-1.5">
            <Label class="text-xs font-semibold text-foreground">{{ t('inventory.templates.form.topCategory') }}</Label>
            <div class="flex items-center gap-2">
              <Button
                type="button"
                variant="outline"
                size="sm"
                @click="formTopLevelCategory = 'Hardware'"
                class="flex-1 text-xs gap-1.5 cursor-pointer"
                :class="formTopLevelCategory === 'Hardware' ? 'border-primary bg-primary/10 text-primary font-bold' : ''"
              >
                <Cpu class="size-3.5" />
                <span>{{ tEnum('inventory.category', 'Hardware') }}</span>
              </Button>
              <Button
                type="button"
                variant="outline"
                size="sm"
                @click="formTopLevelCategory = 'Software'"
                class="flex-1 text-xs gap-1.5 cursor-pointer"
                :class="formTopLevelCategory === 'Software' ? 'border-primary bg-primary/10 text-primary font-bold' : ''"
              >
                <Code class="size-3.5" />
                <span>{{ tEnum('inventory.category', 'Software') }}</span>
              </Button>
            </div>
          </div>
        </div>

        <!-- Inheritance Selector -->
        <div class="space-y-1.5 p-3 rounded-lg bg-muted/20 border border-border">
          <div class="flex items-center gap-1.5 text-xs font-semibold text-foreground">
            <GitBranch class="size-3.5 text-muted-foreground" />
            <span>{{ t('inventory.templates.form.inheritance') }}</span>
          </div>
          <SearchableSelect
            v-model="formExtendsTemplateId"
            @change="onInheritChange"
            :aria-label="t('inventory.templates.form.inheritsFrom')"
            :options="availableParents.map(parent => ({ id: parent.id, label: `${parent.name} (${parent.identifierPattern})` }))"
            :placeholder="t('inventory.templates.form.noParent')"
            clearable
            empty-value=""
            size="sm"
          />
          <p class="text-2xs text-muted-foreground">
            {{ t('inventory.templates.form.inheritanceHint') }}
          </p>
        </div>

        <!-- Identifier Pattern & Counter -->
        <div class="grid grid-cols-1 sm:grid-cols-2 gap-4">
          <div class="space-y-1.5">
            <Label class="text-xs font-semibold text-foreground">{{ t('inventory.templates.form.pattern') }}</Label>
            <Input
              v-model="formIdentifierPattern"
              :placeholder="t('inventory.templates.form.patternPlaceholder')"
              class="text-xs font-mono"
            />
            <p class="text-2xs text-muted-foreground">
              {{ t('inventory.templates.form.patternHintBefore') }} <code class="font-mono">{{ '{number}' }}</code> {{ t('inventory.templates.form.patternHintAfter') }}
            </p>
          </div>

          <div class="space-y-1.5">
            <Label class="text-xs font-semibold text-foreground">{{ t('inventory.templates.form.counter') }}</Label>
            <Input
              v-model.number="formSequentialCounter"
              type="number"
              min="1"
              class="text-xs font-mono"
            />
          </div>
        </div>

        <!-- Description & Tags -->
        <div class="space-y-1.5">
          <Label class="text-xs font-semibold text-foreground">{{ t('inventory.templates.form.description') }}</Label>
          <textarea
            v-model="formDescription"
            rows="3"
            :placeholder="t('inventory.templates.form.descriptionPlaceholder')"
            class="w-full p-2.5 bg-background border border-border rounded-md text-xs text-foreground focus:outline-hidden focus:border-primary"
          />
        </div>

        <div class="space-y-1.5">
          <Label class="text-xs font-semibold text-foreground">{{ t('inventory.templates.form.tags') }}</Label>
          <Input
            v-model="formTags"
            :placeholder="'Beckhoff, IPC, PLC, Realtime, EtherCAT'"
            class="text-xs"
          />
        </div>
      </div>

      <!-- TAB 2: OEM & Fixed Specs -->
      <div v-show="activeTab === 'fixed'" class="space-y-4">
        <div class="grid grid-cols-1 sm:grid-cols-2 gap-4">
          <div class="space-y-1.5">
            <Label class="text-xs font-semibold text-foreground">{{ t('inventory.templates.form.manufacturer') }}</Label>
            <Input
              v-model="formManufacturer"
              :placeholder="t('inventory.templates.form.manufacturerPlaceholder')"
              class="text-xs"
            />
          </div>

          <div class="space-y-1.5">
            <Label class="text-xs font-semibold text-foreground">{{ t('inventory.templates.form.supplier') }}</Label>
            <Input
              v-model="formSupplier"
              :placeholder="t('inventory.templates.form.supplierPlaceholder')"
              class="text-xs"
            />
          </div>

          <div class="space-y-1.5">
            <Label class="text-xs font-semibold text-foreground">{{ t('inventory.templates.form.subCategory') }}</Label>
            <Input
              v-model="formCategory"
              :placeholder="t('inventory.templates.form.subCategoryPlaceholder')"
              class="text-xs"
            />
          </div>

          <div class="space-y-1.5">
            <Label class="text-xs font-semibold text-foreground">{{ t('inventory.templates.form.basePrice') }}</Label>
            <Input
              v-model.number="formBasePriceEur"
              type="number"
              min="0"
              step="0.01"
              class="text-xs font-mono"
            />
          </div>
        </div>

        <!-- Default Owner -->
        <div class="p-3 rounded-lg bg-muted/20 border border-border space-y-2">
          <div class="text-xs font-semibold text-foreground">{{ t('inventory.templates.form.ownership') }}</div>
          <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
            <div>
              <Label class="text-2xs text-muted-foreground">{{ t('inventory.templates.form.ownerType') }}</Label>
              <SegmentedControl
                v-model="formDefaultOwnerType"
                :aria-label="t('inventory.templates.form.ownerType')"
                :options="[{ value: 'organization', label: t('inventory.templates.form.ownerOrganization') }, { value: 'user', label: t('inventory.templates.form.ownerUser') }]"
                block
              />
            </div>
            <div>
              <Label class="text-2xs text-muted-foreground">{{ t('inventory.templates.form.ownerName') }}</Label>
              <Input
                v-model="formDefaultOwnerName"
                :placeholder="'Heimdall Manufacturing Org'"
                class="text-xs"
              />
            </div>
          </div>
        </div>

        <!-- Dynamic Key-Value Specs Editor -->
        <div class="space-y-2">
          <div class="flex items-center justify-between">
            <div class="text-xs font-semibold text-foreground">
              {{ t('inventory.templates.form.fixedSpecs') }}
            </div>
            <Button
              type="button"
              variant="outline"
              size="sm"
              @click="addSpecRow"
              class="h-7 text-xs gap-1 cursor-pointer"
            >
              <Plus class="size-3" />
              <span>{{ t('inventory.templates.form.addSpec') }}</span>
            </Button>
          </div>

          <div class="space-y-2">
            <div
              v-for="(spec, idx) in dynamicSpecs"
              :key="idx"
              class="flex items-center gap-2"
            >
              <Input
                v-model="spec.key"
                :placeholder="t('inventory.templates.form.specKey')"
                class="flex-1 text-xs font-mono"
              />
              <Input
                v-model="spec.value"
                :placeholder="t('inventory.templates.form.specValue')"
                class="flex-1 text-xs"
              />
              <Button
                type="button"
                variant="ghost"
                size="sm"
                :aria-label="t('inventory.templates.form.removeSpec')"
                @click="removeSpecRow(idx)"
                class="h-8 w-8 p-0 text-muted-foreground hover:text-destructive cursor-pointer"
              >
                <Trash2 class="size-3.5" />
              </Button>
            </div>
            <div v-if="dynamicSpecs.length === 0" class="text-xs text-muted-foreground italic py-2 text-center">
              {{ t('inventory.templates.form.noSpecs') }}
            </div>
          </div>
        </div>
      </div>

      <!-- TAB 3: Instance Specific Schema Builder -->
      <div v-show="activeTab === 'schema'" class="space-y-4">
        <div class="flex items-center justify-between">
          <div>
            <div class="text-xs font-semibold text-foreground">
              {{ t('inventory.templates.form.schemaTitle') }}
            </div>
            <p class="text-2xs text-muted-foreground">
              {{ t('inventory.templates.form.schemaHint') }}
            </p>
          </div>
          <Button
            type="button"
            variant="outline"
            size="sm"
            @click="addSchemaField"
            class="h-7 text-xs gap-1 cursor-pointer"
          >
            <Plus class="size-3" />
            <span>{{ t('inventory.templates.form.addField') }}</span>
          </Button>
        </div>

        <div class="space-y-3">
          <div
            v-for="(field, idx) in schemaFields"
            :key="idx"
            class="p-3.5 rounded-lg border border-border bg-card space-y-2.5"
          >
            <div class="flex items-center justify-between gap-2">
              <span class="text-xs font-bold text-primary font-mono">{{ t('inventory.templates.form.fieldNumber', { number: idx + 1 }) }}</span>
              <Button
                type="button"
                variant="ghost"
                size="sm"
                @click="removeSchemaField(idx)"
                class="h-6 px-2 text-xs text-muted-foreground hover:text-destructive cursor-pointer"
              >
                <Trash2 class="size-3 mr-1" />
                <span>{{ t('common.actions.remove') }}</span>
              </Button>
            </div>

            <div class="grid grid-cols-1 sm:grid-cols-3 gap-2.5">
              <div>
                <Label class="text-2xs text-muted-foreground">{{ t('inventory.templates.form.fieldKey') }}</Label>
                <Input
                  v-model="field.key"
                  :placeholder="t('inventory.templates.form.fieldKeyPlaceholder')"
                  class="text-xs font-mono"
                />
              </div>
              <div>
                <Label class="text-2xs text-muted-foreground">{{ t('inventory.templates.form.fieldLabel') }}</Label>
                <Input
                  v-model="field.label"
                  :placeholder="t('inventory.templates.form.fieldLabelPlaceholder')"
                  class="text-xs"
                />
              </div>
              <div>
                <Label class="text-2xs text-muted-foreground">{{ t('inventory.templates.form.dataType') }}</Label>
                <NativeSelect
                  v-model="field.type"
                  :aria-label="t('inventory.templates.form.fieldType')"
                  size="sm"
                  block
                >
                  <option value="string">{{ t('inventory.templates.form.typeString') }}</option>
                  <option value="number">{{ t('inventory.templates.form.typeNumber') }}</option>
                  <option value="boolean">{{ t('inventory.templates.form.typeBoolean') }}</option>
                  <option value="date">{{ t('inventory.templates.form.typeDate') }}</option>
                  <option value="select">{{ t('inventory.templates.form.typeSelect') }}</option>
                </NativeSelect>
              </div>
            </div>

            <div class="grid grid-cols-1 sm:grid-cols-2 gap-2.5 pt-1">
              <div>
                <Label class="text-2xs text-muted-foreground">{{ t('inventory.templates.form.defaultValue') }}</Label>
                <Input
                  v-model="field.defaultValue"
                  :placeholder="t('inventory.templates.form.defaultValuePlaceholder')"
                  class="text-xs"
                />
              </div>
              <div v-if="field.type === 'select'">
                <Label class="text-2xs text-muted-foreground">{{ t('inventory.templates.form.options') }}</Label>
                <Input
                  v-model="field.options"
                  :placeholder="t('inventory.templates.form.optionsPlaceholder')"
                  class="text-xs"
                />
              </div>
              <div class="flex items-center gap-2 pt-4">
                <input
                  :id="`req_${idx}`"
                  v-model="field.required"
                  type="checkbox"
                  class="rounded border-border text-primary focus:ring-primary size-4"
                />
                <Label :for="`req_${idx}`" class="text-xs text-foreground cursor-pointer select-none">
                  {{ t('inventory.templates.form.mandatory') }}
                </Label>
              </div>
            </div>
          </div>

          <div v-if="schemaFields.length === 0" class="text-xs text-muted-foreground italic py-6 text-center border border-dashed border-border rounded-lg">
            {{ t('inventory.templates.form.noFields') }}
          </div>
        </div>
      </div>
    </div>

    <!-- Drawer Footer Actions -->
    <div class="p-4 border-t border-border bg-muted/20 flex items-center justify-between">
      <div class="text-2xs text-muted-foreground flex items-center gap-1.5">
        <Info class="size-3.5 text-primary" />
        <span>{{ t('inventory.templates.form.syncNote') }}</span>
      </div>

      <div class="flex items-center gap-2">
        <Button
          type="button"
          variant="outline"
          size="sm"
          @click="$emit('update:open', false)"
          class="text-xs cursor-pointer"
        >
          {{ t('common.actions.cancel') }}
        </Button>

        <Button
          type="button"
          size="sm"
          :disabled="isSaving"
          @click="handleSave"
          class="text-xs gap-1.5 cursor-pointer bg-primary text-primary-foreground font-semibold"
        >
          <Check class="size-3.5" />
          <span>{{ mode === 'edit' ? t('inventory.templates.form.saveChanges') : t('inventory.templates.form.createTemplate') }}</span>
        </Button>
      </div>
    </div>
  </div>
</template>
