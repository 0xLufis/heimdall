<script setup lang="ts">
/**
 * Installs a serialized part on a station (r9 flow review): the lifecycle transition `in_machine`
 * (`POST /api/inventory/parts/{id}/lifecycle`, booked in the usage ledger), which used to be reachable only inside
 * Edit Asset. The stations are the registry's (`/api/inventory/indexing`), by their identifier.
 */
import { ref, watch, computed } from 'vue'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { Label } from '~/components/ui/label'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { fetchErrorMessage } from '~/utils/fetchError'
import { usePartsInventory } from '~/composables/usePartsInventory'
import type { InventoryPart } from '~/types/inventory'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const props = defineProps<{ open: boolean; part: InventoryPart | null }>()
const emit = defineEmits<{ (e: 'update:open', value: boolean): void; (e: 'installed'): void }>()

const { indexedFields, fetchIndexedFields, transitionLifecycle } = usePartsInventory()

const machineId = ref('')
const notes = ref('')
const error = ref('')
const busy = ref(false)

watch(() => props.open, async (open) => {
  if (!open) return
  machineId.value = ''
  notes.value = ''
  error.value = ''
  await fetchIndexedFields()
}, { immediate: true })

const stationOptions = computed(() => indexedFields.value.machines
  .map(m => ({ id: m.id, label: m.name }))
  .sort((a, b) => a.label.localeCompare(b.label)))

async function submit() {
  if (!props.part) return
  if (!machineId.value) {
    error.value = t('inventory.installDialog.errStation')
    return
  }
  busy.value = true
  error.value = ''
  try {
    const station = indexedFields.value.machines.find(m => m.id === machineId.value)
    await transitionLifecycle(props.part.id, 'in_machine', { machineId: machineId.value, machineName: station?.name, notes: notes.value.trim() || undefined })
    emit('installed')
    emit('update:open', false)
  } catch (caught) {
    error.value = fetchErrorMessage(caught, t('inventory.installDialog.notInstalled'))
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent class="sm:max-w-md" data-testid="install-dialog">
      <DialogHeader>
        <DialogTitle>{{ t('inventory.item.install') }}</DialogTitle>
        <DialogDescription>
          {{ t('inventory.installDialog.description', { part: part?.displayName || part?.name }) }}
        </DialogDescription>
      </DialogHeader>
      <form class="space-y-3" @submit.prevent="submit">
        <div class="space-y-1.5">
          <Label class="text-xs">{{ t('inventory.installDialog.station') }}</Label>
          <SearchableSelect
            v-model="machineId"
            :aria-label="t('inventory.installDialog.station')"
            :options="stationOptions"
            :placeholder="t('inventory.installDialog.stationPlaceholder')"
            empty-value=""
            data-testid="install-station"
          />
        </div>
        <div class="space-y-1.5">
          <Label for="install-notes" class="text-xs">{{ t('inventory.installDialog.note') }}</Label>
          <Input id="install-notes" v-model="notes" :placeholder="t('inventory.installDialog.notePlaceholder')" />
        </div>
        <p v-if="error" role="alert" class="text-xs text-destructive" data-testid="install-error">{{ error }}</p>
        <DialogFooter class="gap-2">
          <Button type="button" variant="outline" size="sm" :disabled="busy" @click="emit('update:open', false)">{{ t('common.actions.cancel') }}</Button>
          <Button type="submit" size="sm" :disabled="busy" data-testid="install-submit">{{ busy ? t('inventory.installDialog.installing') : t('inventory.installDialog.submit') }}</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
