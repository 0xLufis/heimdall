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
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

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
usePageBreadcrumb(() => supplier.value?.name ?? '', { title: () => (supplier.value ? `${supplier.value.name} · ${t('nav.items.suppliers')}` : t('nav.items.suppliers')) })

async function load() {
  try {
    const rows = await apiV1<SupplierRow[]>('parts-catalogue/suppliers')
    supplier.value = (Array.isArray(rows) ? rows : []).find(s => s.id === supplierId.value) ?? null
    loadError.value = ''
  } catch (caught) {
    loadError.value = fetchErrorMessage(caught, t('inventory.suppliers.loadOneFailed'))
  } finally {
    loaded.value = true
  }
}
onMounted(() => { void track(load()) })

const editable = computed(() => !!supplier.value && mayEditSupplier(supplier.value, { canManageComponents: canManageComponents.value, canAccessEveryOrganization: canAccessEveryOrganization.value }))
const readOnlyReason = computed(() => {
  if (!supplier.value || editable.value) return ''
  if (!canManageComponents.value) return t('inventory.suppliers.readOnlyRole')
  return t('inventory.suppliers.readOnlyShared')
})

const items = computed<PropertyItem[]>(() => {
  const s = supplier.value
  if (!s) return []
  return [
    { key: 'contactPerson', label: t('inventory.suppliers.contactPerson'), value: s.contactPerson || '' },
    { key: 'email', label: t('inventory.suppliers.email'), value: s.email || '' },
    { key: 'phoneNumber', label: t('inventory.suppliers.phone'), value: s.phoneNumber || '' },
    { key: 'website', label: t('inventory.suppliers.website'), value: s.website || '', mono: true },
    { key: 'leadTimeDays', label: t('inventory.suppliers.colLeadTime'), value: typeof s.leadTimeDays === 'number' ? t('inventory.suppliers.leadDays', { count: s.leadTimeDays }) : '' },
    { key: 'address', label: t('inventory.suppliers.address'), value: s.address || '' },
    { key: 'id', label: t('inventory.suppliers.catalogueId'), value: s.id, mono: true },
    { key: 'updatedAt', label: t('inventory.suppliers.lastChanged'), value: s.updatedAt ? formatDateTime(s.updatedAt) : '' }
  ]
})

const editing = ref(false)
const onSaved = (s: SupplierRow) => { supplier.value = s }
const deleting = ref(false)
async function remove() {
  const s = supplier.value
  deleting.value = false
  if (!s) return
  try {
    await apiV1(`parts-catalogue/suppliers/${encodeURIComponent(s.id)}`, { method: 'DELETE' })
    toast.success(t('inventory.suppliers.deleted', { name: s.name }))
    await router.push('/dashboard/inventory/suppliers')
  } catch (caught) {
    toast.error(fetchErrorMessage(caught, t('inventory.suppliers.deleteFailed')))
  }
}
</script>

<template>
  <div class="space-y-6 pb-12" data-testid="supplier-page">
    <SkeletonPage v-if="showSkeleton" />
    <PageState v-else-if="loadError" kind="error" :entity="t('inventory.suppliers.entity')" :message="loadError" back-to="/dashboard/inventory/suppliers" :back-label="t('inventory.suppliers.backToSuppliers')" @retry="load" />
    <PageState v-else-if="loaded && !supplier" kind="not-found" :entity="t('inventory.suppliers.entity')" :reference="supplierId" back-to="/dashboard/inventory/suppliers" :back-label="t('inventory.suppliers.backToSuppliers')" />
    <template v-else-if="supplier">
      <PageHeader :title="supplier.name" :icon="Truck" back-to="/dashboard/inventory/suppliers" :back-label="t('nav.items.suppliers')">
        <template #actions>
          <StatusBadge plain :tone="isSharedSupplier(supplier) ? 'info' : 'neutral'" :label="isSharedSupplier(supplier) ? t('inventory.suppliers.shared') : t('inventory.suppliers.own')" />
          <template v-if="editable">
            <Button size="sm" variant="outline" class="h-8 gap-1.5" data-testid="supplier-edit" @click="editing = true"><Pencil class="size-3.5" />{{ t('common.actions.edit') }}</Button>
            <Button size="sm" variant="ghost" class="h-8 gap-1.5 text-muted-foreground hover:text-rose-700 dark:hover:text-rose-300" data-testid="supplier-delete" @click="deleting = true"><Trash2 class="size-3.5" />{{ t('common.actions.delete') }}</Button>
          </template>
        </template>
      </PageHeader>
      <p v-if="readOnlyReason" class="text-xs text-muted-foreground" data-testid="supplier-read-only">{{ readOnlyReason }}</p>

      <PageSection :title="t('common.words.details')">
        <PropertyList :items="items" />
      </PageSection>
      <PageSection :title="t('common.words.notes')">
        <p v-if="supplier.notes" class="text-sm whitespace-pre-line [overflow-wrap:anywhere]">{{ supplier.notes }}</p>
        <p v-else class="text-sm text-muted-foreground">{{ t('inventory.suppliers.noNotes') }}</p>
      </PageSection>

      <SupplierFormDialog v-model:open="editing" :supplier="supplier" @saved="onSaved" />
      <ConfirmActionDialog
        :open="deleting"
        :title="t('inventory.suppliers.deleteTitle')"
        :description="t('inventory.suppliers.deleteText', { name: supplier.name })"
        :confirm-label="t('common.actions.delete')"
        @update:open="!$event && (deleting = false)"
        @confirm="remove"
      />
    </template>
  </div>
</template>
