<script setup lang="ts">
import { Users, ArrowLeft, FolderTree, UsersRound, Grid3x3 } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import DelegationsManager from '~/components/tickets/DelegationsManager.vue'

definePageMeta({
  layout: 'shadcn-dashboard'
})
</script>

<template>
  <div class="space-y-6 pb-12">
    <!-- Page Header & Breadcrumbs -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 border-b border-border pb-5">
      <div>
        <div class="flex items-center gap-2 text-xs font-bold text-foreground mb-1">
          <NuxtLink to="/dashboard" class="hover:underline">Dashboard</NuxtLink>
          <span class="text-muted-foreground/60">/</span>
          <NuxtLink to="/dashboard/tickets" class="hover:underline">Maintenance</NuxtLink>
          <span class="text-muted-foreground/60">/</span>
          <span class="text-muted-foreground">Delegations</span>
        </div>
        <h1 class="text-2xl font-semibold tracking-tight text-foreground flex items-center gap-3">
          <Users class="h-6 w-6 shrink-0 text-muted-foreground" />
          <span>Delegations</span>
        </h1>
        <p class="text-sm text-muted-foreground mt-1">
          Shift attendance, dedication rules and on-call availability.
        </p>
      </div>

      <div class="flex flex-wrap items-center gap-2">
        <NuxtLink to="/dashboard/tickets">
          <Button variant="outline" size="sm" class="border-border bg-card hover:bg-muted text-foreground rounded-lg text-xs">
            <ArrowLeft class="w-3.5 h-3.5 mr-1.5" />
            Back to Tickets
          </Button>
        </NuxtLink>

        <NuxtLink to="/dashboard/machine-groups">
          <Button variant="outline" size="sm" class="border-border bg-card hover:bg-muted text-foreground rounded-lg text-xs">
            <FolderTree class="w-3.5 h-3.5 mr-1.5 text-indigo-600 dark:text-indigo-400" />
            Machine Groups
          </Button>
        </NuxtLink>

        <NuxtLink to="/dashboard/personnel-groups">
          <Button variant="outline" size="sm" class="border-border bg-card hover:bg-muted text-foreground rounded-lg text-xs">
            <UsersRound class="w-3.5 h-3.5 mr-1.5 text-muted-foreground" />
            Personnel Groups
          </Button>
        </NuxtLink>

        <NuxtLink to="/dashboard/dedications">
          <Button variant="outline" size="sm" class="border-border bg-card hover:bg-muted text-foreground rounded-lg text-xs">
            <Grid3x3 class="w-3.5 h-3.5 mr-1.5 text-muted-foreground" />
            Dedications
          </Button>
        </NuxtLink>
      </div>
    </div>

    <!-- Delegations Full View -->
    <DelegationsManager :is-modal="false" />
  </div>
</template>
