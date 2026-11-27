<script setup lang="ts">
/**
 * The header of a page: title, optional status, a meta line, the primary actions and (on detail
 * pages) the tab strip. One per page; the breadcrumb lives in the layout's top bar, not here.
 *
 *   <PageHeader title="L01-OP100" :icon="Factory" back-to="/dashboard/machines" back-label="Machines">
 *     <template #status><StatusBadge tone="ok" label="Active" /></template>
 *     <template #meta>Fastening station · Line 01</template>
 *     <template #actions><Button size="sm">New ticket</Button></template>
 *     <template #tabs><PageTabs v-model="tab" :tabs="tabs" /></template>
 *   </PageHeader>
 *
 * Props
 *  - title       page / entity name (h1)
 *  - subtitle    one factual line under the title (the `meta` slot replaces it)
 *  - icon        lucide component shown before the title
 *  - backTo      route of the list this page belongs to; renders a "back" link above the title
 *  - backLabel   name of that list (default "Back")
 *  - testId      data-testid of the h1
 * Slots: status (after the title), meta, actions (right side, wraps under the title when narrow), tabs.
 */
import type { Component } from 'vue'
import { ArrowLeft } from 'lucide-vue-next'
import { useAppI18n } from '~/composables/useAppI18n'

withDefaults(defineProps<{
  title: string
  subtitle?: string
  icon?: Component
  backTo?: string
  backLabel?: string
  testId?: string
}>(), { subtitle: '', icon: undefined, backTo: '', backLabel: '', testId: 'page-title' })
// i18n: every user-visible text goes through t()
const { t } = useAppI18n()
</script>

<template>
  <header class="border-b border-border" :class="$slots.tabs ? 'pb-0' : 'pb-4'" data-page-header>
    <NuxtLink
      v-if="backTo"
      :to="backTo"
      class="inline-flex items-center gap-1 text-xs text-muted-foreground hover:text-foreground mb-2 rounded-sm focus-visible:outline-2 focus-visible:outline-ring"
      data-testid="page-back"
    >
      <ArrowLeft class="size-3.5" aria-hidden="true" />
      <span>{{ backLabel || t('common.actions.back') }}</span>
    </NuxtLink>
    <div class="flex flex-col gap-3 lg:flex-row lg:items-start lg:justify-between">
      <div class="min-w-0">
        <div class="flex flex-wrap items-center gap-x-3 gap-y-1.5">
          <div class="flex items-start gap-2.5 min-w-0">
            <component :is="icon" v-if="icon" class="size-5 shrink-0 text-muted-foreground mt-1 sm:mt-1.5" aria-hidden="true" />
            <h1 class="text-xl sm:text-2xl font-semibold tracking-tight text-foreground min-w-0 break-words" :data-testid="testId">{{ title }}</h1>
          </div>
          <slot name="status" />
        </div>
        <div v-if="$slots.meta || subtitle" class="mt-1.5 flex flex-wrap items-center gap-x-3 gap-y-1 text-sm text-muted-foreground">
          <slot name="meta">{{ subtitle }}</slot>
        </div>
      </div>
      <div v-if="$slots.actions" class="flex flex-wrap items-center gap-2 shrink-0">
        <slot name="actions" />
      </div>
    </div>
    <div v-if="$slots.tabs" class="mt-4 -mb-px">
      <slot name="tabs" />
    </div>
  </header>
</template>
