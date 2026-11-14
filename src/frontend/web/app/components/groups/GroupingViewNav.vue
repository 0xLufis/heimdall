<script setup lang="ts">
import { FolderTree, UsersRound, Grid3x3, CalendarClock } from 'lucide-vue-next'

/** Links between the grouping views (machine groups, personnel groups, dedications) and the shift roster. */
const props = defineProps<{ current: 'machine-groups' | 'personnel-groups' | 'dedications' }>()

const links = [
  { key: 'machine-groups', label: 'Machine Groups', to: '/dashboard/machine-groups', icon: FolderTree },
  { key: 'personnel-groups', label: 'Personnel Groups', to: '/dashboard/personnel-groups', icon: UsersRound },
  { key: 'dedications', label: 'Dedications', to: '/dashboard/dedications', icon: Grid3x3 },
  { key: 'delegations', label: 'Delegations & Roster', to: '/dashboard/delegations', icon: CalendarClock }
] as const
</script>

<template>
  <nav aria-label="Grouping views" class="flex flex-wrap items-center gap-1.5">
    <NuxtLink
      v-for="link in links"
      :key="link.key"
      :to="link.to"
      :aria-current="link.key === props.current ? 'page' : undefined"
      :class="link.key === props.current
        ? 'bg-primary/10 text-primary border-primary/30'
        : 'bg-card text-muted-foreground border-border hover:text-foreground hover:bg-muted'"
      class="inline-flex items-center gap-1.5 rounded-lg border px-2.5 py-1.5 text-xs font-semibold transition-colors"
    >
      <component :is="link.icon" class="size-3.5" />
      {{ link.label }}
    </NuxtLink>
  </nav>
</template>
