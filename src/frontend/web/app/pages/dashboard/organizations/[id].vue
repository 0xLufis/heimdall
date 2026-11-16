<script setup lang="ts">
/**
 * One organisation on its own page: /dashboard/organizations/<id | slug>.
 * Shows what the organisation is (name, slug, directory OU, VLAN) and its member roster with the
 * role of each member; owners and administrators change roles, add or invite members, rename and
 * delete it here.
 *
 * Data: `/api/organizations` (the organisations the caller may see, with `canManage` / `canDelete`)
 * and `/api/organizations/<id>/members`.
 */
import { computed, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { Building2, Pencil, RefreshCw, Trash2, UserPlus } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { SegmentedControl } from '~/components/ui/segmented-control'
import PageHeader from '~/components/common/PageHeader.vue'
import PageSection from '~/components/common/PageSection.vue'
import PageState from '~/components/common/PageState.vue'
import DetailLayout from '~/components/common/DetailLayout.vue'
import PropertyList, { type PropertyItem } from '~/components/common/PropertyList.vue'
import TimeZoneSelect from '~/components/common/TimeZoneSelect.vue'
import { DEFAULT_TIME_ZONE, timeZoneLabel } from '~/utils/timeZones'
import DataTable, { type DataTableColumn } from '~/components/common/DataTable.vue'
import EntityLink from '~/components/common/EntityLink.vue'
import RbacButton from '~/components/common/RbacButton.vue'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import SkeletonPage from '~/components/skeletons/SkeletonPage.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { formatDate } from '~/utils/dateFormat'
import { asFetchError } from '~/utils/fetchError'
import type { TableSort } from '~/utils/dataTable'

definePageMeta({ layout: 'shadcn-dashboard' })

interface Organisation {
  id: string
  name: string
  slug?: string
  createdAt?: string
  memberCount?: number
  ouPath?: string
  vlanId?: number | string
  vlanName?: string
  /** IANA time zone of the plant; `UTC` until one is chosen. */
  timeZone?: string
  canManage?: boolean
  canDelete?: boolean
}
interface Member { id: string; role: string; createdAt?: string; user: { id: string; name: string; email: string; username?: string | null } }
type Role = 'member' | 'admin' | 'owner'

const ROLE_OPTIONS = [{ value: 'member', label: 'Member' }, { value: 'admin', label: 'Admin' }, { value: 'owner', label: 'Owner' }]

const route = useRoute()
const router = useRouter()
const orgRef = computed(() => {
  const raw = route.params?.id
  return String(Array.isArray(raw) ? raw[0] : raw ?? '')
})

const orgs = ref<Organisation[]>([])
const loadError = ref<{ kind: 'forbidden' | 'error'; message: string } | null>(null)
const org = computed(() => orgs.value.find(o => o.id === orgRef.value) ?? orgs.value.find(o => o.slug === orgRef.value) ?? null)
const { showSkeleton, track } = useInitialLoad(() => !!org.value)

usePageBreadcrumb(() => org.value?.name ?? '', { title: () => (org.value ? `${org.value.name} · Organizations` : 'Organizations') })

const errorText = (e: unknown, fallback: string) => {
  const err = asFetchError(e)
  return err?.data?.statusMessage || err?.statusMessage || err?.data?.message || err?.message || fallback
}

async function loadOrgs() {
  try {
    const res = await $fetch<{ organizations: Organisation[] }>('/api/organizations')
    orgs.value = res?.organizations || []
    loadError.value = null
  } catch (caught) {
    const status = asFetchError(caught)?.statusCode
    loadError.value = status === 401 || status === 403 ? { kind: 'forbidden', message: '' } : { kind: 'error', message: errorText(caught, '') }
  }
}

// ── Members ─────────────────────────────────────────────────────────────────
const members = ref<Member[]>([])
const membersLoaded = ref(false)
const membersError = ref('')
const sort = ref<TableSort | null>({ key: 'name', dir: 'asc' })
const ROLE_RANK: Record<string, number> = { owner: 0, admin: 1, member: 2 }

async function loadMembers() {
  const id = org.value?.id
  if (!id) return
  try {
    const res = await $fetch<{ members: Member[] }>(`/api/organizations/${encodeURIComponent(id)}/members`)
    if (org.value?.id === id) members.value = res?.members || []
    membersError.value = ''
  } catch (caught) {
    members.value = []
    membersError.value = asFetchError(caught)?.statusCode === 403
      ? 'Only members of this organisation can see its roster.'
      : errorText(caught, 'The roster could not be loaded.')
  } finally {
    membersLoaded.value = true
  }
}

const columns = computed<DataTableColumn<Member>[]>(() => [
  { key: 'name', label: 'Member', sortable: true, sortValue: m => m.user.name },
  { key: 'email', label: 'E-mail', sortable: true, sortValue: m => m.user.email, class: 'min-w-64' },
  { key: 'role', label: 'Role', sortable: true, sortValue: m => ROLE_RANK[m.role] ?? 9 },
  { key: 'createdAt', label: 'Member since', sortable: true, sortValue: m => (m.createdAt ? Date.parse(m.createdAt) : null), hideBelow: 'md' },
  ...(org.value?.canManage ? [{ key: 'actions', label: '', align: 'right' as const }] : [])
])

async function changeRole(member: Member, role: Role) {
  if (!org.value || role === member.role) return
  try {
    await $fetch(`/api/organizations/${org.value.id}/members/${member.id}`, { method: 'PATCH', body: { role } })
    toast.success(`${member.user.name} is now ${role}`)
    member.role = role
  } catch (e) {
    toast.error(errorText(e, 'Role change failed'))
    // Re-read so the control shows the role that is really stored.
    await loadMembers()
  }
}

const removing = ref<Member | null>(null)
async function removeMember() {
  const member = removing.value
  if (!org.value || !member) return
  try {
    await $fetch(`/api/organizations/${org.value.id}/members/${member.id}`, { method: 'DELETE' })
    toast.success(`Removed ${member.user.name}`)
    members.value = members.value.filter(m => m.id !== member.id)
    void loadOrgs()
  } catch (e) {
    toast.error(errorText(e, 'Remove failed'))
  } finally {
    removing.value = null
  }
}

const inviteEmail = ref('')
const inviteRole = ref<Role>('member')
const inviting = ref(false)
async function invite() {
  if (!org.value || !inviteEmail.value) return
  inviting.value = true
  try {
    // A Heimdall user is added directly; an unknown address gets an invitation.
    try {
      await $fetch(`/api/organizations/${org.value.id}/members`, { method: 'POST', body: { email: inviteEmail.value, role: inviteRole.value } })
      toast.success(`${inviteEmail.value} added to ${org.value.name}`)
    } catch (caught) {
      const e = asFetchError(caught)
      if (e?.statusCode !== 404 && e?.response?.status !== 404) throw caught
      await $fetch(`/api/organizations/${org.value.id}/invitations`, { method: 'POST', body: { email: inviteEmail.value, role: inviteRole.value } })
      toast.success(`Invitation sent to ${inviteEmail.value}`)
    }
    inviteEmail.value = ''
    await Promise.all([loadMembers(), loadOrgs()])
  } catch (e) {
    toast.error(errorText(e, 'Invite failed'))
  } finally {
    inviting.value = false
  }
}

// ── Rename / delete ─────────────────────────────────────────────────────────
// Name and time zone are edited together; only what changed is sent (PATCH { name?, timeZone? }).
const renaming = ref(false)
const newName = ref('')
const newTimeZone = ref(DEFAULT_TIME_ZONE)
const saving = ref(false)
function startRename() {
  newName.value = org.value?.name ?? ''
  newTimeZone.value = org.value?.timeZone || DEFAULT_TIME_ZONE
  renaming.value = true
}
async function saveName() {
  if (!org.value || !newName.value.trim()) return
  const body: { name?: string; timeZone?: string } = {}
  if (newName.value.trim() !== org.value.name) body.name = newName.value.trim()
  if (newTimeZone.value !== (org.value.timeZone || DEFAULT_TIME_ZONE)) body.timeZone = newTimeZone.value
  if (!body.name && !body.timeZone) { renaming.value = false; return }
  saving.value = true
  try {
    await $fetch(`/api/organizations/${org.value.id}`, { method: 'PATCH', body })
    toast.success('Organization updated')
    renaming.value = false
    await loadOrgs()
  } catch (e) {
    toast.error(errorText(e, 'Update failed'))
  } finally {
    saving.value = false
  }
}

const confirmDelete = ref(false)
async function deleteOrg() {
  if (!org.value) return
  try {
    await $fetch(`/api/organizations/${org.value.id}`, { method: 'DELETE' })
    toast.success(`Organization "${org.value.name}" deleted`)
    router.push('/dashboard/organizations')
  } catch (e) {
    toast.error(errorText(e, 'Delete failed'))
  } finally {
    confirmDelete.value = false
  }
}

const facts = computed<PropertyItem[]>(() => {
  const o = org.value
  if (!o) return []
  return [
    { key: 'slug', label: 'Slug', value: o.slug, mono: true },
    { key: 'members', label: 'Members', value: membersLoaded.value && !membersError.value ? members.value.length : o.memberCount },
    { key: 'timeZone', label: 'Time zone', value: timeZoneLabel(o.timeZone), hint: 'Day counts and schedules without their own zone use it.' },
    { key: 'created', label: 'Created', value: o.createdAt ? formatDate(o.createdAt) : '' },
    { key: 'ou', label: 'Directory OU', value: o.ouPath, mono: true },
    { key: 'vlan', label: 'VLAN', value: o.vlanId != null && o.vlanId !== '' ? `${o.vlanId}${o.vlanName ? ` · ${o.vlanName}` : ''}` : '' },
    { key: 'id', label: 'Record id', value: o.id, mono: true }
  ]
})

const refreshing = ref(false)
async function refresh() {
  refreshing.value = true
  try { await loadOrgs(); await loadMembers() } finally { refreshing.value = false }
}

watch(() => org.value?.id, (id, previous) => {
  if (!id || id === previous) return
  members.value = []
  membersLoaded.value = false
  void loadMembers()
})

onMounted(() => { void track(loadOrgs()) })
</script>

<template>
  <div class="pb-12" data-testid="organization-page">
    <SkeletonPage v-if="showSkeleton" variant="detail" label="Loading the organisation…" />
    <PageState v-else-if="loadError && !org" :kind="loadError.kind" entity="organisation" :message="loadError.message" back-to="/dashboard/organizations" back-label="All organizations" @retry="refresh" />
    <PageState v-else-if="!org" kind="not-found" entity="organisation" :reference="orgRef" back-to="/dashboard/organizations" back-label="All organizations" />

    <div v-else class="space-y-6">
      <PageHeader :title="org.name" :icon="Building2" back-to="/dashboard/organizations" back-label="Organizations" test-id="organization-title">
        <template #meta>
          <span class="font-mono text-[13px]">{{ org.slug }}</span>
          <span>{{ org.memberCount ?? members.length }} {{ (org.memberCount ?? members.length) === 1 ? 'member' : 'members' }}</span>
        </template>
        <template #actions>
          <RbacButton
            :has-permission="!!org.canManage"
            tooltip="Requires the OrganizationManagement right and membership of this organization (Heimdall administrators: any)."
            variant="outline" size="sm" class="h-8 gap-1.5"
            data-testid="organization-rename"
            @click="startRename"
          ><Pencil class="size-3.5" />Edit</RbacButton>
          <RbacButton
            :has-permission="!!org.canDelete"
            tooltip="Only an owner of this organization (or a Heimdall administrator) can delete it."
            variant="outline" size="sm" class="h-8 gap-1.5 text-rose-700 dark:text-rose-300"
            data-testid="organization-delete"
            @click="confirmDelete = true"
          ><Trash2 class="size-3.5" />Delete</RbacButton>
          <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" aria-label="Refresh" @click="refresh">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" /><span class="max-sm:hidden">Refresh</span>
          </Button>
        </template>
      </PageHeader>

      <form v-if="renaming" class="flex flex-wrap items-end gap-2 rounded-lg border border-border bg-card p-4" data-testid="organization-rename-form" @submit.prevent="saveName">
        <div class="space-y-1.5 flex-1 min-w-56">
          <label for="org-name" class="text-xs text-muted-foreground">Organization name</label>
          <Input id="org-name" v-model="newName" required class="h-9 text-sm bg-background" />
        </div>
        <div class="space-y-1.5 flex-1 min-w-64">
          <label for="org-time-zone" class="text-xs text-muted-foreground">Time zone</label>
          <TimeZoneSelect id="org-time-zone" v-model="newTimeZone" />
        </div>
        <Button type="submit" size="sm" class="h-9" :disabled="saving || !newName.trim()">{{ saving ? 'Saving…' : 'Save' }}</Button>
        <Button type="button" size="sm" variant="ghost" class="h-9" @click="renaming = false">Cancel</Button>
      </form>

      <DetailLayout>
        <PageSection title="Members" :count="membersLoaded && !membersError ? members.length : null" flush>
          <p v-if="!membersLoaded" class="px-4 py-6 text-sm text-muted-foreground" role="status">Loading the roster…</p>
          <p v-else-if="membersError" class="px-4 py-6 text-sm text-muted-foreground" data-testid="organization-members-error">{{ membersError }}</p>
          <DataTable
            v-else
            v-model:sort="sort"
            :columns="columns"
            :rows="members"
            caption="Members of this organisation"
            empty="This organisation has no members yet."
            data-testid="organization-members"
          >
            <template #head-actions><span class="sr-only">Actions</span></template>
            <template #cell-name="{ row }">
              <span v-ctx:user="row.user"><EntityLink kind="user" :id="row.user.id" :label="row.user.name" plain class="font-medium" /></span>
            </template>
            <template #cell-email="{ row }"><span class="text-muted-foreground [overflow-wrap:anywhere]">{{ row.user.email }}</span></template>
            <template #cell-role="{ row }">
              <SegmentedControl
                v-if="org.canManage"
                :model-value="row.role"
                :options="ROLE_OPTIONS"
                size="sm"
                :aria-label="`Role of ${row.user.name}`"
                @update:model-value="changeRole(row, $event as Role)"
              />
              <span v-else class="capitalize">{{ row.role }}</span>
            </template>
            <template #cell-createdAt="{ row }"><span class="text-muted-foreground tabular-nums">{{ formatDate(row.createdAt) }}</span></template>
            <template #cell-actions="{ row }">
              <button
                type="button"
                class="p-1.5 rounded-md text-muted-foreground hover:text-rose-700 dark:hover:text-rose-300 hover:bg-muted cursor-pointer focus-visible:outline-2 focus-visible:outline-ring"
                :aria-label="`Remove ${row.user.name}`"
                title="Remove from the organisation"
                @click="removing = row"
              ><Trash2 class="size-4" /></button>
            </template>
          </DataTable>
          <template v-if="org.canManage" #footer>
            <form class="flex flex-wrap items-end gap-2" data-testid="organization-invite" @submit.prevent="invite">
              <div class="space-y-1.5 flex-1 min-w-56">
                <label for="invite-email" class="text-xs text-muted-foreground">Add or invite by e-mail</label>
                <Input id="invite-email" v-model="inviteEmail" type="email" placeholder="colleague@plant.org" class="h-9 text-sm bg-background" />
              </div>
              <SegmentedControl v-model="inviteRole" :options="ROLE_OPTIONS" aria-label="Role of the new member" />
              <Button type="submit" size="sm" class="h-9 gap-1.5" :disabled="inviting || !inviteEmail"><UserPlus class="size-3.5" />{{ inviting ? 'Adding…' : 'Add' }}</Button>
            </form>
          </template>
        </PageSection>

        <template #rail>
          <PageSection title="Organisation" plain :level="3">
            <PropertyList :items="facts" hide-empty dense data-testid="organization-facts" />
          </PageSection>
          <PageSection title="Access" plain :level="3">
            <p class="text-sm text-muted-foreground">
              Members see this organisation's stations, tickets and inventory. Owners and admins manage the roster; only an owner deletes the organisation.
            </p>
            <NuxtLink to="/dashboard/security-groups" class="mt-2 inline-block text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">Directory group mappings</NuxtLink>
          </PageSection>
        </template>
      </DetailLayout>

      <ConfirmActionDialog
        :open="!!removing"
        title="Remove member"
        :description="removing ? `${removing.user.name} loses access to ${org.name}.` : ''"
        confirm-label="Remove"
        @update:open="!$event && (removing = null)"
        @confirm="removeMember"
      />
      <ConfirmActionDialog
        :open="confirmDelete"
        title="Delete organisation"
        :description="`${org.name} and its memberships are removed. This cannot be undone.`"
        confirm-label="Delete"
        @update:open="confirmDelete = $event"
        @confirm="deleteOrg"
      />
    </div>
  </div>
</template>
