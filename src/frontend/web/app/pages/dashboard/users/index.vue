<script setup lang="ts">
import { toast } from 'vue-sonner'
import { authClient } from '~/utils/auth-client'
import { Button } from '@/components/ui/button'
import RbacButton from '@/components/common/RbacButton.vue'
import { Card, CardContent } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { SearchableSelect } from '@/components/ui/searchable-select'
import { ChipGroup } from '@/components/ui/chip'
import { RefreshCcwIcon, UserPlusIcon, SearchIcon, ShieldAlertIcon, FingerprintIcon, Users } from 'lucide-vue-next'
import { useRbacPermission } from '~/composables/useRbacPermission'
import { useAuthSession } from '~/composables/useAuthSession'
import { HEIMDALL_ROLES, grantableRoles, roleLabel } from '~/utils/roles'
import { parseUsersQuery } from '~/utils/deepLinkQueries'
import { asFetchError } from '~/utils/fetchError'
import { useInitialLoad } from '~/composables/useInitialLoad'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import InviteUserDialog from '~/components/organizations/InviteUserDialog.vue'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'

definePageMeta({
  layout: 'shadcn-dashboard'
})

const loading = ref(false)
const error = ref('')
const users = ref<any[]>([])
// The directory table is a skeleton in the server render and until the first load settles.
const { showSkeleton, track: trackInitialLoad } = useInitialLoad()
const route = useRoute()
const router = useRouter()
// `?q=` deep link (global search `user:` submit); typing keeps the URL in step so it can be shared.
const searchQuery = ref(parseUsersQuery(route.query).text)
watch(() => route.query.q, () => {
  const text = parseUsersQuery(route.query).text
  if (text !== searchQuery.value) searchQuery.value = text
})
watch(searchQuery, (text) => {
  const current = parseUsersQuery(route.query).text
  if (text === current) return
  const { q: _q, query: _query, search: _search, ...rest } = route.query
  router.replace({ query: text ? { ...rest, q: text } : rest }).catch(() => {})
})
const inviting = ref(false)
const roleFilter = ref('all')
const statusFilter = ref('all')

const { isSystemAdmin } = useRbacPermission()
const { userRole } = useAuthSession()

// The roles the backend knows (app/utils/roles.ts), for the filter. The previous hand-written list
// offered `team_lead` and `generic`, which no backend policy accepts, and lacked six real roles.
const availableRoles = [...HEIMDALL_ROLES]
// The role picker offers only what the rank rule lets this user grant (the server enforces it).
const assignableRoles = computed(() => grantableRoles(userRole.value))

const filteredUsers = computed(() => {
  let result = users.value

  if (searchQuery.value) {
    const q = searchQuery.value.toLowerCase()
    result = result.filter(u =>
      u.email.toLowerCase().includes(q) ||
      u.name.toLowerCase().includes(q) ||
      (u.username && u.username.toLowerCase().includes(q))
    )
  }

  if (roleFilter.value && roleFilter.value !== 'all') {
    result = result.filter(u => u.role === roleFilter.value)
  }

  if (statusFilter.value && statusFilter.value !== 'all') {
    result = result.filter(u => statusFilter.value === 'banned' ? u.banned : !u.banned)
  }

  return result
})

async function fetchUsers() {
  loading.value = true
  error.value = ''
  try {
    const res = await $fetch<{ success: boolean; users: any[] }>('/api/users')
    users.value = res?.users || []
  } catch {
    error.value = 'Failed to load user directory.'
  } finally {
    loading.value = false
  }
}

/**
 * A role change is confirmed first: the row's picker used to save on pick, so a slip of the mouse promoted someone.
 * The picker is bound to the stored role, so cancelling leaves it showing the old one.
 */
const pendingRoleChange = ref<{ userId: string, userName: string, fromRole: string, toRole: string } | null>(null)
const roleChangeOpen = ref(false)
const roleChangeBusy = ref(false)

function handleRoleChange(userId: string, newRole: string) {
  const user = users.value.find(u => u.id === userId)
  const fromRole = user?.role || 'user'
  if (!user || fromRole === newRole) return
  pendingRoleChange.value = { userId, userName: user.name || user.email, fromRole, toRole: newRole }
  roleChangeOpen.value = true
}

async function confirmRoleChange() {
  const change = pendingRoleChange.value
  if (!change) return
  roleChangeBusy.value = true
  try {
    const { error: roleError } = await authClient.admin.setRole({
      userId: change.userId,
      role: change.toRole
    })
    if (roleError) {
      toast.error(roleError.message || 'Failed to update role')
    } else {
      toast.success(`${change.userName} is now ${roleLabel(change.toRole)}.`)
      roleChangeOpen.value = false
      await fetchUsers()
    }
  } catch (caught) {
    const e = asFetchError(caught)
    toast.error(e?.message || 'Failed to update role')
  } finally {
    roleChangeBusy.value = false
  }
}

async function handleBanUser(userId: string) {
  const reason = 'Administrative suspension via User Management Console'
  try {
    const { error: banError } = await authClient.admin.banUser({
      userId,
      banReason: reason
    })
    if (banError) {
      toast.error(banError.message || 'Failed to ban user')
    } else {
      toast.success('User account has been suspended')
      await fetchUsers()
    }
  } catch (caught) {
    const e = asFetchError(caught)
    toast.error(e?.message || 'Failed to ban user')
  }
}

async function handleUnbanUser(userId: string) {
  try {
    const { error: unbanError } = await authClient.admin.unbanUser({
      userId
    })
    if (unbanError) {
      toast.error(unbanError.message || 'Failed to unban user')
    } else {
      toast.success('User suspension lifted successfully')
      await fetchUsers()
    }
  } catch (caught) {
    const e = asFetchError(caught)
    toast.error(e?.message || 'Failed to unban user')
  }
}

onMounted(() => {
  void trackInitialLoad(fetchUsers())
})
</script>

<template>
  <div class="space-y-6">
    <!-- Header with Actions -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 pb-2 border-b border-border">
      <div class="flex items-center gap-3">
        <Users class="size-6 shrink-0 text-muted-foreground" />
        <div>
          <h1 class="text-2xl font-bold tracking-tight text-foreground">Users</h1>
          <p class="text-sm text-muted-foreground mt-0.5">Accounts, roles and access.</p>
        </div>
      </div>
      <div class="flex items-center gap-2.5">
        <Button variant="outline" size="sm" @click="fetchUsers" class="gap-1.5 border-border bg-card hover:bg-muted text-foreground rounded-lg h-8 text-xs font-medium transition-colors">
          <RefreshCcwIcon class="size-3.5" :class="{ 'animate-spin': loading }" />
          <span>Refresh</span>
        </Button>
        <NuxtLink v-if="isSystemAdmin" to="/admin/studio" target="_blank">
          <Button variant="outline" size="sm" class="gap-1.5 border-border bg-card hover:bg-muted text-indigo-600 dark:text-indigo-400 hover:text-indigo-500 rounded-lg h-8 text-xs font-medium transition-colors">
            <FingerprintIcon class="size-3.5" />
            <span>Identity Studio</span>
          </Button>
        </NuxtLink>
        <RbacButton capability="canManageUsers" size="sm" class="bg-primary hover:bg-primary/90 text-primary-foreground gap-1.5 rounded-lg h-8 px-3.5 text-xs font-medium transition-colors" data-testid="users-invite" @click="inviting = true">
          <UserPlusIcon class="size-3.5" />
          <span>Invite User</span>
        </RbacButton>
      </div>
    </div>

    <!-- Filters & Search -->
    <Card class="border-border bg-card rounded-lg overflow-hidden">
      <CardContent class="p-4 flex flex-col md:flex-row gap-3 items-center">
        <div class="relative flex-grow w-full md:w-auto group">
          <SearchIcon class="absolute left-3 top-1/2 -translate-y-1/2 size-4 text-muted-foreground group-focus-within:text-indigo-600 dark:group-focus-within:text-indigo-400 transition-colors z-10" />
          <Input
            v-model="searchQuery"
            placeholder="Search by name, email, or identifier..."
            aria-label="Search users"
            class="w-full pl-9 pr-3 h-8 bg-background border-border rounded-lg text-xs text-foreground placeholder:text-muted-foreground"
          />
        </div>
        <div class="flex flex-wrap items-center gap-2 w-full md:w-auto">
          <SearchableSelect
            v-model="roleFilter"
            :options="[{ id: 'all', label: 'All Roles' }, ...availableRoles.map(role => ({ id: role, label: roleLabel(role) }))]"
            size="sm"
            class="w-full md:w-44"
            aria-label="Role"
          />
          <ChipGroup
            v-model="statusFilter"
            :options="[{ value: 'all', label: 'All' }, { value: 'active', label: 'Active' }, { value: 'banned', label: 'Banned' }]"
            nowrap
            aria-label="Status"
          />
        </div>
      </CardContent>
    </Card>

    <!-- Error State -->
    <div v-if="error" class="bg-rose-500/10 border border-rose-500/50 p-4 rounded-lg flex items-start gap-3">
      <ShieldAlertIcon class="h-5 w-5 text-rose-500 mt-0.5" />
      <div>
        <p class="text-xs font-semibold text-rose-500 leading-none">Authorization Error</p>
        <p class="text-xs text-rose-200 mt-1 font-medium opacity-80">{{ error }}</p>
      </div>
    </div>

    <!-- User Table Component -->
    <SkeletonTable v-if="showSkeleton" :columns="5" :toolbar="false" />
    <DashboardUserTable
      v-else
      :users="filteredUsers"
      :roles="assignableRoles"
      :loading="loading"
      @update-role="handleRoleChange"
      @ban-user="handleBanUser"
      @unban-user="handleUnbanUser"
    />

    <!-- Accounts are created by invitation: a one-time link for one address, into one organisation. -->
    <InviteUserDialog v-model:open="inviting" />

    <ConfirmActionDialog
      v-model:open="roleChangeOpen"
      confirm-variant="default"
      :busy="roleChangeBusy"
      :title="pendingRoleChange ? `Change the role of ${pendingRoleChange.userName}?` : 'Change role?'"
      :description="pendingRoleChange ? `From ${roleLabel(pendingRoleChange.fromRole)} to ${roleLabel(pendingRoleChange.toRole)}.` : ''"
      confirm-label="Change role"
      @confirm="confirmRoleChange"
    />
  </div>
</template>
