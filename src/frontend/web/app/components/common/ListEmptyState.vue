<script setup lang="ts">
/**
 * An empty list that says why and what to do next (UI review r10, first run): "no match" wording only when a filter
 * is set (with the page's clear action), "you are not a member of an organisation yet" for a user without one, and
 * otherwise the next step with the page's action (default slot). Wording: `emptyListCopy` (utils/firstRun.ts).
 */
import { computed, type Component } from 'vue'
import EmptyState from '~/components/common/EmptyState.vue'
import { useAuthSession } from '~/composables/useAuthSession'
import { hasPlantWideAccess } from '~/utils/roles'
import { emptyListCopy } from '~/utils/firstRun'

const props = withDefaults(defineProps<{
  /** Plural noun of the rows ("stations"). */
  noun: string
  hasFilters?: boolean
  /** What an organisation with no rows does next. */
  nextStep: string
  icon?: Component
  compact?: boolean
}>(), { hasFilters: false, icon: undefined, compact: false })

const { activeOrg, userRole } = useAuthSession()
const copy = computed(() => emptyListCopy({
  noun: props.noun,
  hasFilters: props.hasFilters,
  hasOrganization: !!activeOrg.value || hasPlantWideAccess(userRole.value),
  nextStep: props.nextStep
}))
</script>

<template>
  <EmptyState
    :title="copy.title"
    :description="copy.description"
    :icon="icon"
    :compact="compact"
    :data-empty-reason="copy.reason"
    data-testid="list-empty-state"
  >
    <slot v-if="copy.reason === 'filtered'" name="filtered" />
    <slot v-else-if="copy.reason === 'empty'" />
  </EmptyState>
</template>
