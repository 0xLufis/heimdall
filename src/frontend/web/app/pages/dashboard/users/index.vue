<script setup lang="ts">
import { toast } from 'vue-sonner'
import { authClient } from "~/utils/auth-client"
import { Button } from '@/components/ui/button'
import RbacButton from '@/components/common/RbacButton.vue'
import { Card, CardContent } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/components/ui/select'
import { RefreshCcwIcon, UserPlusIcon, SearchIcon, ShieldAlertIcon, FingerprintIcon, Users } from 'lucide-vue-next'
import { useRbacPermission } from '~/composables/useRbacPermission'
import { useAuthSession } from '~/composables/useAuthSession'
import { HEIMDALL_ROLES, grantableRoles } from '~/utils/roles'
import { parseUsersQuery } from '~/utils/deepLinkQueries'
import { asFetchError } from '~/utils/fetchError'
import { useInitialLoad } from '~/composables/useInitialLoad'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'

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

async function handleRoleChange(userId: string, newRole: string) {
  try {
    const { error: roleError } = await authClient.admin.setRole({
      userId,
      role: newRole
    })
    if (roleError) {
      toast.error(roleError.message || 'Failed to update role')
    } else {
      toast.success(`Role updated to ${newRole}`)
      await fetchUsers() 
    }
  } catch (caught) {
    const e = asFetchError(caught)
    toast.error(e?.message || 'Failed to update role')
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
        <div class="p-2.5 rounded-xl bg-indigo-500/10 border border-indigo-500/20 text-indigo-600 dark:text-indigo-400">
          <Users class="size-6" />
        </div>
        <div>
          <h1 class="text-2xl font-bold tracking-tight text-foreground">User Directory & Access Governance</h1>
          <p class="text-sm text-muted-foreground mt-0.5">System access control, RBAC policy assignments, and directory audit</p>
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
        <RbacButton capability="canManageUsers" size="sm" class="bg-primary hover:bg-primary/90 text-primary-foreground gap-1.5 rounded-lg h-8 px-3.5 text-xs font-medium shadow-sm transition-colors">
          <UserPlusIcon class="size-3.5" />
          <span>Invite User</span>
        </RbacButton>
      </div>
    </div>

    <!-- Filters & Search -->
    <Card class="border-border bg-card rounded-xl shadow-sm overflow-hidden">
       <CardContent class="p-4 flex flex-col md:flex-row gap-3 items-center">
          <div class="relative flex-grow w-full md:w-auto group">
              <SearchIcon class="absolute left-3 top-1/2 -translate-y-1/2 size-4 text-muted-foreground group-focus-within:text-indigo-600 dark:group-focus-within:text-indigo-400 transition-colors z-10" />
              <Input 
                v-model="searchQuery" 
                placeholder="Search by name, email, or identifier..." 
                class="w-full pl-9 pr-3 h-8 bg-background border-border rounded-lg text-xs text-foreground placeholder:text-muted-foreground" 
              />
          </div>
          <div class="flex items-center gap-2 w-full md:w-auto">
              <Select v-model="roleFilter">
                <SelectTrigger class="w-full md:w-40 h-8 bg-background border-border rounded-lg font-medium text-xs text-foreground">
                  <SelectValue placeholder="All Roles" />
                </SelectTrigger>
                <SelectContent class="bg-popover border-border text-popover-foreground">
                  <SelectItem value="all" class="text-xs">All Roles</SelectItem>
                  <SelectItem v-for="role in availableRoles" :key="role" :value="role" class="text-xs">
                    {{ role }}
                  </SelectItem>
                </SelectContent>
              </Select>

              <Select v-model="statusFilter">
                <SelectTrigger class="w-full md:w-40 h-8 bg-background border-border rounded-lg font-medium text-xs text-foreground">
                  <SelectValue placeholder="All Statuses" />
                </SelectTrigger>
                <SelectContent class="bg-popover border-border text-popover-foreground">
                  <SelectItem value="all" class="text-xs">All Statuses</SelectItem>
                  <SelectItem value="active" class="text-xs">Active</SelectItem>
                  <SelectItem value="banned" class="text-xs">Banned</SelectItem>
                </SelectContent>
              </Select>
          </div>
       </CardContent>
    </Card>

    <!-- Error State -->
    <div v-if="error" class="bg-rose-500/10 border border-rose-500/50 p-4 rounded-xl flex items-start gap-3 shadow-lg">
      <ShieldAlertIcon class="h-5 w-5 text-rose-500 mt-0.5" />
      <div>
        <p class="text-[10px] font-black text-rose-500 uppercase tracking-widest leading-none">Authorization Error</p>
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
  </div>
</template>
