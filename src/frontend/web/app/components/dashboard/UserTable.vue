<script setup lang="ts">
import { formatDate } from '~/utils/dateFormat'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '~/components/ui/table'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '~/components/ui/select'
import { Button } from '~/components/ui/button'
import { computed, nextTick, ref } from 'vue'
import { Eye, Ban, CheckCircle2, Users, ChevronDown } from 'lucide-vue-next'
import DashboardUserAvatar from './UserAvatar.vue'
import DashboardRoleBadge from './RoleBadge.vue'
import RbacTooltip from '~/components/common/RbacTooltip.vue'
import { useRbacPermission, RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { roleLabel } from '~/utils/roles'

const { canManageUsers } = useRbacPermission()

const props = defineProps<{
  users: any[],
  /** Roles the signed-in user may grant (rank rule); users holding any other role cannot be changed here. */
  roles: string[],
  loading: boolean
}>()

/** False for a user whose current role the signed-in user could not have granted (rank rule). */
function canChangeRoleOf(user: any): boolean {
  return canManageUsers.value && props.roles.includes(user.role || 'user')
}

/** Why a row shows the role as a badge instead of the picker. */
const roleLockedReason = computed(() => canManageUsers.value
  ? 'Your role cannot change the role of a user at or above your own rank.'
  : RBAC_TOOLTIPS.USER_MANAGEMENT)

defineEmits(['update-role', 'ban-user', 'unban-user'])

/**
 * The role picker of one row at a time. A reka Select per row renders its options into a hidden
 * fragment while closed; 112 of them were a 4-5 s long task before the table showed. Each row shows
 * a button styled as the Select's trigger, and clicking it mounts that row's Select already open.
 */
const roleMenuUserId = ref<string | null>(null)
const ROLE_TRIGGER = 'flex h-7 w-full max-w-[220px] gap-1 items-center justify-between rounded-md border border-border bg-background px-3 py-2 text-xs font-medium text-foreground hover:bg-muted transition-colors ring-offset-background focus:outline-none focus:ring-2 focus:ring-ring focus:ring-offset-2 disabled:cursor-not-allowed disabled:opacity-50 [&>span]:line-clamp-1'

function onRoleMenuOpenChange(userId: string, open: boolean) {
  if (open || roleMenuUserId.value !== userId) return
  roleMenuUserId.value = null
  // The Select (and the trigger it returned focus to) is gone: focus the row's button instead.
  void nextTick(() => {
    document.querySelector<HTMLElement>(`[data-role-trigger="${CSS.escape(userId)}"]`)?.focus()
  })
}
</script>

<template>
  <div class="bg-card rounded-lg border border-border overflow-hidden relative font-sans">
    <!-- Loading Overlay -->
    <div v-if="loading" class="absolute inset-0 bg-card/60 backdrop-blur-[1px] z-10 flex items-center justify-center">
      <div class="flex flex-col items-center gap-3">
        <div class="animate-spin rounded-full h-8 w-8 border-b-2 border-indigo-500"></div>
        <span class="text-xs font-medium text-muted-foreground">Loading directory...</span>
      </div>
    </div>

    <!-- Below 640 px each user is a block (identity first, then labelled role, status, metadata and actions), as
         DataTable stacks: the five columns did not fit a phone and the role and actions were out of reach. -->
    <div class="sm:overflow-x-auto">
      <Table class="max-sm:block">
        <TableHeader class="bg-muted/50 border-b border-border max-sm:hidden">
          <TableRow class="border-b border-border hover:bg-transparent">
            <TableHead class="px-4 py-3 text-xs text-muted-foreground uppercase tracking-wide font-semibold">Identity</TableHead>
            <TableHead class="px-4 py-3 text-xs text-muted-foreground uppercase tracking-wide font-semibold">Access Level</TableHead>
            <TableHead class="px-4 py-3 text-xs text-muted-foreground uppercase tracking-wide font-semibold">Account Health</TableHead>
            <TableHead class="px-4 py-3 text-xs text-muted-foreground uppercase tracking-wide font-semibold">Metadata</TableHead>
            <TableHead class="px-4 py-3 text-xs text-muted-foreground uppercase tracking-wide font-semibold text-right">Actions</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody class="divide-y divide-border max-sm:block">
          <TableRow v-for="user in users" :key="user.id" v-ctx:user="user" class="group hover:bg-muted/50 transition-colors border-b border-border max-sm:block max-sm:px-3 max-sm:py-2.5">
            <TableCell class="px-4 py-3 max-sm:block max-sm:px-0 max-sm:py-1">
              <DashboardUserAvatar :name="user.name" :email="user.email" />
            </TableCell>
            <TableCell class="px-4 py-3 max-sm:flex max-sm:items-center max-sm:justify-between max-sm:gap-3 max-sm:px-0 max-sm:py-1">
              <span class="sm:hidden text-2xs font-medium uppercase tracking-wide text-muted-foreground">Access level</span>
              <!-- One role display per row: the picker where the signed-in user may change the role, else the badge
                   with the reason as a tooltip. -->
              <div class="flex items-center gap-2">
                <RbacTooltip v-if="!canChangeRoleOf(user)" :disabled="true" :tooltip="roleLockedReason">
                  <DashboardRoleBadge :role="user.role" />
                </RbacTooltip>
                <template v-else>
                  <Select
                    v-if="roleMenuUserId === user.id"
                    :open="true"
                    :model-value="user.role || 'user'"
                    @update:open="(open: boolean) => onRoleMenuOpenChange(user.id, open)"
                    @update:model-value="(val) => canChangeRoleOf(user) && $emit('update-role', user.id, val)"
                  >
                    <SelectTrigger class="h-7 w-full max-w-[220px] text-xs bg-background border-border font-medium text-foreground hover:bg-muted rounded-md transition-colors">
                      <SelectValue placeholder="Select Role" />
                    </SelectTrigger>
                    <SelectContent class="bg-popover border-border text-popover-foreground">
                      <SelectItem v-for="role in roles" :key="role" :value="role" class="text-xs focus:bg-accent focus:text-accent-foreground">
                        {{ roleLabel(role) }}
                      </SelectItem>
                    </SelectContent>
                  </Select>
                  <button
                    v-else
                    type="button"
                    role="combobox"
                    aria-expanded="false"
                    aria-haspopup="listbox"
                    :aria-label="`Role of ${user.name || user.email}`"
                    :data-role-trigger="user.id"
                    :class="ROLE_TRIGGER"
                    @click="roleMenuUserId = user.id"
                  >
                    <span>{{ roleLabel(user.role) }}</span>
                    <ChevronDown class="h-4 w-4 opacity-50" />
                  </button>
                </template>
              </div>
            </TableCell>
            <TableCell class="px-4 py-3 text-xs font-medium max-sm:flex max-sm:items-center max-sm:justify-between max-sm:gap-3 max-sm:px-0 max-sm:py-1">
              <span class="sm:hidden text-2xs font-medium uppercase tracking-wide text-muted-foreground">Account health</span>
              <div v-if="user.banned" class="text-rose-600 dark:text-rose-400 flex items-center gap-1.5">
                <span class="w-1.5 h-1.5 rounded-full bg-rose-500"></span>
                Suspended
              </div>
              <div v-else class="text-emerald-600 dark:text-emerald-400 flex items-center gap-1.5">
                <span class="w-1.5 h-1.5 rounded-full bg-emerald-400"></span>
                Active
              </div>
            </TableCell>
            <TableCell class="px-4 py-3 max-sm:flex max-sm:items-center max-sm:justify-between max-sm:gap-3 max-sm:px-0 max-sm:py-1">
              <div class="text-2xs text-muted-foreground font-medium max-sm:uppercase max-sm:tracking-wide">Active since</div>
              <div class="text-xs text-foreground font-medium">{{ formatDate(user.createdAt) }}</div>
            </TableCell>
            <TableCell class="px-4 py-3 text-right max-sm:block max-sm:px-0 max-sm:py-1">
              <div class="flex items-center justify-end gap-1">
                <Button
                  variant="ghost"
                  size="icon"
                  @click="navigateTo(`/dashboard/users/${user.id}`)"
                  class="size-8 text-muted-foreground hover:text-foreground hover:bg-muted rounded-lg"
                  title="View User Profile"
                  :aria-label="`View the profile of ${user.name || user.email}`"
                >
                  <Eye class="size-4" />
                </Button>
                <RbacTooltip :disabled="!canManageUsers" :tooltip="RBAC_TOOLTIPS.USER_MANAGEMENT">
                  <Button
                    v-if="!user.banned"
                    variant="ghost"
                    size="icon"
                    :disabled="!canManageUsers"
                    @click="canManageUsers && $emit('ban-user', user.id)"
                    class="size-8 text-muted-foreground hover:text-rose-600 dark:hover:text-rose-400 hover:bg-rose-500/10 rounded-lg disabled:opacity-40 disabled:pointer-events-none"
                    title="Suspend Account"
                    :aria-label="`Suspend the account of ${user.name || user.email}`"
                  >
                    <Ban class="size-4" />
                  </Button>
                  <Button
                    v-else
                    variant="ghost"
                    size="icon"
                    :disabled="!canManageUsers"
                    @click="canManageUsers && $emit('unban-user', user.id)"
                    class="size-8 text-muted-foreground hover:text-emerald-600 dark:hover:text-emerald-400 hover:bg-emerald-500/10 rounded-lg disabled:opacity-40 disabled:pointer-events-none"
                    title="Restore Access"
                    :aria-label="`Restore access for ${user.name || user.email}`"
                  >
                    <CheckCircle2 class="size-4" />
                  </Button>
                </RbacTooltip>
              </div>
            </TableCell>
          </TableRow>
        </TableBody>
      </Table>
    </div>

    <!-- Empty State -->
    <div v-if="!loading && users.length === 0" class="flex flex-col items-center justify-center py-20 px-4">
      <Users class="size-6 shrink-0 text-muted-foreground" />
      <p class="text-xs font-medium text-muted-foreground">No matching user records found.</p>
    </div>
  </div>
</template>
