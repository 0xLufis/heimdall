<script setup lang="ts">
/**
 * A titled block of a page: heading row (title, count, actions) and its content inside one border.
 * Sections do not nest; inside a section use rows, a definition list or a table, not another box.
 *
 * Props
 *  - title        heading text (h2 by default)
 *  - description  one line under the heading
 *  - count        number shown after the title (e.g. rows in the table below)
 *  - flush        content touches the border (tables, row lists); default pads it
 *  - plain        no border / background: just a heading above the content (use in a facts rail)
 *  - level        heading level 2 or 3
 * Slots: default, actions (right of the heading), footer (below the content, separated by a rule).
 */
withDefaults(defineProps<{
  title?: string
  description?: string
  count?: number | string | null
  flush?: boolean
  plain?: boolean
  level?: 2 | 3
}>(), { title: '', description: '', count: null, flush: false, plain: false, level: 2 })
</script>

<template>
  <section :class="plain ? '' : 'rounded-lg border border-border bg-card'" data-page-section>
    <div
      v-if="title || $slots.actions"
      class="flex flex-wrap items-center justify-between gap-x-3 gap-y-2"
      :class="plain ? 'mb-2' : 'px-4 py-3 border-b border-border'"
    >
      <div class="min-w-0">
        <component :is="`h${level}`" class="text-sm font-semibold text-foreground flex items-center gap-2">
          <span>{{ title }}</span>
          <span v-if="count !== null && count !== undefined && count !== ''" class="text-xs font-normal tabular-nums text-muted-foreground">{{ count }}</span>
        </component>
        <p v-if="description" class="text-xs text-muted-foreground mt-0.5">{{ description }}</p>
      </div>
      <div v-if="$slots.actions" class="flex flex-wrap items-center gap-2">
        <slot name="actions" />
      </div>
    </div>
    <div :class="flush || plain ? '' : 'p-4'">
      <slot />
    </div>
    <div v-if="$slots.footer" class="border-t border-border" :class="plain ? 'pt-2 mt-2' : 'px-4 py-2.5'">
      <slot name="footer" />
    </div>
  </section>
</template>
