<script setup lang="ts">
import { ref, watch, onMounted } from 'vue'
import { toast } from 'vue-sonner'
import { Plus, Users, Trash2, Building2, X } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import RbacButton from '~/components/common/RbacButton.vue'
import { Input } from '~/components/ui/input'
import DashboardOrgCard from '~/components/dashboard/OrgCard.vue'
import { asFetchError } from '~/utils/fetchError'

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
const showMembersModal = ref(false)
const orgs = ref<any[]>([])
const members = ref<any[]>([])
const loadingMembers = ref(false)
const selectedOrg = ref<any>(null)
const editingOrg = ref<any>(null)

const newOrgName = ref('')
const newOrgSlug = ref('')

// Invite state
const inviteEmail = ref('')
const inviteRole = ref<'member' | 'admin' | 'owner'>('member')
const inviting = ref(false)

// Remove state
const removingMemberId = ref<string | null>(null)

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
      await $fetch(`/api/organizations/${editingOrg.value.id}`, { method: 'PATCH', body: { name: newOrgName.value } })
      toast.success('Organization updated successfully')
    } else {
      await $fetch('/api/organizations', { method: 'POST', body: { name: newOrgName.value, slug: newOrgSlug.value } })
      toast.success('Organization created successfully')
    }

    showCreateModal.value = false
    newOrgName.value = ''
    newOrgSlug.value = ''
    editingOrg.value = null
    await fetchOrgs()
  } catch (e) {
    toast.error(errorMessage(e, 'Operation failed'))
  } finally {
    creating.value = false
  }
}

async function handleDeleteOrg(org: any) {
  try {
    await $fetch(`/api/organizations/${org.id}`, { method: 'DELETE' })
    toast.success(`Organization "${org.name}" deleted`)
    await fetchOrgs()
  } catch (e) {
    toast.error(errorMessage(e, 'Delete failed'))
  }
}

async function handleManageMembers(org: any) {
  selectedOrg.value = org
  showMembersModal.value = true
  inviteEmail.value = ''
  inviteRole.value = 'member'
  loadingMembers.value = true
  try {
    const res = await $fetch<{ success: boolean; members: any[] }>(`/api/organizations/${org.id}/members`)
    if (res && res.members) {
      members.value = res.members
    }
  } catch (e) {
    console.error('Error fetching org members:', e)
  } finally {
    loadingMembers.value = false
  }
}

async function handleInviteMember() {
  if (!selectedOrg.value || !inviteEmail.value) return
  inviting.value = true
  try {
    // A Heimdall user is added directly; an unknown address gets an invitation.
    try {
      await $fetch(`/api/organizations/${selectedOrg.value.id}/members`, {
        method: 'POST',
        body: { email: inviteEmail.value, role: inviteRole.value }
      })
      toast.success(`${inviteEmail.value} added to ${selectedOrg.value.name}`)
    } catch (caught) {
      const e = asFetchError(caught)
      if (e?.statusCode !== 404 && e?.response?.status !== 404) throw caught
      await $fetch(`/api/organizations/${selectedOrg.value.id}/invitations`, {
        method: 'POST',
        body: { email: inviteEmail.value, role: inviteRole.value }
      })
      toast.success(`Invitation dispatched to ${inviteEmail.value}`)
    }
    inviteEmail.value = ''
    // Refresh member list
    const res = await $fetch<{ success: boolean; members: any[] }>(`/api/organizations/${selectedOrg.value.id}/members`)
    if (res?.members) members.value = res.members
    // Refresh org list for updated member count
    await fetchOrgs()
  } catch (e) {
    toast.error(errorMessage(e, 'Invite failed'))
  } finally {
    inviting.value = false
  }
}

async function handleRemoveMember(mem: any) {
  if (!selectedOrg.value) return
  removingMemberId.value = mem.id
  try {
    await $fetch(`/api/organizations/${selectedOrg.value.id}/members/${mem.id}`, { method: 'DELETE' })
    toast.success(`Removed member ${mem.user.name}`)
    members.value = members.value.filter(m => m.id !== mem.id)
    // Refresh org list for updated member count
    await fetchOrgs()
  } catch (e) {
    toast.error(errorMessage(e, 'Remove failed'))
  } finally {
    removingMemberId.value = null
  }
}

async function handleChangeMemberRole(mem: any, role: string) {
  if (!selectedOrg.value || role === mem.role) return
  try {
    await $fetch(`/api/organizations/${selectedOrg.value.id}/members/${mem.id}`, { method: 'PATCH', body: { role } })
    toast.success(`${mem.user.name} is now ${role}`)
    mem.role = role
  } catch (e) {
    toast.error(errorMessage(e, 'Role change failed'))
    // Re-read so the select shows the role that is really stored.
    const res = await $fetch<{ success: boolean; members: any[] }>(`/api/organizations/${selectedOrg.value.id}/members`).catch(() => null)
    if (res?.members) members.value = res.members
  }
}

function handleEditOrg(org: any) {
  editingOrg.value = org
  newOrgName.value = org.name
  newOrgSlug.value = org.slug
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
  }
})

onMounted(() => {
  fetchOrgs()
})
</script>

<template>
  <div class="space-y-6">
    <!-- Header Area -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 pb-2 border-b border-border">
      <div class="flex items-center gap-3">
        <div class="p-2.5 rounded-xl bg-muted border border-border text-foreground">
          <Building2 class="size-6" />
        </div>
        <div>
          <h1 class="text-2xl font-bold tracking-tight text-foreground">
            Plant Organizations & Multi-Tenant Boundaries
          </h1>
          <p class="text-sm text-muted-foreground mt-0.5">
            Multi-tenant plant isolation, site governance, and member assignment
          </p>
        </div>
      </div>

      <div class="flex items-center gap-3">
        <RbacButton
          :has-permission="canCreate"
          tooltip="Requires the OrganizationManagement right: Heimdall administrators, middle managers and up, or an explicit grant."
          @click="showCreateModal = true"
          class="bg-indigo-600 hover:bg-indigo-500 text-white rounded-lg px-3.5 h-8 text-xs font-medium shadow-sm transition-colors border border-indigo-500/30"
        >
          <Plus class="size-3.5 mr-1.5" />
          <span>Create Organization</span>
        </RbacButton>
      </div>
    </div>

    <!-- Organizations Grid -->
    <div v-if="loading && orgs.length === 0" class="flex flex-col items-center justify-center py-24 gap-3">
      <div class="animate-spin rounded-full size-8 border-b-2 border-primary"></div>
      <p class="text-xs font-medium text-muted-foreground">Loading organizations...</p>
    </div>

    <div v-else-if="orgs.length === 0" class="bg-card border border-dashed border-border rounded-xl p-16 text-center shadow-sm">
      <div class="size-14 bg-muted/50 rounded-xl flex items-center justify-center mx-auto mb-3 border border-border text-muted-foreground">
        <Building2 class="size-7" />
      </div>
      <h4 class="text-base font-bold text-foreground">No Organizations Configured</h4>
      <p class="text-muted-foreground mt-1 max-w-sm mx-auto text-xs">Configure your first organization to establish secure operational boundaries.</p>
      <Button
        v-if="canCreate"
        @click="showCreateModal = true"
        class="mt-5 bg-indigo-600 hover:bg-indigo-500 text-white rounded-lg px-4 h-8 font-medium text-xs shadow-sm transition-colors"
      >
        Create Organization
      </Button>
    </div>

    <div v-else class="grid grid-cols-1 md:grid-cols-2 lg:grid-cols-3 gap-5">
      <DashboardOrgCard
        v-for="org in orgs"
        :key="org.id"
        :org="org"
        @manage-members="handleManageMembers"
        @edit="handleEditOrg"
        @delete="handleDeleteOrg"
      />
    </div>

    <!-- Create/Edit Org Drawer (Zero Overlays) -->
    <div
      v-if="showCreateModal"
      class="fixed inset-y-0 right-0 z-40 w-full max-w-md bg-card border-l border-border shadow-2xl flex flex-col animate-in slide-in-from-right duration-200"
    >
      <div class="p-6 border-b border-border flex items-center justify-between bg-muted/20">
        <div>
          <h3 class="text-base font-bold text-foreground flex items-center gap-2.5">
            <div class="p-2 bg-muted border border-border rounded-lg text-foreground">
              <Building2 class="size-4" />
            </div>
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
            class="bg-indigo-600 hover:bg-indigo-500 text-white rounded-lg h-8 text-xs font-medium px-4 shadow-sm transition-colors"
          >
            {{ creating ? 'Saving...' : (editingOrg ? 'Update Organization' : 'Create Organization') }}
          </Button>
        </div>
      </form>
    </div>

    <!-- Manage Members Drawer (Zero Overlays) -->
    <div
      v-if="showMembersModal"
      class="fixed inset-y-0 right-0 z-40 w-full max-w-xl bg-card border-l border-border shadow-2xl flex flex-col animate-in slide-in-from-right duration-200"
    >
      <div class="p-6 border-b border-border flex items-center justify-between bg-muted/20">
        <div>
          <h3 class="text-base font-bold text-foreground flex items-center gap-2.5">
            <div class="p-2 bg-muted border border-border rounded-lg text-foreground">
              <Users class="size-4" />
            </div>
            Organization Members
          </h3>
          <p class="text-xs text-muted-foreground mt-1">
            Active members assigned to: {{ selectedOrg?.name }}
          </p>
        </div>
        <button
          type="button"
          @click="showMembersModal = false"
          class="p-2 rounded-lg text-muted-foreground hover:text-foreground hover:bg-muted transition-colors cursor-pointer"
          title="Close drawer"
        >
          <X class="size-4" />
        </button>
      </div>

      <div class="p-6 space-y-4 flex-1 overflow-y-auto">
        <div v-if="loadingMembers" class="flex flex-col items-center justify-center py-10 gap-2.5">
          <div class="size-6 border-2 border-primary border-t-transparent rounded-full animate-spin"></div>
          <span class="text-xs font-medium text-muted-foreground">Retrieving roster...</span>
        </div>
        <div v-else class="space-y-2.5 max-h-[360px] overflow-y-auto pr-1">
          <div v-if="members.length === 0" class="text-center py-8 text-muted-foreground text-xs font-medium">
            No members assigned to this organization.
          </div>
          <div
            v-for="mem in members"
            :key="mem.id"
            v-ctx:user="mem.user"
            class="flex items-center justify-between p-3 bg-card border border-border rounded-lg group hover:border-border/80 hover:bg-muted/30 transition-colors"
          >
            <div class="flex items-center gap-3">
              <div class="size-8 rounded-lg bg-muted flex items-center justify-center text-xs font-bold text-foreground">
                {{ mem.user.name.charAt(0) }}
              </div>
              <div>
                <p class="text-xs font-semibold text-foreground">{{ mem.user.name }}</p>
                <select
                  v-if="selectedOrg?.canManage"
                  :value="mem.role"
                  class="mt-0.5 bg-background border border-input rounded px-1.5 h-6 text-[11px] text-muted-foreground font-medium focus:outline-none focus:ring-1 focus:ring-ring"
                  title="Member role in this organization"
                  @change="handleChangeMemberRole(mem, ($event.target as HTMLSelectElement).value)"
                >
                  <option value="member">member</option>
                  <option value="admin">admin</option>
                  <option value="owner">owner</option>
                </select>
                <p v-else class="text-[11px] text-muted-foreground font-medium capitalize">{{ mem.role }}</p>
              </div>
            </div>
            <Button
              v-if="selectedOrg?.canManage"
              variant="ghost"
              size="icon"
              class="size-7 text-muted-foreground hover:text-rose-600 dark:hover:text-rose-400 hover:bg-rose-500/10 rounded-md transition-colors"
              :disabled="removingMemberId === mem.id"
              @click="handleRemoveMember(mem)"
              title="Remove Member"
            >
              <Trash2 v-if="removingMemberId !== mem.id" class="size-3.5" />
              <div v-else class="size-3.5 border-2 border-rose-500 border-t-transparent rounded-full animate-spin" />
            </Button>
          </div>
        </div>

        <!-- Invite Member Form -->
        <div v-if="selectedOrg?.canManage" class="pt-4 border-t border-border space-y-2.5">
          <p class="text-xs font-medium text-muted-foreground">Add or Invite Member by Email</p>
          <div class="flex gap-2">
            <Input
              v-model="inviteEmail"
              type="email"
              placeholder="colleague@plant.org"
              class="flex-1 rounded-lg h-8 border-input bg-background text-foreground text-xs"
            />
            <select
              v-model="inviteRole"
              class="bg-background border border-input rounded-lg px-2.5 text-xs text-foreground h-8 focus:outline-none focus:ring-1 focus:ring-ring font-medium"
            >
              <option value="member">Member</option>
              <option value="admin">Admin</option>
              <option value="owner">Owner</option>
            </select>
            <Button
              size="sm"
              @click="handleInviteMember"
              :disabled="inviting || !inviteEmail"
              class="h-8 px-3 bg-indigo-600 hover:bg-indigo-500 text-white rounded-lg text-xs font-medium disabled:opacity-50 transition-colors"
            >
              {{ inviting ? '...' : 'Invite' }}
            </Button>
          </div>
        </div>

        <div class="pt-3 border-t border-border flex justify-end">
          <Button
            variant="outline"
            size="sm"
            @click="showMembersModal = false"
            class="rounded-lg border-border bg-card hover:bg-muted text-foreground text-xs font-medium h-8 px-3.5 transition-colors"
          >
            Close
          </Button>
        </div>
      </div>
    </div>
  </div>
</template>
