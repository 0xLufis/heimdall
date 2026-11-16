<script setup lang="ts" generic="T extends string">
/**
 * Tab strip of a detail page (underlined, sits on the page header's bottom border). Pair it with
 * `useTabQuery` so the active tab is in the URL (`?tab=`).
 *
 * Props
 *  - modelValue  active tab value (v-model)
 *  - tabs        `{ value, label, count?, icon? }[]`; `count` is shown after the label when set
 *  - ariaLabel   accessible name of the tab list
 *  - idPrefix    prefix of the tab ids (`<prefix>-tab-<value>`); panels use `<prefix>-panel-<value>`
 * Keyboard: one tab stop, Left / Right move and select, Home / End jump. Scrolls sideways inside its
 * own container when the tabs do not fit.
 */
import { ref, type Component } from 'vue'

export interface PageTab<V extends string = string> {
  value: V
  label: string
  count?: number | string | null
  icon?: Component
}

const props = withDefaults(defineProps<{
  modelValue: T
  tabs: readonly PageTab<T>[]
  ariaLabel?: string
  idPrefix?: string
}>(), { ariaLabel: 'Sections', idPrefix: 'page' })

const emit = defineEmits<{ 'update:modelValue': [value: T] }>()
const buttons = ref<HTMLButtonElement[]>([])

function move(index: number) {
  const tab = props.tabs[index]
  if (!tab) return
  emit('update:modelValue', tab.value)
  buttons.value[index]?.focus()
}

function onKeydown(event: KeyboardEvent, index: number) {
  const n = props.tabs.length
  let target = -1
  if (event.key === 'ArrowRight') target = (index + 1) % n
  else if (event.key === 'ArrowLeft') target = (index - 1 + n) % n
  else if (event.key === 'Home') target = 0
  else if (event.key === 'End') target = n - 1
  if (target < 0) return
  event.preventDefault()
  move(target)
}
</script>

<template>
  <div class="overflow-x-auto overflow-y-hidden [scrollbar-width:thin]">
    <div role="tablist" :aria-label="ariaLabel" class="flex items-end gap-1 min-w-max">
      <button
        v-for="(tab, index) in tabs"
        :id="`${idPrefix}-tab-${tab.value}`"
        :key="tab.value"
        :ref="(el) => { if (el) buttons[index] = el as HTMLButtonElement }"
        type="button"
        role="tab"
        :aria-selected="tab.value === modelValue"
        :aria-controls="`${idPrefix}-panel-${tab.value}`"
        :tabindex="tab.value === modelValue ? 0 : -1"
        :data-testid="`tab-${tab.value}`"
        class="inline-flex items-center gap-1.5 px-3 h-9 text-sm border-b-2 whitespace-nowrap cursor-pointer transition-colors rounded-t-md focus-visible:outline-2 focus-visible:outline-ring focus-visible:-outline-offset-2"
        :class="tab.value === modelValue
          ? 'border-foreground text-foreground font-medium'
          : 'border-transparent text-muted-foreground hover:text-foreground hover:border-border'"
        @click="emit('update:modelValue', tab.value)"
        @keydown="onKeydown($event, index)"
      >
        <component :is="tab.icon" v-if="tab.icon" class="size-3.5" aria-hidden="true" />
        <span>{{ tab.label }}</span>
        <span
          v-if="tab.count !== undefined && tab.count !== null && tab.count !== ''"
          class="text-xs tabular-nums text-muted-foreground"
        >{{ tab.count }}</span>
      </button>
    </div>
  </div>
</template>
