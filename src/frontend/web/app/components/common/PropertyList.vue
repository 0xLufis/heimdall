<script setup lang="ts">
/**
 * Properties of a record as a definition list (`<dl>`): label left, value right; values wrap, long
 * identifiers break instead of overflowing. Use it for facts instead of a grid of small cards.
 *
 * Props
 *  - items    `{ key?, label, value?, mono?, to?, hint?, hidden? }[]`
 *             value: text / number; empty values render as "—" (or are skipped with `hideEmpty`)
 *             mono:  monospace (addresses, serials, ids);  to: route the value links to
 *             hint:  small secondary text after the value
 *  - layout   'rows' (default: label column + value column), 'stacked' (label above value),
 *             'grid' (stacked items in 2-4 columns: use for a wide facts band)
 *  - hideEmpty skip items without a value instead of showing "—"
 *  - dense    tighter rows (facts rail)
 * Slot `value-<key>` (scope: `{ item }`) replaces the value of the item with that key.
 */
import { computed } from 'vue'
import type { RouteLocationRaw } from 'vue-router'

export interface PropertyItem {
  key?: string
  label: string
  value?: string | number | null
  mono?: boolean
  to?: RouteLocationRaw | null
  hint?: string | null
  hidden?: boolean
}

const props = withDefaults(defineProps<{
  items: readonly PropertyItem[]
  layout?: 'rows' | 'stacked' | 'grid'
  hideEmpty?: boolean
  dense?: boolean
}>(), { layout: 'rows', hideEmpty: false, dense: false })

const slots = defineSlots<Record<string, (props: { item: PropertyItem }) => unknown>>()

const isEmpty = (item: PropertyItem) => item.value === undefined || item.value === null || item.value === ''
const shown = computed(() => props.items.filter(item =>
  !item.hidden && !(props.hideEmpty && isEmpty(item) && !(item.key && slots[`value-${item.key}`]))
))
</script>

<template>
  <dl
    :class="layout === 'grid'
      ? 'grid grid-cols-2 sm:grid-cols-3 lg:grid-cols-4 gap-x-6 gap-y-4'
      : layout === 'stacked' ? 'space-y-3' : 'divide-y divide-border'"
    data-property-list
  >
    <div
      v-for="item in shown"
      :key="item.key || item.label"
      :class="layout === 'rows'
        ? ['grid grid-cols-[minmax(6rem,38%)_minmax(0,1fr)] gap-x-3 items-baseline', dense ? 'py-1.5' : 'py-2']
        : 'min-w-0'"
    >
      <dt class="text-xs text-muted-foreground" :class="layout === 'rows' ? '' : 'mb-0.5'">{{ item.label }}</dt>
      <dd class="text-sm text-foreground min-w-0 break-words" :class="item.mono ? 'font-mono text-[13px]' : ''">
        <slot :name="`value-${item.key}`" :item="item">
          <NuxtLink v-if="item.to && !isEmpty(item)" :to="item.to" class="text-foreground underline decoration-muted-foreground/40 underline-offset-2 hover:decoration-foreground rounded-sm focus-visible:outline-2 focus-visible:outline-ring">{{ item.value }}</NuxtLink>
          <span v-else-if="!isEmpty(item)">{{ item.value }}</span>
          <span v-else class="text-muted-foreground">—</span>
          <span v-if="item.hint" class="ml-1.5 text-xs text-muted-foreground font-sans">{{ item.hint }}</span>
        </slot>
      </dd>
    </div>
  </dl>
</template>
