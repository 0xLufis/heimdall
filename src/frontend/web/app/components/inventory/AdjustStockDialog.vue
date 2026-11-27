<script setup lang="ts">
/**
 * Stock correction of a bulk part (r9 flow review): add units (`POST /api/v1/inventory/{id}/restock`) or take units
 * out (the BFF's use route, booked to the department or project the user names), each with a reason in the usage
 * ledger. The backend has no "set the count" correction; both directions are ledger movements.
 */
import { ref, watch, computed } from 'vue'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { Label } from '~/components/ui/label'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { apiV1 } from '~/utils/apiV1'
import { fetchErrorMessage } from '~/utils/fetchError'
import { usePartsInventory } from '~/composables/usePartsInventory'
import type { InventoryPart } from '~/types/inventory'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const props = defineProps<{ open: boolean; part: InventoryPart | null }>()
const emit = defineEmits<{ (e: 'update:open', value: boolean): void; (e: 'adjusted'): void }>()

const { usePart } = usePartsInventory()

const direction = ref<'add' | 'remove'>('add')
const quantity = ref<number | undefined>(undefined)
const reason = ref('')
const bookedTo = ref('')
const error = ref('')
const busy = ref(false)

watch(() => props.open, (open) => {
  if (!open) return
  direction.value = 'add'
  quantity.value = undefined
  reason.value = ''
  bookedTo.value = ''
  error.value = ''
}, { immediate: true })

const directionOptions = computed(() => [
  { value: 'add', label: t('inventory.adjust.add') },
  { value: 'remove', label: t('inventory.adjust.remove') }
])

const problem = computed(() => {
  const q = Number(quantity.value)
  if (!Number.isInteger(q) || q < 1) return t('inventory.adjust.errWhole')
  if (direction.value === 'remove' && props.part && q > props.part.quantity) return t('inventory.adjust.errOnly', { count: props.part.quantity })
  if (!reason.value.trim()) return t('inventory.adjust.errReason')
  if (direction.value === 'remove' && !bookedTo.value.trim()) return t('inventory.adjust.errBooked')
  return ''
})

async function submit() {
  if (!props.part || problem.value) {
    error.value = problem.value
    return
  }
  busy.value = true
  error.value = ''
  try {
    const q = Number(quantity.value)
    if (direction.value === 'add') {
      await apiV1(`inventory/${encodeURIComponent(props.part.id)}/restock`, { method: 'POST', body: { quantity: q, notes: reason.value.trim() } })
    } else {
      await usePart(props.part.id, { department: bookedTo.value.trim(), notes: reason.value.trim() }, q)
    }
    emit('adjusted')
    emit('update:open', false)
  } catch (caught) {
    error.value = fetchErrorMessage(caught, t('inventory.adjust.notChanged'))
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent class="sm:max-w-md" data-testid="adjust-stock-dialog">
      <DialogHeader>
        <DialogTitle>{{ t('inventory.item.adjust') }}</DialogTitle>
        <DialogDescription>
          {{ t('inventory.adjust.description', { part: part?.displayName || part?.name, count: part?.quantity ?? 0 }) }}
        </DialogDescription>
      </DialogHeader>
      <form class="space-y-3" @submit.prevent="submit">
        <SegmentedControl
          v-model="direction"
          :aria-label="t('inventory.adjust.direction')"
          :options="directionOptions"
          block
        />
        <div class="space-y-1.5">
          <Label for="adjust-quantity" class="text-xs">{{ t('inventory.adjust.units') }}</Label>
          <Input id="adjust-quantity" v-model.number="quantity" type="number" min="1" step="1" :placeholder="t('inventory.adjust.unitsPlaceholder')" data-testid="adjust-quantity" />
        </div>
        <div v-if="direction === 'remove'" class="space-y-1.5">
          <Label for="adjust-booked-to" class="text-xs">{{ t('inventory.adjust.bookedTo') }}</Label>
          <Input id="adjust-booked-to" v-model="bookedTo" :placeholder="t('inventory.adjust.bookedToPlaceholder')" data-testid="adjust-booked-to" />
        </div>
        <div class="space-y-1.5">
          <Label for="adjust-reason" class="text-xs">{{ t('inventory.adjust.reason') }}</Label>
          <Input id="adjust-reason" v-model="reason" :placeholder="t('inventory.adjust.reasonPlaceholder')" data-testid="adjust-reason" />
        </div>
        <p v-if="error" role="alert" class="text-xs text-destructive" data-testid="adjust-error">{{ error }}</p>
        <DialogFooter class="gap-2">
          <Button type="button" variant="outline" size="sm" :disabled="busy" @click="emit('update:open', false)">{{ t('common.actions.cancel') }}</Button>
          <Button type="submit" size="sm" :disabled="busy" data-testid="adjust-submit">
            {{ busy ? t('common.state.saving') : direction === 'add' ? t('inventory.adjust.submitAdd') : t('inventory.adjust.submitRemove') }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
