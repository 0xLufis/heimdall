<script setup lang="ts">
import { useLauncher } from '~/composables/useLauncher'
import { useShortcuts } from '~/composables/useShortcuts'
import { computed } from 'vue'
import { useAppI18n } from '~/composables/useAppI18n'

/**
 * A search field look-alike that opens the global launcher: the sidebar entry (`variant="sidebar"`)
 * and the overview's large field (`variant="hero"`). The keyboard shortcuts themselves are handled
 * by `LauncherDialog.vue`.
 */
const props = withDefaults(defineProps<{
  placeholder?: string
  variant?: 'sidebar' | 'hero'
}>(), {
  placeholder: '',
  variant: 'sidebar'
})

// The frame's texts follow the language switch (`nav.frame`); a caller's own placeholder wins.
const { t } = useAppI18n()
const shownPlaceholder = computed(() => props.placeholder || t('nav.frame.launcherSearch'))

const { metaSymbol } = useShortcuts()
const { open } = useLauncher()
</script>

<template>
  <div :class="variant === 'sidebar' ? 'w-full px-2 py-1' : 'w-full'">
    <button
      type="button"
      class="group flex w-full items-center justify-between border border-border/60 bg-muted/40 text-muted-foreground transition-colors hover:bg-muted/70 hover:text-foreground focus:outline-none focus:ring-2 focus:ring-ring/40 cursor-pointer"
      :class="variant === 'sidebar' ? 'rounded-lg px-3 py-2 text-xs' : 'rounded-lg px-4 py-3 text-sm'"
      aria-haspopup="dialog"
      :aria-label="t('nav.frame.openLauncher')"
      data-testid="launcher-trigger"
      @click="open()"
    >
      <span class="flex items-center gap-2.5 overflow-hidden">
        <Icon name="i-lucide-search" class="size-3.5 shrink-0" aria-hidden="true" />
        <span class="truncate">{{ shownPlaceholder }}</span>
      </span>
      <kbd class="pointer-events-none ml-1.5 inline-flex h-5 shrink-0 select-none items-center gap-0.5 rounded border border-border/80 bg-background/80 px-1.5 font-mono text-2xs font-medium">
        <ClientOnly>
          <span>{{ metaSymbol }}</span>
          <template #fallback><span>Ctrl</span></template>
        </ClientOnly>K
      </kbd>
    </button>
  </div>
</template>
