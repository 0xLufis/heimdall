<script setup lang="ts">
/**
 * The organisations the caller may see, as a table; each opens on its own page
 * (/dashboard/organizations/<id>) with its member roster. Create and edit (name, time zone) stay here in a drawer.
 */
import { ref, computed, watch, onMounted } from 'vue'
import { toast } from 'vue-sonner'
import { Plus, Pencil, Trash2, Building2, X } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import RbacButton from '~/components/common/RbacButton.vue'
import { Input } from '~/components/ui/input'
import PageHeader from '~/components/common/PageHeader.vue'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import EmptyState from '~/components/common/EmptyState.vue'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import TimeZoneSelect from '~/components/common/TimeZoneSelect.vue'
import { DEFAULT_TIME_ZONE, timeZoneLabel } from '~/utils/timeZones'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import { formatDate } from '~/utils/dateFormat'
import type { TableSort } from '~/utils/dataTable'

definePageMeta({
  layout: 'shadcn-dashboard'
})

// Organization management goes through the BFF (/api/organizations/*), which enforces the
// OrganizationManagement policy: Heimdall admins manage every organization, managers and granted
// users create organizations and manage the ones they are a member of (delete: owners only).
// Better-Auth's organization plugin only lets an organization's own owners / admins act.
const canCreate = ref(false)

/** Message of an h3 error answered by a BFF route. */
function errorMessage(e: any, fallback: string): string {
  return e?.data?.statusMessage || e?.statusMessage || e?.data?.message || e?.message || fallback
}

const loading = ref(true)
const creating = ref(false)
const showCreateModal = ref(false)
const orgs = ref<any[]>([])
const editingOrg = ref<any>(null)

const newOrgName = ref('')
const newOrgSlug = ref('')
// IANA zone of the plant: its day counts (ticket trend, escalation overview) and schedules without their own zone use it.
const newOrgTimeZone = ref(DEFAULT_TIME_ZONE)

async function fetchOrgs() {
  loading.value = true
  try {
    const res = await $fetch<{ success: boolean; canCreate?: boolean; organizations: any[] }>('/api/organizations')
    // An empty list is a valid answer (a user without memberships). It used to trigger
    // /api/dev/seed-admin, which creates 90 mock users and resets the admin account.
    orgs.value = res?.organizations || []
    canCreate.value = res?.canCreate === true
  } catch (e) {
    console.error('Error fetching organizations:', e)
  } finally {
    loading.value = false
  }
}

async function handleSubmitOrg() {
  creating.value = true
  try {
    if (editingOrg.value) {
      const body: { name?: string; timeZone?: string } = {}
      if (newOrgName.value.trim() !== editingOrg.value.name) body.name = newOrgName.value.trim()
      if (newOrgTimeZone.value !== (editingOrg.value.timeZone || DEFAULT_TIME_ZONE)) body.timeZone = newOrgTimeZone.value
      if (body.name || body.timeZone) await $fetch(`/api/organizations/${editingOrg.value.id}`, { method: 'PATCH', body })
      toast.success('Organization updated successfully')
    } else {
      await $fetch('/api/organizations', { method: 'POST', body: { name: newOrgName.value, slug: newOrgSlug.value, timeZone: newOrgTimeZone.value } })
      toast.success('Organization created successfully')
    }

    showCreateModal.value = false
    newOrgName.value = ''
    newOrgSlug.value = ''
    newOrgTimeZone.value = DEFAULT_TIME_ZONE
    editingOrg.value = null
    await fetchOrgs()
  } catch (e) {
    toast.error(errorMessage(e, 'Operation failed'))
  } finally {
    creating.value = false
  }
}

const sort = ref<TableSort | null>({ key: 'name', dir: 'asc' })
const filter = ref('')
const shown = computed(() => {
  const q = filter.value.trim().toLowerCase()
  return q ? orgs.value.filter(o => `${o.name} ${o.slug} ${o.ouPath || ''}`.toLowerCase().includes(q)) : orgs.value
})
const orgTo = (org: any) => `/dashboard/organizations/${encodeURIComponent(org.id)}`
const columns: DataTableColumn[] = [
  { key: 'name', label: 'Organization', sortable: true, class: 'min-w-56' },
  { key: 'slug', label: 'Slug', sortable: true, class: 'font-mono text-xs' },
  { key: 'memberCount', label: 'Members', sortable: true, align: 'right' },
  { key: 'timeZone', label: 'Time zone', sortable: true, sortValue: o => o.timeZone || DEFAULT_TIME_ZONE, hideBelow: 'md', class: 'whitespace-nowrap' },
  { key: 'ouPath', label: 'Directory OU', sortable: true, hideBelow: 'lg' },
  { key: 'vlan', label: 'VLAN', sortable: true, sortValue: o => (o.vlanId != null ? Number(o.vlanId) : null), hideBelow: 'lg' },
  { key: 'createdAt', label: 'Created', sortable: true, sortValue: o => (o.createdAt ? Date.parse(o.createdAt) : null), hideBelow: 'md', class: 'whitespace-nowrap' },
  { key: 'actions', label: '', align: 'right', class: 'whitespace-nowrap' }
]

const deleting = ref<any>(null)

async function handleDeleteOrg(org: any) {
  deleting.value = null
  try {
    await $fetch(`/api/organizations/${org.id}`, { method: 'DELETE' })
    toast.success(`Organization "${org.name}" deleted`)
    await fetchOrgs()
  } catch (e) {
    toast.error(errorMessage(e, 'Delete failed'))
  }
}

function handleEditOrg(org: any) {
  editingOrg.value = org
  newOrgName.value = org.name
  newOrgSlug.value = org.slug
  newOrgTimeZone.value = org.timeZone || DEFAULT_TIME_ZONE
  showCreateModal.value = true
}

watch(newOrgName, (val) => {
  if (!editingOrg.value) {
    newOrgSlug.value = val.toLowerCase().replace(/\s+/g, '-').replace(/[^a-z0-9-]/g, '')
  }
})

watch(showCreateModal, (val) => {
  if (!val) {
    editingOrg.value = null
    newOrgName.value = ''
    newOrgSlug.value = ''
    newOrgTimeZone.value = DEFAULT_TIME_ZONE
  }
})

onMounted(() => {
  fetchOrgs()
})
</script>

<template>
  <div class="space-y-6">
    <PageHeader title="Organizations" subtitle="Plants, sites and their members." :icon="Building2">
      <template #actions>
        <RbacButton
          :has-permission="canCreate"
          tooltip="Requires the OrganizationManagement right: Heimdall administrators, middle managers and up, or an explicit grant."
          size="sm"
          class="h-8 text-xs gap-1.5"
          @click="showCreateModal = true"
        >
          <Plus class="size-3.5" />
          <span>Create Organization</span>
        </RbacButton>
      </template>
    </PageHeader>

    <SkeletonTable v-if="loading && orgs.length === 0" />

    <EmptyState
      v-else-if="orgs.length === 0"
      :icon="Building2"
      title="No organisation yet."
      description="An organisation bounds who sees which stations, tickets and inventory."
    >
      <Button v-if="canCreate" size="sm" class="h-8" @click="showCreateModal = true">Create Organization</Button>
    </EmptyState>

    <template v-else>
      <div class="flex flex-wrap items-center justify-between gap-3">
        <Input v-model="filter" type="search" aria-label="Filter organizations" placeholder="Filter by name, slug or OU" class="h-9 w-full sm:w-80 text-sm bg-background" />
        <span class="text-xs text-muted-foreground tabular-nums">{{ shown.length }} of {{ orgs.length }}</span>
      </div>
      <div class="rounded-lg border border-border bg-card overflow-hidden" data-testid="organizations-table">
        <DataTable v-model:sort="sort" :columns="columns" :rows="shown" :row-to="orgTo" caption="Organizations" empty="No organisation matches the filter.">
          <template #head-actions><span class="sr-only">Actions</span></template>
          <template #cell-name="{ row }">
            <NuxtLink :to="orgTo(row)" class="font-medium text-foreground hover:underline rounded-sm focus-visible:outline-2 focus-visible:outline-ring">{{ row.name }}</NuxtLink>
          </template>
          <template #cell-memberCount="{ row }"><span class="tabular-nums">{{ row.memberCount ?? 0 }}</span></template>
          <template #cell-timeZone="{ row }"><span class="text-muted-foreground">{{ timeZoneLabel(row.timeZone) }}</span></template>
          <template #cell-ouPath="{ row }">
            <span v-if="row.ouPath" class="font-mono text-xs" :title="row.ouPath">{{ row.ouPath.split(',')[0].replace('OU=', '') }}</span>
            <span v-else class="text-muted-foreground">—</span>
          </template>
          <template #cell-vlan="{ row }">
            <span v-if="row.vlanId != null && row.vlanId !== ''" class="tabular-nums">{{ row.vlanId }}</span>
            <span v-else class="text-muted-foreground">—</span>
          </template>
          <template #cell-createdAt="{ row }"><span class="text-muted-foreground tabular-nums">{{ formatDate(row.createdAt) }}</span></template>
          <template #cell-actions="{ row }">
            <span class="inline-flex items-center gap-0.5">
              <RbacButton
                :has-permission="!!row.canManage"
                :show-lock-icon="false"
                tooltip="Requires the OrganizationManagement right and membership of this organization (Heimdall administrators: any)."
                variant="ghost" size="icon" class="size-8 text-muted-foreground hover:text-foreground"
                :aria-label="`Edit ${row.name}`" title="Edit"
                @click="handleEditOrg(row)"
              ><Pencil class="size-3.5" /></RbacButton>
              <RbacButton
                :has-permission="!!row.canDelete"
                :show-lock-icon="false"
                tooltip="Only an owner of this organization (or a Heimdall administrator) can delete it."
                variant="ghost" size="icon" class="size-8 text-muted-foreground hover:text-rose-700 dark:hover:text-rose-300"
                :aria-label="`Delete ${row.name}`" title="Delete"
                @click="deleting = row"
              ><Trash2 class="size-3.5" /></RbacButton>
            </span>
          </template>
        </DataTable>
      </div>
    </template>

    <ConfirmActionDialog
      :open="!!deleting"
      title="Delete organisation"
      :description="deleting ? `${deleting.name} and its memberships are removed. This cannot be undone.` : ''"
      confirm-label="Delete"
      @update:open="!$event && (deleting = null)"
      @confirm="handleDeleteOrg(deleting)"
    />

    <!-- Create/Edit Org Drawer (Zero Overlays) -->
    <div
      v-if="showCreateModal"
      class="fixed inset-y-0 right-0 z-40 w-full max-w-md bg-card border-l border-border shadow-2xl flex flex-col animate-in slide-in-from-right duration-200"
    >
      <div class="p-6 border-b border-border flex items-center justify-between bg-muted/20">
        <div>
          <h3 class="text-base font-bold text-foreground flex items-center gap-2.5">
            <Building2 class="size-4 shrink-0 text-muted-foreground" />
            {{ editingOrg ? 'Edit Organization' : 'Create Organization' }}
          </h3>
          <p class="text-xs text-muted-foreground mt-1">
            Define operational boundaries and plant identity.
          </p>
        </div>
        <button
          type="button"
          @click="showCreateModal = false"
          class="p-2 rounded-lg text-muted-foreground hover:text-foreground hover:bg-muted transition-colors cursor-pointer"
          title="Close drawer"
        >
          <X class="size-4" />
        </button>
      </div>

      <form @submit.prevent="handleSubmitOrg" class="p-6 space-y-4 flex-1 overflow-y-auto">
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-muted-foreground">Organization Name</label>
          <Input
            v-model="newOrgName"
            required
            placeholder="e.g. Assembly Line Operations"
            class="rounded-lg h-9 border-input bg-background text-foreground text-xs"
          />
        </div>
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-muted-foreground">System Slug (Generated)</label>
          <Input
            v-model="newOrgSlug"
            disabled
            class="rounded-lg h-9 border-input bg-muted/50 text-muted-foreground font-mono text-xs cursor-not-allowed"
          />
        </div>

        <div class="space-y-1.5">
          <label for="org-form-time-zone" class="text-xs font-medium text-muted-foreground">Time zone</label>
          <TimeZoneSelect id="org-form-time-zone" v-model="newOrgTimeZone" />
          <p class="text-xs text-muted-foreground">Ticket and escalation day counts use this zone; so do Lua schedules saved without their own.</p>
        </div>

        <div class="flex justify-end gap-2.5 pt-4 border-t border-border">
          <Button
            type="button"
            variant="ghost"
            size="sm"
            @click="showCreateModal = false"
            class="rounded-lg h-8 text-xs font-medium text-muted-foreground hover:text-foreground"
          >
            Cancel
          </Button>
          <Button
            type="submit"
            size="sm"
            :disabled="creating"
            class="rounded-lg h-8 text-xs font-medium px-4"
          >
            {{ creating ? 'Saving...' : (editingOrg ? 'Update Organization' : 'Create Organization') }}
          </Button>
        </div>
      </form>
    </div>
  </div>
</template>
