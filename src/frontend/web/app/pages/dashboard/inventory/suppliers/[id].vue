<script setup lang="ts">
/**
 * One supplier: /dashboard/inventory/suppliers/<id>. Its contact details, lead time and notes; edit and delete with
 * ComponentManagement (a shared supplier only by platform-wide roles).
 *
 * Data: `GET /api/inventory/suppliers` (the visible list; the supplier is looked up by id),
 * `PUT / DELETE /api/inventory/suppliers/{id}`.
 */
import { apiV1 } from '~/utils/apiV1'
import { computed, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { Pencil, Trash2, Truck } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import PageHeader from '~/components/common/PageHeader.vue'
import PageState from '~/components/common/PageState.vue'
import PageSection from '~/components/common/PageSection.vue'
import PropertyList, { type PropertyItem } from '~/components/common/PropertyList.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import SkeletonPage from '~/components/skeletons/SkeletonPage.vue'
import SupplierFormDialog from '~/components/inventory/SupplierFormDialog.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { useAuthSession } from '~/composables/useAuthSession'
import { roleSatisfies } from '~/utils/roles'
import { fetchErrorMessage } from '~/utils/fetchError'
import { formatDateTime } from '~/utils/dateFormat'
import { isSharedSupplier, mayEditSupplier, type SupplierRow } from '~/utils/suppliers'

definePageMeta({ layout: 'shadcn-dashboard' })

const route = useRoute()
const router = useRouter()
const supplierId = computed(() => {
  const raw = route.params?.id
  return String(Array.isArray(raw) ? raw[0] : raw ?? '')
})

const { userRole, canAccessEveryOrganization } = useAuthSession()
const canManageComponents = computed(() => roleSatisfies(userRole.value, 'ComponentManagement'))

const supplier = ref<SupplierRow | null>(null)
const loadError = ref('')
const loaded = ref(false)
const { showSkeleton, track } = useInitialLoad(() => !!supplier.value)
usePageBreadcrumb(() => supplier.value?.name ?? '', { title: () => (supplier.value ? `${supplier.value.name} · Suppliers` : 'Suppliers') })

async function load() {
  try {
    const rows = await apiV1<SupplierRow[]>('parts-catalogue/suppliers')
    supplier.value = (Array.isArray(rows) ? rows : []).find(s => s.id === supplierId.value) ?? null
    loadError.value = ''
  } catch (caught) {
    loadError.value = fetchErrorMessage(caught, 'The supplier could not be loaded.')
  } finally {
    loaded.value = true
  }
}
onMounted(() => { void track(load()) })

const editable = computed(() => !!supplier.value && mayEditSupplier(supplier.value, { canManageComponents: canManageComponents.value, canAccessEveryOrganization: canAccessEveryOrganization.value }))
const readOnlyReason = computed(() => {
  if (!supplier.value || editable.value) return ''
  if (!canManageComponents.value) return 'Suppliers are changed by those who manage the parts catalogue.'
  return 'A shared supplier is changed by platform administrators only.'
})

const items = computed<PropertyItem[]>(() => {
  const s = supplier.value
  if (!s) return []
  return [
    { key: 'contactPerson', label: 'Contact person', value: s.contactPerson || '' },
    { key: 'email', label: 'E-mail', value: s.email || '' },
    { key: 'phoneNumber', label: 'Phone', value: s.phoneNumber || '' },
    { key: 'website', label: 'Website', value: s.website || '', mono: true },
    { key: 'leadTimeDays', label: 'Lead time', value: typeof s.leadTimeDays === 'number' ? `${s.leadTimeDays} days` : '' },
    { key: 'address', label: 'Address', value: s.address || '' },
    { key: 'id', label: 'Catalogue id', value: s.id, mono: true },
    { key: 'updatedAt', label: 'Last changed', value: s.updatedAt ? formatDateTime(s.updatedAt) : '' }
  ]
})

const editing = ref(false)
const deleting = ref(false)
async function remove() {
  const s = supplier.value
  deleting.value = false
  if (!s) return
  try {
    await apiV1(`parts-catalogue/suppliers/${encodeURIComponent(s.id)}`, { method: 'DELETE' })
    toast.success(`Supplier "${s.name}" deleted`)
    await router.push('/dashboard/inventory/suppliers')
  } catch (caught) {
    toast.error(fetchErrorMessage(caught, 'The supplier could not be deleted.'))
  }
}
</script>

<template>
  <div class="space-y-6 pb-12" data-testid="supplier-page">
    <SkeletonPage v-if="showSkeleton" />
    <PageState v-else-if="loadError" kind="error" entity="supplier" :message="loadError" back-to="/dashboard/inventory/suppliers" back-label="Back to the suppliers" @retry="load" />
    <PageState v-else-if="loaded && !supplier" kind="not-found" entity="supplier" :reference="supplierId" back-to="/dashboard/inventory/suppliers" back-label="Back to the suppliers" />
    <template v-else-if="supplier">
      <PageHeader :title="supplier.name" :icon="Truck" back-to="/dashboard/inventory/suppliers" back-label="Suppliers">
        <template #actions>
          <StatusBadge plain :tone="isSharedSupplier(supplier) ? 'info' : 'neutral'" :label="isSharedSupplier(supplier) ? 'Shared' : 'Your organisation'" />
          <template v-if="editable">
            <Button size="sm" variant="outline" class="h-8 gap-1.5" data-testid="supplier-edit" @click="editing = true"><Pencil class="size-3.5" />Edit</Button>
            <Button size="sm" variant="ghost" class="h-8 gap-1.5 text-muted-foreground hover:text-rose-700 dark:hover:text-rose-300" data-testid="supplier-delete" @click="deleting = true"><Trash2 class="size-3.5" />Delete</Button>
          </template>
        </template>
      </PageHeader>
      <p v-if="readOnlyReason" class="text-xs text-muted-foreground" data-testid="supplier-read-only">{{ readOnlyReason }}</p>

      <PageSection title="Details">
        <PropertyList :items="items" />
      </PageSection>
      <PageSection title="Notes">
        <p v-if="supplier.notes" class="text-sm whitespace-pre-line [overflow-wrap:anywhere]">{{ supplier.notes }}</p>
        <p v-else class="text-sm text-muted-foreground">No notes.</p>
      </PageSection>

      <SupplierFormDialog v-model:open="editing" :supplier="supplier" @saved="s => { supplier = s }" />
      <ConfirmActionDialog
        :open="deleting"
        title="Delete supplier"
        :description="`${supplier.name} is removed from the parts catalogue.`"
        confirm-label="Delete"
        @update:open="!$event && (deleting = false)"
        @confirm="remove"
      />
    </template>
  </div>
</template>
