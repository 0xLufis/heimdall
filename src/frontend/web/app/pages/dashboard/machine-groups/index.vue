<script setup lang="ts">
import { computed } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { FolderTree, ArrowLeft, LayoutList, Settings2 } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import MachineGroupManager from '~/components/tickets/MachineGroupManager.vue'
import MachineGroupOverview from '~/components/groups/MachineGroupOverview.vue'
import GroupingViewNav from '~/components/groups/GroupingViewNav.vue'

definePageMeta({
  layout: 'shadcn-dashboard'
})

const route = useRoute()
const router = useRouter()
// `?tab=manage` opens the structure editor (the overview is the default).
const tab = computed<'overview' | 'manage'>(() => route.query.tab === 'manage' ? 'manage' : 'overview')

function setTab(next: 'overview' | 'manage') {
  router.replace({ query: { ...route.query, tab: next === 'manage' ? 'manage' : undefined } })
}
</script>

<template>
  <div class="space-y-6 pb-12">
    <!-- Page Header & Breadcrumbs -->
    <div class="flex flex-col lg:flex-row lg:items-end justify-between gap-4 border-b border-border pb-5">
      <div>
        <div class="flex items-center gap-2 text-xs font-bold uppercase tracking-wider text-primary mb-1">
          <NuxtLink to="/dashboard" class="hover:underline">Dashboard</NuxtLink>
          <span class="text-muted-foreground/50">/</span>
          <NuxtLink to="/dashboard/machines" class="hover:underline">Machines</NuxtLink>
          <span class="text-muted-foreground/50">/</span>
          <span class="text-muted-foreground">Machine Groups</span>
        </div>
        <h1 class="text-2xl font-black tracking-tight text-foreground flex items-center gap-3">
          <div class="p-2 rounded-xl bg-primary/10 text-primary border border-primary/20">
            <FolderTree class="h-6 w-6" />
          </div>
          <span>Machine Groups & Envelope Hierarchy</span>
        </h1>
        <p class="text-sm text-muted-foreground mt-1">
          Business units, projects, lines and cells with their live status and the teams dedicated to them.
        </p>
        <GroupingViewNav current="machine-groups" class="mt-3" />
      </div>

      <div class="flex items-center gap-2">
        <div class="inline-flex rounded-lg border border-border p-0.5" role="tablist" aria-label="Machine group views">
          <Button size="sm" role="tab" :aria-selected="tab === 'overview'" :variant="tab === 'overview' ? 'default' : 'ghost'" class="h-7 text-xs" @click="setTab('overview')">
            <LayoutList class="size-3.5 mr-1" />Overview
          </Button>
          <Button size="sm" role="tab" :aria-selected="tab === 'manage'" :variant="tab === 'manage' ? 'default' : 'ghost'" class="h-7 text-xs" data-testid="tab-manage" @click="setTab('manage')">
            <Settings2 class="size-3.5 mr-1" />Manage structure
          </Button>
        </div>
        <NuxtLink to="/dashboard/machines">
          <Button variant="outline" size="sm" class="border-border bg-card hover:bg-accent text-foreground rounded-xl text-xs cursor-pointer">
            <ArrowLeft class="w-3.5 h-3.5 mr-1.5" />
            Back to Machines
          </Button>
        </NuxtLink>
      </div>
    </div>

    <MachineGroupOverview v-if="tab === 'overview'" @manage="setTab('manage')" />
    <!-- Machine Group Manager Full View -->
    <MachineGroupManager v-else :is-modal="false" />
  </div>
</template>
