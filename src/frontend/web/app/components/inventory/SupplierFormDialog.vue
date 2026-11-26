<script setup lang="ts">
/**
 * Creates a supplier (`POST /api/v1/parts-catalogue/suppliers`) or replaces one's fields (`PUT /api/v1/parts-catalogue/suppliers/{id}`).
 * ComponentManagement; the backend's refusals (400 with the reason, 403 for a shared supplier) are shown in the dialog.
 */
import { apiV1 } from '~/utils/apiV1'
import { ref, watch } from 'vue'
import { Dialog, DialogDescription, DialogFooter, DialogHeader, DialogScrollContent, DialogTitle } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { fetchErrorMessage } from '~/utils/fetchError'
import { emptySupplierForm, supplierBody, supplierToForm, type SupplierForm, type SupplierRow } from '~/utils/suppliers'

const props = defineProps<{ open: boolean; supplier?: SupplierRow | null }>()
const emit = defineEmits<{ 'update:open': [value: boolean]; saved: [supplier: SupplierRow] }>()

const form = ref<SupplierForm>(emptySupplierForm())
const problems = ref<string[]>([])
const saving = ref(false)

watch(() => [props.open, props.supplier?.id] as const, ([open]) => {
  if (!open) return
  form.value = props.supplier ? supplierToForm(props.supplier) : emptySupplierForm()
  problems.value = []
}, { immediate: true })

const FIELDS: Array<{ key: keyof SupplierForm; label: string; type?: string; placeholder?: string }> = [
  { key: 'name', label: 'Name (required)' },
  { key: 'contactPerson', label: 'Contact person' },
  { key: 'email', label: 'E-mail', type: 'email' },
  { key: 'phoneNumber', label: 'Phone', type: 'tel' },
  { key: 'website', label: 'Website', type: 'url', placeholder: 'https://' },
  { key: 'leadTimeDays', label: 'Lead time (days)', type: 'number' },
  { key: 'address', label: 'Address' }
]

async function save() {
  const checked = supplierBody(form.value)
  if ('problems' in checked) { problems.value = checked.problems; return }
  saving.value = true
  problems.value = []
  try {
    const saved = props.supplier
      ? await apiV1<SupplierRow>(`parts-catalogue/suppliers/${encodeURIComponent(props.supplier.id)}`, { method: 'PUT', body: { ...checked.body, id: props.supplier.id } })
      : await apiV1<SupplierRow>('parts-catalogue/suppliers', { method: 'POST', body: checked.body })
    emit('saved', saved)
    emit('update:open', false)
  } catch (caught) {
    problems.value = [fetchErrorMessage(caught, 'The supplier could not be saved.')]
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogScrollContent class="sm:max-w-lg">
      <form class="contents" data-testid="supplier-form" @submit.prevent="save">
        <DialogHeader>
          <DialogTitle>{{ supplier ? `Edit ${supplier.name}` : 'New supplier' }}</DialogTitle>
          <DialogDescription>{{ supplier ? 'Saving replaces every field; an emptied field is cleared.' : 'The supplier belongs to your organisation.' }}</DialogDescription>
        </DialogHeader>
        <div class="grid gap-3 sm:grid-cols-2">
          <div v-for="f in FIELDS" :key="f.key" class="space-y-1" :class="{ 'sm:col-span-2': f.key === 'name' || f.key === 'address' }">
            <label :for="`supplier-${f.key}`" class="text-xs font-semibold text-muted-foreground">{{ f.label }}</label>
            <Input :id="`supplier-${f.key}`" v-model="form[f.key]" :type="f.type || 'text'" :placeholder="f.placeholder" class="h-9 text-sm bg-background" :data-testid="`supplier-${f.key}`" />
          </div>
          <div class="space-y-1 sm:col-span-2">
            <label for="supplier-notes" class="text-xs font-semibold text-muted-foreground">Notes</label>
            <textarea id="supplier-notes" v-model="form.notes" rows="3" class="w-full rounded-md border border-border bg-background px-3 py-2 text-sm text-foreground focus:outline-none focus:ring-1 focus:ring-ring" data-testid="supplier-notes" />
          </div>
        </div>
        <ul v-if="problems.length" class="list-disc pl-5 text-xs text-rose-700 dark:text-rose-300" role="alert" data-testid="supplier-problems">
          <li v-for="p in problems" :key="p">{{ p }}</li>
        </ul>
        <DialogFooter>
          <Button type="button" variant="ghost" size="sm" @click="emit('update:open', false)">Cancel</Button>
          <Button type="submit" size="sm" :disabled="saving" data-testid="supplier-save">{{ saving ? 'Saving…' : supplier ? 'Save' : 'Create supplier' }}</Button>
        </DialogFooter>
      </form>
    </DialogScrollContent>
  </Dialog>
</template>
