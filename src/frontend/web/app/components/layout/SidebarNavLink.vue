<script setup lang="ts">
import { computed, onMounted } from 'vue'
import { useLuaApprovalCount } from '~/composables/useLuaAccess'
import type { SidebarMenuButtonVariants } from '~/components/ui/sidebar'
import type { NavLink } from '~/types/nav'
import { useSidebar } from '~/components/ui/sidebar'
import { useRbacPermission } from '~/composables/useRbacPermission'
import RbacTooltip from '~/components/common/RbacTooltip.vue'
import { Lock } from 'lucide-vue-next'
import { useRoute } from 'vue-router'
import { navItemTitle, navMenu, navMenuBottom } from '~/constants/menus'
import { useAppI18n } from '~/composables/useAppI18n'
import { activeNavLink, collectNavLinks } from '~/composables/useSidebarSections'

const props = withDefaults(defineProps<{
  item: NavLink
  size?: SidebarMenuButtonVariants['size']
}>(), {
  size: 'default'
})

const { setOpenMobile } = useSidebar()
const { t } = useAppI18n()
const title = computed(() => navItemTitle(props.item, t))
const { checkCapability } = useRbacPermission()

const isPermitted = computed(() => {
  if (!props.item.requiredCapability) return true
  return checkCapability(props.item.requiredCapability)
})

// Detail routes (/dashboard/machines/<id>) keep their list's entry highlighted.
const route = useRoute()
const NAV_LINKS = collectNavLinks(navMenu, navMenuBottom)
const isActive = computed(() => !!props.item.link && activeNavLink(NAV_LINKS, route?.path) === props.item.link)

// A live count after the title (Lua access requests awaiting the viewer). Loaded once per app, in the
// browser, by the entry that shows it; the hub's LuaAccessRequestChanged refreshes it.
const approvals = props.item.countKey === 'luaApprovals' ? useLuaApprovalCount() : null
const count = computed(() => approvals?.count.value ?? 0)
onMounted(() => { if (isPermitted.value) approvals?.ensureLoaded() })

const isHidden = computed(() => {
  return props.item.hideWhenUnauthorized && !isPermitted.value
})
</script>

<template>
  <SidebarMenu v-if="!isHidden">
    <SidebarMenuItem>
      <!-- When unauthorized and not hidden: render disabled with lock badge & tooltip -->
      <RbacTooltip
        v-if="!isPermitted"
        :disabled="true"
        :tooltip="item.requiredTooltip || t('nav.frame.lockedSection')"
        side="right"
      >
        <div
          class="flex w-full items-center gap-2 overflow-hidden rounded-md p-2 text-left text-sm text-muted-foreground opacity-60 cursor-not-allowed select-none transition-colors"
        >
          <Icon :name="item.icon || ''" class="size-4 shrink-0 text-muted-foreground" />
          <span class="truncate">{{ title }}</span>
          <Lock class="ml-auto size-3.5 text-amber-600 dark:text-amber-400 shrink-0" />
        </div>
      </RbacTooltip>

      <!-- When permitted: render standard interactive link -->
      <SidebarMenuButton v-else as-child :tooltip="title" :size="size" :data-active="isActive">
        <NuxtLink
          :to="item.link"
          :aria-current="isActive ? 'page' : undefined"
          :external="item.external || Boolean(item.link?.startsWith('/admin/studio'))"
          :target="item.target || (item.link && item.link.startsWith('/admin/studio') ? '_blank' : undefined)"
          @click="setOpenMobile(false)"
        >
          <Icon :name="item.icon || ''" />
          <span>{{ title }}</span>
          <span
            v-if="count"
            class="ml-auto rounded-md bg-amber-500/15 px-1.5 py-0.5 text-xs leading-none tabular-nums text-amber-900 dark:text-amber-200 no-underline group-hover:no-underline"
            :title="`${count} access ${count === 1 ? 'request awaits' : 'requests await'} your approval`"
            data-testid="nav-count"
          >{{ count }}<span class="sr-only"> awaiting your approval</span></span>
          <span v-if="item.new" class="rounded-md bg-emerald-500/20 text-emerald-400 border border-emerald-500/30 px-1.5 py-0.5 text-xs leading-none no-underline group-hover:no-underline">
            {{ t('nav.frame.new') }}
          </span>
        </NuxtLink>
      </SidebarMenuButton>
    </SidebarMenuItem>
  </SidebarMenu>
</template>

<style scoped>

</style>
