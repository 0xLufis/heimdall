<script setup lang="ts">
import { computed, resolveComponent } from 'vue'
import type { NavGroup, NavLink, NavSectionTitle } from '~/types/nav'
import { navMenu, navMenuBottom } from '~/constants/menus'
import { useAppSettings } from '~/composables/useAppSettings'
import { useAuthSession } from '~/composables/useAuthSession'
import { useRbacPermission } from '~/composables/useRbacPermission'

import { useFeatureFlags } from '~/composables/useFeatureFlags'
import { useSidebarSections } from '~/composables/useSidebarSections'
import LauncherTrigger from '~/components/launcher/LauncherTrigger.vue'
import { Collapsible, CollapsibleContent, CollapsibleTrigger } from '~/components/ui/collapsible'
import { SidebarGroup, SidebarGroupLabel, useSidebar } from '~/components/ui/sidebar'
import { useRoute } from 'vue-router'
import DynamicUiExtensions from '~/components/lua/DynamicUiExtensions.vue'

/**
 * Resolves the appropriate component for a given navigation item.
 * @param {NavLink | NavGroup | NavSectionTitle} item - The navigation item to resolve.
 * @returns {any} The resolved component.
 */
function resolveNavItemComponent(item: NavLink | NavGroup | NavSectionTitle): any {
  if ('children' in item)
    return resolveComponent('LayoutSidebarNavGroup')

  return resolveComponent('LayoutSidebarNavLink')
}

const { user: authUser, userRole } = useAuthSession()
const { checkCapability } = useRbacPermission()
const { isModuleEnabled } = useFeatureFlags()

/**
 * Filter navigation groups to hide empty sections if all items are hidden by RBAC or module gating
 */
const visibleNavMenu = computed(() => {
  return navMenu
    .filter((group) => {
      if (group.requiredModule && !isModuleEnabled(group.requiredModule)) {
        return false
      }
      return true
    })
    .map((group) => {
      const visibleItems = group.items.filter((item: any) => {
        if (item.requiredModule && !isModuleEnabled(item.requiredModule)) {
          return false
        }
        if (item.hideWhenUnauthorized && item.requiredCapability) {
          return checkCapability(item.requiredCapability)
        }
        return true
      })
      return {
        ...group,
        items: visibleItems
      }
    })
    .filter(group => group.items.length > 0)
})

// Collapsible sections. On the desktop icon rail the headings are hidden, so every section stays
// open there: a collapsed one would otherwise drop its icons without a way to reopen it.
const route = useRoute() as ReturnType<typeof useRoute> | undefined
const sidebarContext = useSidebar(null)
const { isSectionOpen, setSectionOpen } = useSidebarSections({
  sections: () => visibleNavMenu.value,
  currentPath: () => route?.path
})
const iconRail = computed(() => Boolean(sidebarContext && sidebarContext.state.value === 'collapsed' && !sidebarContext.isMobile.value))
const sectionOpen = (id: string) => iconRail.value || isSectionOpen(id)

/**
 * Computed property for the user's email.
 */
const userEmail = computed(() => authUser.value?.email ?? '')
/**
 * Computed property for the user's name.
 */
// No invented identity while the session loads (it used to read as the dev administrator).
const userName = computed(() => authUser.value?.name ?? authUser.value?.email ?? '')
/**
 * Computed property for the user's avatar image URL.
 */
const userAvatar = computed(() => (authUser.value as any)?.image || (authUser.value as any)?.avatar || '')
/**
 * Computed property for the user's active role.
 */
const role = computed(() => userRole.value)

/**
 * Static array of teams or organizations to display in the sidebar header.
 */
const teams: {
  name: string
  logo: string
  plan: string
}[] = [
  {
    name: 'Heimdall',
    logo: 'i-lucide-shield',
    plan: 'Monitoring System'
  }
]

/**
 * Computed property representing the current authenticated user's details.
 */
const user = computed(() => ({
  name: userName.value,
  email: userEmail.value,
  avatar: userAvatar.value,
  role: role.value
}))

const { sidebar } = useAppSettings()
</script>

<template>
  <Sidebar :collapsible="sidebar?.collapsible" :side="sidebar?.side" :variant="sidebar?.variant">
    <SidebarHeader>
      <LayoutSidebarNavHeader :teams="teams" />
      <LauncherTrigger />
    </SidebarHeader>
    <SidebarContent>
      <Collapsible
        v-for="nav in visibleNavMenu"
        :key="nav.id"
        :open="sectionOpen(nav.id)"
        class="group/section"
        :data-nav-section="nav.id"
        @update:open="(open: boolean) => setSectionOpen(nav.id, open)"
      >
        <SidebarGroup class="py-1">
          <SidebarGroupLabel v-if="nav.heading" as-child>
            <CollapsibleTrigger
              class="w-full cursor-pointer text-2xs hover:text-sidebar-foreground"
              :disabled="iconRail"
            >
              <span class="truncate">{{ nav.heading }}</span>
              <Icon
                name="i-lucide-chevron-down"
                class="ml-auto size-3.5 transition-transform duration-200 motion-reduce:transition-none group-data-[state=closed]/section:-rotate-90"
              />
            </CollapsibleTrigger>
          </SidebarGroupLabel>
          <CollapsibleContent>
            <component :is="resolveNavItemComponent(item)" v-for="(item, index) in nav.items" :key="index" :item="item" />
          </CollapsibleContent>
        </SidebarGroup>
      </Collapsible>
      <!-- Lua UI extensions registered for the sidebar target (hidden on the icon rail) -->
      <SidebarGroup v-if="!iconRail" class="py-1">
        <DynamicUiExtensions zone="SidebarMenu" />
      </SidebarGroup>
      <SidebarGroup class="mt-auto">
        <component :is="resolveNavItemComponent(item)" v-for="(item, index) in navMenuBottom" :key="index" :item="item" size="sm" />
      </SidebarGroup>
    </SidebarContent>
    <SidebarFooter>
      <LayoutSidebarNavFooter :user="user" />
    </SidebarFooter>
    <SidebarRail />
  </Sidebar>
</template>

<style scoped>

</style>
