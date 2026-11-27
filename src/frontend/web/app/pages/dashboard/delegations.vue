<script setup lang="ts">
import { Users, ArrowLeft, FolderTree, UsersRound, Grid3x3 } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import DelegationsManager from '~/components/tickets/DelegationsManager.vue'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

definePageMeta({
  layout: 'shadcn-dashboard'
})
</script>

<template>
  <div class="space-y-6 pb-12">
    <!-- Page Header & Breadcrumbs -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 border-b border-border pb-5">
      <div>
        <h1 class="text-2xl font-semibold tracking-tight text-foreground flex items-center gap-3">
          <Users class="h-6 w-6 shrink-0 text-muted-foreground" />
          <span>{{ t('people.delegations.title') }}</span>
        </h1>
        <p class="text-sm text-muted-foreground mt-1">
          {{ t('people.delegations.subtitle') }}
        </p>
      </div>

      <div class="flex flex-wrap items-center gap-2">
        <NuxtLink to="/dashboard/tickets">
          <Button variant="outline" size="sm" class="border-border bg-card hover:bg-muted text-foreground rounded-lg text-xs">
            <ArrowLeft class="w-3.5 h-3.5 mr-1.5" />
            {{ t('people.delegations.backToTickets') }}
          </Button>
        </NuxtLink>

        <NuxtLink to="/dashboard/machine-groups">
          <Button variant="outline" size="sm" class="border-border bg-card hover:bg-muted text-foreground rounded-lg text-xs">
            <FolderTree class="w-3.5 h-3.5 mr-1.5 text-indigo-600 dark:text-indigo-400" />
            {{ t('people.delegations.machineGroups') }}
          </Button>
        </NuxtLink>

        <NuxtLink to="/dashboard/personnel-groups">
          <Button variant="outline" size="sm" class="border-border bg-card hover:bg-muted text-foreground rounded-lg text-xs">
            <UsersRound class="w-3.5 h-3.5 mr-1.5 text-muted-foreground" />
            {{ t('people.delegations.personnelGroups') }}
          </Button>
        </NuxtLink>

        <NuxtLink to="/dashboard/dedications">
          <Button variant="outline" size="sm" class="border-border bg-card hover:bg-muted text-foreground rounded-lg text-xs">
            <Grid3x3 class="w-3.5 h-3.5 mr-1.5 text-muted-foreground" />
            {{ t('people.delegations.dedications') }}
          </Button>
        </NuxtLink>
      </div>
    </div>

    <!-- Delegations Full View -->
    <DelegationsManager :is-modal="false" />
  </div>
</template>
