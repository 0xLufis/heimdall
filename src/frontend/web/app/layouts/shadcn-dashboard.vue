<script setup lang="ts">
import { useAuthSession } from '~/composables/useAuthSession'
import LauncherDialog from '~/components/launcher/LauncherDialog.vue'
import SkeletonPage from '~/components/skeletons/SkeletonPage.vue'
import { useRouteSkeleton } from '~/composables/useRouteSkeleton'

// Called for its mount hook: the layout re-hydrates the session (useAuthSession onMounted) on every dashboard page.
useAuthSession()

// While a navigation to another dashboard page loads, its skeleton stands in for the old page.
const routeSkeleton = useRouteSkeleton()
</script>

<template>
  <SidebarProvider>
    <LayoutAppSidebar />
    <SidebarInset class="min-w-0">
      <LayoutHeader />
      <!-- Offline / reconnecting / reconnected (one place for every dashboard page) -->
      <LayoutConnectivityBanner />
      <!-- min-w-0: a wide table scrolls inside its own container instead of widening the page. -->
      <div class="flex flex-col flex-1 min-w-0">
        <div class="@container/main p-4 lg:p-6 grow min-w-0">
          <SkeletonPage v-if="routeSkeleton.active.value" :key="routeSkeleton.targetPath.value ?? undefined" :variant="routeSkeleton.variant.value" />
          <div v-show="!routeSkeleton.active.value" class="contents">
            <slot />
          </div>
        </div>
      </div>
      <LauncherDialog />
    </SidebarInset>
  </SidebarProvider>
</template>

<style scoped>
</style>
