<script setup lang="ts">
/**
 * Whole-page state of a detail route that cannot show its entity: not found, no permission, or a
 * failed load. Always offers the way back to the list.
 *
 * Props
 *  - kind        'not-found' | 'forbidden' | 'error'
 *  - entity      what was looked for, lower case, in the current language (`t('…')`: "station" / "állomás",
 *                singular nominative, so the Hungarian sentences need no suffix)
 *  - reference   the id / identifier from the URL (shown for not-found)
 *  - message     error text (kind 'error') or an override of the default sentence
 *  - backTo / backLabel  list route and its name
 * Wording in `common.pageState.*` (all languages).
 * Emits `retry` (kind 'error' shows a "Try again" button).
 */
import { computed } from 'vue'
import { SearchX, ShieldOff, TriangleAlert } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const props = withDefaults(defineProps<{
  kind: 'not-found' | 'forbidden' | 'error'
  entity?: string
  reference?: string
  message?: string
  backTo?: string
  backLabel?: string
}>(), { entity: '', reference: '', message: '', backTo: '', backLabel: '' })

defineEmits<{ retry: [] }>()

const entityText = computed(() => props.entity || t('common.pageState.record'))
const heading = computed(() => props.kind === 'not-found'
  ? t('common.pageState.notFound', { entity: entityText.value })
  : props.kind === 'forbidden' ? t('common.pageState.forbidden', { entity: entityText.value }) : t('common.pageState.error', { entity: entityText.value }))
const text = computed(() => {
  if (props.message) return props.message
  if (props.kind === 'not-found') return props.reference
    ? t('common.pageState.notFoundReference', { reference: props.reference })
    : t('common.pageState.notFoundText')
  if (props.kind === 'forbidden') return t('common.pageState.forbiddenText')
  return t('common.pageState.errorText')
})
</script>

<template>
  <div class="mx-auto max-w-lg py-16 text-center" :data-page-state="kind" role="status">
    <component :is="kind === 'not-found' ? SearchX : kind === 'forbidden' ? ShieldOff : TriangleAlert" class="size-8 mx-auto mb-3 text-muted-foreground/60" aria-hidden="true" />
    <h1 class="text-lg font-semibold text-foreground">{{ heading }}</h1>
    <p class="text-sm text-muted-foreground mt-2 break-words">{{ text }}</p>
    <div class="mt-5 flex flex-wrap items-center justify-center gap-2">
      <Button v-if="kind === 'error'" size="sm" data-testid="page-state-retry" @click="$emit('retry')">{{ t('common.actions.retry') }}</Button>
      <Button v-if="backTo" as-child size="sm" variant="outline">
        <NuxtLink :to="backTo" data-testid="page-state-back">{{ backLabel || t('common.pageState.back') }}</NuxtLink>
      </Button>
    </div>
  </div>
</template>
