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

const problem = computed(() => {
  const q = Number(quantity.value)
  if (!Number.isInteger(q) || q < 1) return 'Enter a whole number of units (1 or more).'
  if (direction.value === 'remove' && props.part && q > props.part.quantity) return `Only ${props.part.quantity} units are in stock.`
  if (!reason.value.trim()) return 'Give the reason (it is kept in the part\'s history).'
  if (direction.value === 'remove' && !bookedTo.value.trim()) return 'Name the department or project the units are booked to.'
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
    error.value = fetchErrorMessage(caught, 'The stock was not changed.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <Dialog :open="open" @update:open="(value: boolean) => emit('update:open', value)">
    <DialogContent class="sm:max-w-md" data-testid="adjust-stock-dialog">
      <DialogHeader>
        <DialogTitle>Adjust stock</DialogTitle>
        <DialogDescription>
          {{ part?.displayName || part?.name }}: {{ part?.quantity ?? 0 }} units in stock. Every change is kept in the part's history with its reason.
        </DialogDescription>
      </DialogHeader>
      <form class="space-y-3" @submit.prevent="submit">
        <SegmentedControl
          v-model="direction"
          aria-label="Direction"
          :options="[{ value: 'add', label: 'Add units' }, { value: 'remove', label: 'Take units out' }]"
          block
        />
        <div class="space-y-1.5">
          <Label for="adjust-quantity" class="text-xs">Units</Label>
          <Input id="adjust-quantity" v-model.number="quantity" type="number" min="1" step="1" placeholder="e.g. 5" data-testid="adjust-quantity" />
        </div>
        <div v-if="direction === 'remove'" class="space-y-1.5">
          <Label for="adjust-booked-to" class="text-xs">Booked to (department or project)</Label>
          <Input id="adjust-booked-to" v-model="bookedTo" placeholder="e.g. Mechanical maintenance" data-testid="adjust-booked-to" />
        </div>
        <div class="space-y-1.5">
          <Label for="adjust-reason" class="text-xs">Reason</Label>
          <Input id="adjust-reason" v-model="reason" placeholder="e.g. Delivery PO 4711, stock count correction" data-testid="adjust-reason" />
        </div>
        <p v-if="error" role="alert" class="text-xs text-destructive" data-testid="adjust-error">{{ error }}</p>
        <DialogFooter class="gap-2">
          <Button type="button" variant="outline" size="sm" :disabled="busy" @click="emit('update:open', false)">Cancel</Button>
          <Button type="submit" size="sm" :disabled="busy" data-testid="adjust-submit">
            {{ busy ? 'Saving…' : direction === 'add' ? 'Add to stock' : 'Take out of stock' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
