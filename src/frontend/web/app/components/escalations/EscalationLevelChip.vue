<script setup lang="ts">
import { computed } from 'vue'
import { Check } from 'lucide-vue-next'
import { acknowledgementText, levelBadge } from '~/utils/escalationMatrix'
import { useAppI18n } from '~/composables/useAppI18n'

/**
 * The escalation level chip of a ticket card or row (`L2`): filled while the current level is unacknowledged,
 * outlined with a check once a person acknowledged it ("I have seen this"), so the board and the list tell the two
 * apart at a glance. The tooltip names who acknowledged it and when.
 */
const props = defineProps<{
  level?: number | null
  isEscalated?: boolean | null
  acknowledged?: boolean | null
  acknowledgedBy?: string | null
  acknowledgedAt?: string | null
}>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()
const label = computed(() => levelBadge(props.level, props.isEscalated))
const title = computed(() => props.acknowledged
  ? acknowledgementText(props.acknowledgedBy, props.acknowledgedAt)
  : t('tickets.escalation.chip.notAcknowledged'))
</script>

<template>
  <span
    v-if="label"
    class="inline-flex shrink-0 items-center gap-0.5 rounded px-1 font-bold"
    :class="acknowledged ? 'border border-rose-600/70 text-rose-700 dark:text-rose-300' : 'bg-rose-600 text-white'"
    :title="title"
    :data-acknowledged="acknowledged ? 'true' : 'false'"
  >
    <Check v-if="acknowledged" class="size-2.5" aria-hidden="true" />
    {{ label }}
    <span class="sr-only">{{ acknowledged ? t('tickets.escalation.chip.srAcknowledged') : t('tickets.escalation.chip.srNotAcknowledged') }}</span>
  </span>
</template>
