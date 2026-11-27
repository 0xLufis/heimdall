<script setup lang="ts">
import { Sheet, SheetContent, SheetTitle } from '~/components/ui/sheet'
import { NativeSelect } from '~/components/ui/native-select'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { ref, computed, watch } from 'vue'
import {
  X,
  Edit3,
  AlertTriangle,
  CheckCircle2,
  MapPin,
  RefreshCw
} from 'lucide-vue-next'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import type { InventoryPart } from '~/types/inventory'
import { usePartsInventory } from '~/composables/usePartsInventory'
import { partStateBadge } from '~/utils/stockLevel'
import { fetchErrorMessage } from '~/utils/fetchError'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const props = defineProps<{
  open: boolean
  part: InventoryPart | null
}>()

const emit = defineEmits<{
  (e: 'update:open', val: boolean): void
  (e: 'updated', part: InventoryPart): void
  (e: 'edited', part: InventoryPart): void
}>()

const { editPart, transitionLifecycle, indexedFields, fetchIndexedFields } = usePartsInventory()

// Form state
const name = ref('')
const displayName = ref('')
const location = ref('')
const minQuantity = ref<number>(1)
const serialNumber = ref('')
const notes = ref('')

// Lifecycle transition state
const selectedLifecycleAction = ref<'none' | 'in_machine' | 'removed_from_machine' | 'decommissioned' | 'donor' | 'scrap'>('none')
const targetMachineId = ref('')
const lifecycleJustification = ref('')

const isSubmitting = ref(false)
const errorMessage = ref('')
const successMessage = ref('')

/**
 * The condition is shown, not edited here: the backend changes it only through a lifecycle transition (booked in
 * the usage ledger). The sheet used to offer condition, operational state, wear, resell price, a min-quantity
 * scalar and tags as editable fields that the save never stored (review r10: "Scrap" answered "Asset updated" and
 * the part stayed "New"). Those controls are gone; the condition changes through the transition below.
 */
const currentCondition = computed(() => partStateBadge(props.part)?.label ?? t('inventory.item.notReported'))
const isStock = computed(() => props.part?.trackingType === 'bulk')
const stationOptions = computed(() => indexedFields.value.machines.map(m => ({ id: m.id, label: m.name || m.id })))

watch(
  () => props.open,
  async (val) => {
    if (val && props.part) {
      errorMessage.value = ''
      successMessage.value = ''
      selectedLifecycleAction.value = 'none'
      targetMachineId.value = props.part.linkedMachineId || ''
      lifecycleJustification.value = ''

      name.value = props.part.name
      displayName.value = props.part.displayName || ''
      location.value = props.part.location
      minQuantity.value = props.part.minQuantity
      serialNumber.value = props.part.serialNumber || ''
      notes.value = ''

      await fetchIndexedFields()
    }
  },
  // The detail page mounts the dialog already open (v-if), so the form is filled on mount too:
  // without this it opened empty there.
  { immediate: true }
)

const handleSubmit = async () => {
  if (!props.part) return
  isSubmitting.value = true
  errorMessage.value = ''
  successMessage.value = ''

  // Installing needs the station: the server refuses it without one, so say so before sending anything.
  if (selectedLifecycleAction.value === 'in_machine' && !targetMachineId.value) {
    errorMessage.value = t('inventory.installDialog.errStation')
    isSubmitting.value = false
    return
  }

  try {
    // 1. If a formal lifecycle transition was requested
    if (selectedLifecycleAction.value !== 'none') {
      const targetMachine = indexedFields.value.machines.find(m => m.id === targetMachineId.value)
      await transitionLifecycle(
        props.part.id,
        selectedLifecycleAction.value as any,
        {
          machineId: targetMachineId.value || undefined,
          machineName: targetMachine?.name || undefined,
          justification: lifecycleJustification.value || undefined,
          notes: notes.value || `Transitioned to ${selectedLifecycleAction.value}`
        }
      )
    }

    // 2. Update the fields the backend stores (name, display name, location, minimum stock, serial number).
    const updated = await editPart(props.part.id, {
      name: name.value.trim(),
      displayName: displayName.value.trim() || undefined,
      location: location.value.trim(),
      ...(isStock.value ? { minQuantity: minQuantity.value } : {}),
      serialNumber: props.part.trackingType === 'serialized' ? serialNumber.value.trim() : undefined
    })

    successMessage.value = t('inventory.editPart.saved')
    emit('updated', updated)
    emit('edited', updated)
    setTimeout(() => {
      emit('update:open', false)
    }, 700)
  } catch (caught) {
    errorMessage.value = fetchErrorMessage(caught, t('inventory.editPart.saveFailed'))
  } finally {
    isSubmitting.value = false
  }
}
</script>

<template>
  <!-- A real dialog sheet (r9 A5): Escape and the overlay close it, focus stays inside and returns to the opener. -->
  <Sheet :open="open" @update:open="emit('update:open', $event)">
    <SheetContent side="right" hide-close :aria-describedby="undefined" class="w-full sm:max-w-xl p-0 gap-0 bg-card flex flex-col" data-testid="EditPartModal-sheet">
      <!-- Header -->
      <div class="flex items-center justify-between px-6 py-4 border-b border-border bg-muted/30">
        <div class="flex items-center gap-3">
          <Edit3 class="size-5 shrink-0 text-muted-foreground" />
          <div>
            <SheetTitle class="text-base font-semibold text-foreground flex items-center gap-2">
              <span>{{ t('inventory.editPart.title') }}</span>
              <span class="font-mono text-xs text-primary px-2 py-0.5 rounded bg-primary/10 border border-primary/20">
                {{ part?.customIdentifier }}
              </span>
            </SheetTitle>
            <p class="text-xs text-muted-foreground mt-0.5">
              {{ t('inventory.editPart.subtitle') }}
            </p>
          </div>
        </div>
        <button
          type="button"
          :aria-label="t('common.actions.close')"
          @click="emit('update:open', false)"
          class="p-1 rounded-lg text-muted-foreground hover:text-foreground hover:bg-muted transition-colors cursor-pointer"
        >
          <X class="size-5" />
        </button>
      </div>

      <!-- Datalist for indexed locations -->
      <datalist id="edit-locations-datalist">
        <option v-for="loc in indexedFields.locations" :key="loc" :value="loc" />
      </datalist>

      <!-- Form Body -->
      <form @submit.prevent="handleSubmit" class="p-6 space-y-4 overflow-y-auto flex-1 custom-scrollbar">
        <!-- Error & Success Banners -->
        <div v-if="errorMessage" class="p-3 rounded-lg bg-destructive/10 border border-destructive/20 text-destructive text-xs flex items-center gap-2">
          <AlertTriangle class="size-4 shrink-0" />
          <span>{{ errorMessage }}</span>
        </div>

        <div v-if="successMessage" class="p-3 rounded-lg bg-emerald-500/10 border border-emerald-500/20 text-emerald-600 dark:text-emerald-400 text-xs flex items-center gap-2">
          <CheckCircle2 class="size-4 shrink-0" />
          <span>{{ successMessage }}</span>
        </div>

        <!-- Part Identification -->
        <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
          <div class="space-y-1.5">
            <Label class="text-xs font-semibold text-foreground">{{ t('inventory.editPart.name') }}</Label>
            <Input v-model="name" required class="h-9 text-xs" />
          </div>

          <div class="space-y-1.5">
            <Label class="text-xs font-semibold text-foreground">{{ t('inventory.editPart.displayName') }}</Label>
            <Input v-model="displayName" :placeholder="t('inventory.editPart.displayNamePlaceholder')" class="h-9 text-xs" />
          </div>
        </div>

        <!-- Storage Location with Autocomplete -->
        <div class="space-y-1.5">
          <Label class="text-xs font-semibold text-foreground flex items-center gap-1.5">
            <MapPin class="size-3.5 text-primary" />
            <span>{{ t('inventory.editPart.location') }}</span>
          </Label>
          <Input
            v-model="location"
            list="edit-locations-datalist"
            :placeholder="t('inventory.editPart.locationPlaceholder')"
            class="h-9 text-xs"
            required
          />
        </div>

        <!-- Condition: shown here, changed through a lifecycle transition (below) -->
        <div class="pt-2 border-t border-border space-y-1" data-testid="edit-part-condition">
          <div class="text-xs font-semibold text-foreground">{{ t('inventory.editPart.condition') }} <span data-testid="edit-part-condition-value">{{ currentCondition }}</span></div>
          <p class="text-xs text-muted-foreground">
            {{ t('inventory.editPart.conditionHint') }}
          </p>
        </div>

        <!-- Minimum stock (stock items only) -->
        <div v-if="isStock" class="space-y-1.5">
          <Label for="edit-part-min-quantity" class="text-xs font-semibold text-foreground">{{ t('inventory.editPart.minStock') }}</Label>
          <Input id="edit-part-min-quantity" v-model.number="minQuantity" type="number" min="0" class="h-9 text-xs font-mono" />
        </div>

        <!-- Serial Number (if serialized) -->
        <div v-if="part?.trackingType === 'serialized'" class="space-y-1.5">
          <Label class="text-xs font-semibold text-foreground">{{ t('inventory.editPart.serial') }}</Label>
          <Input v-model="serialNumber" class="h-9 text-xs font-mono" />
        </div>

        <!-- Formal Lifecycle Transition Workflow -->
        <div class="p-3.5 rounded-lg bg-primary/5 border border-primary/20 space-y-3">
          <div class="text-xs font-semibold text-primary flex items-center gap-1.5">
            <RefreshCw class="size-3.5" />
            <span>{{ t('inventory.editPart.transition') }}</span>
          </div>

          <div class="space-y-1.5">
            <NativeSelect
              v-model="selectedLifecycleAction"
              :aria-label="t('inventory.editPart.transition')"
              size="md"
              block
            >
              <option value="none">{{ t('inventory.editPart.tNone') }}</option>
              <option value="in_machine">{{ t('inventory.editPart.tInMachine') }}</option>
              <option value="removed_from_machine">{{ t('inventory.editPart.tRemoved') }}</option>
              <option value="decommissioned">{{ t('inventory.editPart.tDecommissioned') }}</option>
              <option value="donor">{{ t('inventory.editPart.tDonor') }}</option>
              <option value="scrap">{{ t('inventory.editPart.tScrap') }}</option>
            </NativeSelect>
          </div>

          <!-- Machine selection if in_machine -->
          <div v-if="selectedLifecycleAction === 'in_machine'" class="space-y-2 pt-2 border-t border-primary/20">
            <div class="space-y-1">
              <Label class="text-xs font-semibold text-foreground">{{ t('inventory.installDialog.station') }}</Label>
              <SearchableSelect
                v-model="targetMachineId"
                :aria-label="t('inventory.installDialog.station')"
                :options="stationOptions"
                :placeholder="t('inventory.installDialog.stationPlaceholder')"
                clearable
                empty-value=""
                size="sm"
              />
            </div>

            <div class="space-y-1">
              <Label class="text-xs font-semibold text-foreground">{{ t('inventory.installDialog.note') }}</Label>
              <Input
                v-model="lifecycleJustification"
                :aria-label="t('inventory.editPart.installNote')"
                :placeholder="t('inventory.installDialog.notePlaceholder')"
                class="h-8 text-xs"
              />
            </div>
          </div>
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
          {{ t('common.actions.cancel') }}
        </Button>
        <Button
          type="button"
          size="sm"
          :disabled="isSubmitting"
          @click="handleSubmit"
          class="bg-primary text-primary-foreground hover:bg-primary/90 text-xs h-8 gap-1.5 cursor-pointer disabled:opacity-50"
        >
          <CheckCircle2 class="size-3.5" />
          <span>{{ t('common.actions.save') }}</span>
        </Button>
      </div>
    </SheetContent>
  </Sheet>
</template>
