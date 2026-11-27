<script setup lang="ts">
import { ref, defineAsyncComponent } from 'vue'
import { useAuthSession } from '~/composables/useAuthSession'
import RoleBadge from '~/components/dashboard/RoleBadge.vue'
import { Badge } from '@/components/ui/badge'
import { Tabs, TabsList, TabsTrigger, TabsContent } from '@/components/ui/tabs'
import {
  UserIcon,
  ShieldIcon,
  KeyIcon,
  PaletteIcon,
  UserCheckIcon
} from 'lucide-vue-next'
import SettingsProfileTab from '~/components/settings/SettingsProfileTab.vue'
import SettingsRolesTab from '~/components/settings/SettingsRolesTab.vue'
import SettingsSecurityTab from '~/components/settings/SettingsSecurityTab.vue'
import SettingsAppearanceTab from '~/components/settings/SettingsAppearanceTab.vue'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

definePageMeta({
  layout: 'shadcn-dashboard'
})

const { userRole, activeOrg, isPersonaSimulationAllowed } = useAuthSession()
// Persona simulation is a dev / debug feature: dev builds only (`__HEIMDALL_DEV__`); a production build drops the tab.
const SettingsPersonasTab = __HEIMDALL_DEV__
  ? defineAsyncComponent(() => import('~/components/debug/SettingsPersonasTab.vue'))
  : null
const activeTab = ref('profile')
</script>

<template>
  <div class="space-y-6 max-w-6xl mx-auto pb-12">
    <!-- Header -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 pb-2 border-b border-border">
      <div class="flex items-center gap-3">
        <UserIcon class="size-6 shrink-0 text-muted-foreground" />
        <div>
          <h1 class="text-2xl font-bold tracking-tight text-foreground">
            {{ t('settings.page.title') }}
          </h1>
          <p class="text-sm text-muted-foreground mt-0.5">
            {{ t('settings.page.subtitle') }}
          </p>
        </div>
      </div>

      <div class="flex items-center gap-2">
        <RoleBadge :role="userRole" />
        <Badge variant="outline" class="font-mono text-xs bg-muted border-border text-foreground">
          {{ t('settings.page.org', { name: activeOrg?.name || t('settings.page.noOrg') }) }}
        </Badge>
      </div>
    </div>

    <!-- Modular Tabs Container -->
    <Tabs v-model="activeTab" class="w-full space-y-6">
      <TabsList class="grid grid-cols-2 md:grid-cols-5 gap-2 bg-muted/60 p-1 rounded-lg border border-border h-auto">
        <TabsTrigger value="profile" class="flex items-center gap-2 text-xs font-medium py-2 rounded-lg data-[state=active]:bg-indigo-600 data-[state=active]:text-white transition-colors cursor-pointer">
          <UserIcon class="h-4 w-4" />
          <span>{{ t('settings.page.tabs.profile') }}</span>
        </TabsTrigger>
        <TabsTrigger value="roles" class="flex items-center gap-2 text-xs font-medium py-2 rounded-lg data-[state=active]:bg-indigo-600 data-[state=active]:text-white transition-colors cursor-pointer">
          <ShieldIcon class="h-4 w-4" />
          <span>{{ t('settings.page.tabs.roles') }}</span>
        </TabsTrigger>
        <TabsTrigger value="security" class="flex items-center gap-2 text-xs font-medium py-2 rounded-lg data-[state=active]:bg-indigo-600 data-[state=active]:text-white transition-colors cursor-pointer">
          <KeyIcon class="h-4 w-4" />
          <span>{{ t('settings.page.tabs.security') }}</span>
        </TabsTrigger>
        <TabsTrigger value="appearance" class="flex items-center gap-2 text-xs font-medium py-2 rounded-lg data-[state=active]:bg-indigo-600 data-[state=active]:text-white transition-colors cursor-pointer">
          <PaletteIcon class="h-4 w-4" />
          <span>{{ t('settings.page.tabs.appearance') }}</span>
        </TabsTrigger>
        <TabsTrigger v-if="SettingsPersonasTab && isPersonaSimulationAllowed" value="personas" class="flex items-center gap-2 text-xs font-medium py-2 rounded-lg data-[state=active]:bg-indigo-600 data-[state=active]:text-white transition-colors cursor-pointer">
          <UserCheckIcon class="h-4 w-4" />
          <span>{{ t('settings.page.tabs.personas') }}</span>
        </TabsTrigger>
      </TabsList>

      <TabsContent value="profile" class="space-y-6">
        <SettingsProfileTab />
      </TabsContent>

      <TabsContent value="roles" class="space-y-6">
        <SettingsRolesTab />
      </TabsContent>

      <TabsContent value="security" class="space-y-6">
        <SettingsSecurityTab />
      </TabsContent>

      <TabsContent value="appearance" class="space-y-6">
        <SettingsAppearanceTab />
      </TabsContent>

      <TabsContent v-if="SettingsPersonasTab && isPersonaSimulationAllowed" value="personas" class="space-y-6">
        <SettingsPersonasTab />
      </TabsContent>
    </Tabs>
  </div>
</template>
