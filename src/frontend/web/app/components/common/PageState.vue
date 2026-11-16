<script setup lang="ts">
/**
 * Whole-page state of a detail route that cannot show its entity: not found, no permission, or a
 * failed load. Always offers the way back to the list.
 *
 * Props
 *  - kind        'not-found' | 'forbidden' | 'error'
 *  - entity      what was looked for, lower case ("station", "controller")
 *  - reference   the id / identifier from the URL (shown for not-found)
 *  - message     error text (kind 'error') or an override of the default sentence
 *  - backTo / backLabel  list route and its name
 * Emits `retry` (kind 'error' shows a "Try again" button).
 */
import { computed } from 'vue'
import { SearchX, ShieldOff, TriangleAlert } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'

const props = withDefaults(defineProps<{
  kind: 'not-found' | 'forbidden' | 'error'
  entity?: string
  reference?: string
  message?: string
  backTo?: string
  backLabel?: string
}>(), { entity: 'record', reference: '', message: '', backTo: '', backLabel: 'Back to the list' })

defineEmits<{ retry: [] }>()

const heading = computed(() => props.kind === 'not-found'
  ? `No ${props.entity} found`
  : props.kind === 'forbidden' ? `You do not have access to this ${props.entity}` : `Could not load the ${props.entity}`)
const text = computed(() => {
  if (props.message) return props.message
  if (props.kind === 'not-found') return props.reference
    ? `Nothing is registered under "${props.reference}". It may have been removed, or it belongs to another organisation.`
    : 'It may have been removed, or it belongs to another organisation.'
  if (props.kind === 'forbidden') return 'Your role does not include this. Ask an administrator if you need it.'
  return 'The server did not answer. Check the connection and try again.'
})
</script>

<template>
  <div class="mx-auto max-w-lg py-16 text-center" :data-page-state="kind" role="status">
    <component :is="kind === 'not-found' ? SearchX : kind === 'forbidden' ? ShieldOff : TriangleAlert" class="size-8 mx-auto mb-3 text-muted-foreground/60" aria-hidden="true" />
    <h1 class="text-lg font-semibold text-foreground">{{ heading }}</h1>
    <p class="text-sm text-muted-foreground mt-2 break-words">{{ text }}</p>
    <div class="mt-5 flex flex-wrap items-center justify-center gap-2">
      <Button v-if="kind === 'error'" size="sm" data-testid="page-state-retry" @click="$emit('retry')">Try again</Button>
      <Button v-if="backTo" as-child size="sm" variant="outline">
        <NuxtLink :to="backTo" data-testid="page-state-back">{{ backLabel }}</NuxtLink>
      </Button>
    </div>
  </div>
</template>
