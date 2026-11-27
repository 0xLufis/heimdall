<script setup lang="ts">
import { computed } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { FolderTree, ArrowLeft, LayoutList, Settings2 } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import MachineGroupManager from '~/components/tickets/MachineGroupManager.vue'
import MachineGroupOverview from '~/components/groups/MachineGroupOverview.vue'
import GroupingViewNav from '~/components/groups/GroupingViewNav.vue'
import { useAppI18n } from '~/composables/useAppI18n'

definePageMeta({
  layout: 'shadcn-dashboard'
})

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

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
        <h1 class="text-2xl font-semibold tracking-tight text-foreground flex items-center gap-3">
          <FolderTree class="h-6 w-6 shrink-0 text-muted-foreground" />
          <span>{{ t('groups.page.title') }}</span>
        </h1>
        <p class="text-sm text-muted-foreground mt-1">
          {{ t('groups.page.subtitle') }}
        </p>
        <GroupingViewNav current="machine-groups" class="mt-3" />
      </div>

      <div class="flex items-center gap-2">
        <div class="inline-flex rounded-lg border border-border p-0.5" role="tablist" :aria-label="t('groups.page.views')">
          <Button size="sm" role="tab" :aria-selected="tab === 'overview'" :variant="tab === 'overview' ? 'default' : 'ghost'" class="h-7 text-xs" @click="setTab('overview')">
            <LayoutList class="size-3.5 mr-1" />{{ t('groups.page.overview') }}
          </Button>
          <Button size="sm" role="tab" :aria-selected="tab === 'manage'" :variant="tab === 'manage' ? 'default' : 'ghost'" class="h-7 text-xs" data-testid="tab-manage" @click="setTab('manage')">
            <Settings2 class="size-3.5 mr-1" />{{ t('groups.page.manage') }}
          </Button>
        </div>
        <NuxtLink to="/dashboard/machines">
          <Button variant="outline" size="sm" class="border-border bg-card hover:bg-accent text-foreground rounded-lg text-xs cursor-pointer">
            <ArrowLeft class="w-3.5 h-3.5 mr-1.5" />
            {{ t('groups.page.backToMachines') }}
          </Button>
        </NuxtLink>
      </div>
    </div>

    <MachineGroupOverview v-if="tab === 'overview'" @manage="setTab('manage')" />
    <!-- Machine Group Manager Full View -->
    <MachineGroupManager v-else :is-modal="false" />
  </div>
</template>
