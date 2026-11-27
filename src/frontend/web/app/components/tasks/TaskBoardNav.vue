<script setup lang="ts">
/**
 * The task board's one view switch: Board | List | Overview (UI review r10: two "Board" toggles side by side, one
 * for the page and one for the layout, read as the same control twice). On the board page Board and List switch the
 * layout in place (`update:view`); elsewhere all three are links.
 */
import { BarChart3, LayoutGrid, List } from 'lucide-vue-next'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

type BoardView = 'board' | 'list'
const props = defineProps<{
  current: BoardView | 'overview'
  /** True on the board page: Board and List are buttons that emit `update:view` instead of links. */
  inPlace?: boolean
}>()
const emit = defineEmits<{ (e: 'update:view', view: BoardView): void }>()

const LINKS = [
  { id: 'board', label: 'tasks.views.board', to: '/dashboard/tasks?view=board', icon: LayoutGrid },
  { id: 'list', label: 'tasks.views.list', to: '/dashboard/tasks?view=list', icon: List },
  { id: 'overview', label: 'tasks.views.overview', to: '/dashboard/tasks/overview', icon: BarChart3 }
] as const

const itemClass = (id: string) => [
  'inline-flex h-7 items-center gap-1.5 rounded px-2.5 text-xs font-medium transition-colors',
  props.current === id ? 'bg-background text-foreground shadow-sm' : 'text-muted-foreground hover:text-foreground'
]
</script>

<template>
  <nav :aria-label="t('tasks.views.nav')" class="inline-flex items-center rounded-md border border-border bg-muted/40 p-0.5" data-testid="task-board-nav">
    <template v-for="link in LINKS" :key="link.id">
      <button
        v-if="inPlace && link.id !== 'overview'"
        type="button"
        :aria-pressed="current === link.id"
        :class="itemClass(link.id)"
        :data-testid="`task-board-nav-${link.id}`"
        @click="emit('update:view', link.id as BoardView)"
      ><component :is="link.icon" class="size-3.5" aria-hidden="true" />{{ t(link.label) }}</button>
      <NuxtLink
        v-else
        :to="link.to"
        :aria-current="current === link.id ? 'page' : undefined"
        :class="itemClass(link.id)"
        :data-testid="`task-board-nav-${link.id}`"
      ><component :is="link.icon" class="size-3.5" aria-hidden="true" />{{ t(link.label) }}</NuxtLink>
    </template>
  </nav>
</template>
