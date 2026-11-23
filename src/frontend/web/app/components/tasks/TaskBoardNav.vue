<script setup lang="ts">
/** Switch between the task board and its organisational overview (two pages, one place in the menu). */
import { BarChart3, SquareKanban } from 'lucide-vue-next'

defineProps<{ current: 'board' | 'overview' }>()
const LINKS = [
  { id: 'board', label: 'Board', to: '/dashboard/tasks', icon: SquareKanban },
  { id: 'overview', label: 'Overview', to: '/dashboard/tasks/overview', icon: BarChart3 }
] as const
</script>

<template>
  <nav aria-label="Task board views" class="inline-flex items-center rounded-md border border-border bg-muted/40 p-0.5" data-testid="task-board-nav">
    <NuxtLink
      v-for="link in LINKS"
      :key="link.id"
      :to="link.to"
      :aria-current="current === link.id ? 'page' : undefined"
      class="inline-flex h-7 items-center gap-1.5 rounded px-2.5 text-xs font-medium transition-colors"
      :class="current === link.id ? 'bg-background text-foreground shadow-sm' : 'text-muted-foreground hover:text-foreground'"
      :data-testid="`task-board-nav-${link.id}`"
    ><component :is="link.icon" class="size-3.5" aria-hidden="true" />{{ link.label }}</NuxtLink>
  </nav>
</template>
