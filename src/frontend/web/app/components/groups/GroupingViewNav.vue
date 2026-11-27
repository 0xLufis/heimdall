<script setup lang="ts">
import { FolderTree, UsersRound, Grid3x3, CalendarClock } from 'lucide-vue-next'
import { useAppI18n } from '~/composables/useAppI18n'

/** Links between the grouping views (machine groups, personnel groups, dedications) and the shift roster. */
const props = defineProps<{ current: 'machine-groups' | 'personnel-groups' | 'dedications' }>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const links = [
  { key: 'machine-groups', labelKey: 'nav.items.machineGroups', to: '/dashboard/machine-groups', icon: FolderTree },
  { key: 'personnel-groups', labelKey: 'nav.items.personnelGroups', to: '/dashboard/personnel-groups', icon: UsersRound },
  { key: 'dedications', labelKey: 'nav.items.dedications', to: '/dashboard/dedications', icon: Grid3x3 },
  { key: 'delegations', labelKey: 'nav.items.delegations', to: '/dashboard/delegations', icon: CalendarClock }
] as const
</script>

<template>
  <nav :aria-label="t('groups.views.nav')" class="flex flex-wrap items-center gap-1.5">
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
      {{ t(link.labelKey) }}
    </NuxtLink>
  </nav>
</template>
