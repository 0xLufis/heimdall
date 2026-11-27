<script setup lang="ts">
import { computed } from 'vue'
import { useAuthSession } from '~/composables/useAuthSession'
import { roleDescription as describeRole } from '~/utils/roles'
import { localizedRoleLabel } from '~/utils/roleDisplay'
import RoleBadge from '~/components/dashboard/RoleBadge.vue'
import { Card, CardContent, CardHeader, CardTitle, CardDescription } from '@/components/ui/card'
import { Badge } from '@/components/ui/badge'
import {
  ShieldIcon,
  CpuIcon,
  LayersIcon,
  UsersIcon,
  BuildingIcon,
  TerminalIcon
} from 'lucide-vue-next'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const {
  userRole,
  canManageUsers,
  canManageActiveDirectory,
  canManageFunctionalSettings,
  canExecuteRemote,
  canAdministerSystem,
  canAccessEveryOrganization
} = useAuthSession()

// One description per backend role (app/utils/roles.ts). The previous switch knew ten of the
// nineteen roles and described everyone else - a plant director included - as an operator.
const roleDescription = computed(() => describeRole(userRole.value))
</script>

<template>
  <div class="space-y-6">
    <Card class="border-border/80">
      <CardHeader>
        <div class="flex items-center justify-between">
          <div>
            <CardTitle class="text-lg">{{ t('settings.roles.title') }}</CardTitle>
            <CardDescription>
              {{ t('settings.roles.description') }}
            </CardDescription>
          </div>
          <RoleBadge :role="userRole" class="scale-110" />
        </div>
      </CardHeader>
      <CardContent class="space-y-6">
        <div class="p-4 rounded-lg bg-muted/30 border border-border/50">
          <div class="text-xs font-medium text-muted-foreground mb-1">{{ t('settings.roles.activeAssignment') }}</div>
          <div class="text-sm font-bold text-foreground">{{ localizedRoleLabel(userRole) }}</div>
          <p class="text-xs text-muted-foreground mt-1">{{ roleDescription }}</p>
        </div>

        <div>
          <div class="text-xs font-medium text-muted-foreground mb-3">
            {{ t('settings.roles.capabilities') }}
          </div>
          <div class="grid grid-cols-1 md:grid-cols-2 gap-3">
            <div class="flex items-center justify-between p-3 rounded-lg border border-border/50 bg-background/50">
              <div class="flex items-center gap-2.5">
                <UsersIcon class="h-4 w-4 text-primary" />
                <div>
                  <div class="text-xs font-semibold">{{ t('settings.roles.users') }}</div>
                  <div class="text-2xs text-muted-foreground">{{ t('settings.roles.usersHint') }}</div>
                </div>
              </div>
              <Badge :variant="canManageUsers ? 'default' : 'outline'" class="text-2xs">
                {{ canManageUsers ? t('settings.roles.enabled') : t('settings.roles.restricted') }}
              </Badge>
            </div>

            <div class="flex items-center justify-between p-3 rounded-lg border border-border/50 bg-background/50">
              <div class="flex items-center gap-2.5">
                <ShieldIcon class="h-4 w-4 text-cyan-400" />
                <div>
                  <div class="text-xs font-semibold">{{ t('settings.roles.directory') }}</div>
                  <div class="text-2xs text-muted-foreground">{{ t('settings.roles.directoryHint') }}</div>
                </div>
              </div>
              <Badge :variant="canManageActiveDirectory ? 'default' : 'outline'" class="text-2xs">
                {{ canManageActiveDirectory ? t('settings.roles.enabled') : t('settings.roles.restricted') }}
              </Badge>
            </div>

            <div class="flex items-center justify-between p-3 rounded-lg border border-border/50 bg-background/50">
              <div class="flex items-center gap-2.5">
                <CpuIcon class="h-4 w-4 text-amber-400" />
                <div>
                  <div class="text-xs font-semibold">{{ t('settings.roles.functional') }}</div>
                  <div class="text-2xs text-muted-foreground">{{ t('settings.roles.functionalHint') }}</div>
                </div>
              </div>
              <Badge :variant="canManageFunctionalSettings ? 'default' : 'outline'" class="text-2xs">
                {{ canManageFunctionalSettings ? t('settings.roles.enabled') : t('settings.roles.restricted') }}
              </Badge>
            </div>

            <div class="flex items-center justify-between p-3 rounded-lg border border-border/50 bg-background/50">
              <div class="flex items-center gap-2.5">
                <TerminalIcon class="h-4 w-4 text-emerald-400" />
                <div>
                  <div class="text-xs font-semibold">{{ t('settings.roles.remote') }}</div>
                  <div class="text-2xs text-muted-foreground">{{ t('settings.roles.remoteHint') }}</div>
                </div>
              </div>
              <Badge :variant="canExecuteRemote ? 'default' : 'outline'" class="text-2xs">
                {{ canExecuteRemote ? t('settings.roles.enabled') : t('settings.roles.restricted') }}
              </Badge>
            </div>

            <div class="flex items-center justify-between p-3 rounded-lg border border-border/50 bg-background/50">
              <div class="flex items-center gap-2.5">
                <BuildingIcon class="h-4 w-4 text-muted-foreground" />
                <div>
                  <div class="text-xs font-semibold">{{ t('settings.roles.system') }}</div>
                  <div class="text-2xs text-muted-foreground">{{ t('settings.roles.systemHint') }}</div>
                </div>
              </div>
              <Badge :variant="canAdministerSystem ? 'default' : 'outline'" class="text-2xs">
                {{ canAdministerSystem ? t('settings.roles.enabled') : t('settings.roles.restricted') }}
              </Badge>
            </div>

            <div class="flex items-center justify-between p-3 rounded-lg border border-border/50 bg-background/50" data-testid="capability-plant-wide">
              <div class="flex items-center gap-2.5">
                <BuildingIcon class="h-4 w-4 text-muted-foreground" />
                <div>
                  <div class="text-xs font-semibold">{{ t('settings.roles.plantWide') }}</div>
                  <div class="text-2xs text-muted-foreground">{{ t('settings.roles.plantWideHint') }}</div>
                </div>
              </div>
              <Badge :variant="canAccessEveryOrganization ? 'default' : 'outline'" class="text-2xs">
                {{ canAccessEveryOrganization ? t('settings.roles.everyOrganisation') : t('settings.roles.ownOrganisation') }}
              </Badge>
            </div>

            <div class="flex items-center justify-between p-3 rounded-lg border border-border/50 bg-background/50">
              <div class="flex items-center gap-2.5">
                <LayersIcon class="h-4 w-4 text-blue-400" />
                <div>
                  <div class="text-xs font-semibold">{{ t('settings.roles.lineManagement') }}</div>
                  <div class="text-2xs text-muted-foreground">{{ t('settings.roles.lineManagementHint') }}</div>
                </div>
              </div>
              <Badge :variant="userRole === 'manager' ? 'default' : 'outline'" class="text-2xs">
                {{ userRole === 'manager' ? t('settings.roles.lineManager') : t('settings.roles.notAssigned') }}
              </Badge>
            </div>
          </div>
        </div>
      </CardContent>
    </Card>
  </div>
</template>
