<script setup lang="ts">
import { useAuthSession } from '~/composables/useAuthSession'
import LauncherDialog from '~/components/launcher/LauncherDialog.vue'

// Called for its mount hook: the layout re-hydrates the session (useAuthSession onMounted) on every dashboard page.
useAuthSession()
</script>

<template>
  <SidebarProvider>
    <LayoutAppSidebar />
    <SidebarInset>
      <LayoutHeader />
      <div class="flex flex-col flex-1">
        <div class="@container/main p-4 lg:p-6 grow">
          <slot />
        </div>
      </div>
      <LauncherDialog />
    </SidebarInset>
  </SidebarProvider>
</template>

<style scoped>
</style>
