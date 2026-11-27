<script setup lang="ts">
import { computed } from 'vue'
import { breadcrumbLabels, buildBreadcrumbTrail } from '~/composables/usePageBreadcrumb'
import { navTitles } from '~/constants/menus'
import { useAppI18n } from '~/composables/useAppI18n'

const route = useRoute()

// The one breadcrumb of a page: built from the path, with the names detail pages register for
// their id segment (`usePageBreadcrumb`) and the sidebar's name for every page it lists (bottom entries included).
// Names follow the language switch: the sidebar's names and the trail's own words come from the `nav` messages.
const { t } = useAppI18n()
const labels = breadcrumbLabels()
const links = computed(() => buildBreadcrumbTrail(route.path, labels.value, navTitles(t), {
  home: t('nav.crumbs.home'),
  details: t('nav.crumbs.details'),
  segments: { new: t('nav.crumbs.new'), monitor: t('nav.crumbs.monitor') }
}))

// Document title of every dashboard page: its last breadcrumb level. A detail page sets its own
// (entity name and section, `usePageBreadcrumb`), which wins because it is registered later.
useHead({ title: computed(() => `${links.value.at(-1)?.title ?? t('nav.items.dashboard')} · Heimdall`) })
import LanguageSwitcher from '~/components/common/LanguageSwitcher.vue'
import { Search } from 'lucide-vue-next'
import { useLauncher } from '~/composables/useLauncher'

// On a phone the sidebar (and with it the launcher's search field) is off-canvas: the header
// carries a search button there, so the launcher can be opened without a keyboard.
const { open: openLauncher } = useLauncher()
</script>

<template>
  <header class="sticky top-0 md:peer-data-[variant=inset]:top-2 z-10 h-(--header-height) flex items-center gap-4 border-b bg-background px-4 md:px-6 md:rounded-tl-lg md:rounded-tr-lg">
    <div class="w-full min-w-0 flex items-center gap-4 h-4">
      <SidebarTrigger />
      <Separator orientation="vertical" />
      <BaseBreadcrumbCustom :links="links" />
    </div>
    <div class="ml-auto flex items-center gap-2">
      <slot />
      <button
        type="button"
        class="md:hidden inline-flex size-8 items-center justify-center rounded-md text-muted-foreground hover:bg-muted hover:text-foreground focus-visible:outline-2 focus-visible:outline-ring"
        aria-haspopup="dialog"
        :aria-label="t('nav.frame.openLauncher')"
        data-testid="launcher-trigger-compact"
        @click="openLauncher()"
      ><Search class="size-4" aria-hidden="true" /></button>
      <LanguageSwitcher />
    </div>
  </header>
</template>

<style scoped>

</style>
