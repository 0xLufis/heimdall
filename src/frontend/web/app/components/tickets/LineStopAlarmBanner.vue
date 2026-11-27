<script setup lang="ts">
import { computed } from 'vue'
import { ShieldAlert, ArrowRight } from 'lucide-vue-next'
import { Badge } from '~/components/ui/badge'
import { Button } from '~/components/ui/button'
import type { MaintenanceTicket } from '~/types/maintenance'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const props = defineProps<{
  tickets: MaintenanceTicket[]
}>()

const emit = defineEmits<{
  'selectTicket': [ticket: MaintenanceTicket]
}>()

const activeCriticalTickets = computed(() => {
  return props.tickets.filter(t =>
    (t.priority === 'Critical' || t.isEscalated) &&
    t.status !== 'Resolved' &&
    t.status !== 'Closed'
  )
})

/** The ticket the banner headlines and triages; absent when nothing is critical. */
const leadCriticalTicket = computed<MaintenanceTicket | undefined>(() => activeCriticalTickets.value[0])
</script>

<template>
  <div
    v-if="leadCriticalTicket"
    role="alert"
    class="border border-rose-500/50 bg-rose-500/10 text-rose-900 dark:text-rose-100 rounded-lg p-3 flex flex-col sm:flex-row sm:items-center justify-between gap-3"
  >
    <div class="flex items-center gap-3 min-w-0">
      <ShieldAlert class="w-5 h-5 shrink-0 text-rose-600 dark:text-rose-400" />
      <div class="min-w-0">
        <div class="flex flex-wrap items-center gap-2">
          <span class="size-2 rounded-full bg-rose-500 animate-pulse" aria-hidden="true" />
          <!-- It counts open critical or escalated tickets, not line stops (r9 B8: "4 Active" next to "Line stop: No"). -->
          <span class="text-sm font-semibold text-rose-800 dark:text-rose-200" data-testid="critical-banner-title">
            {{ t('tickets.banner.title') }}
          </span>
          <Badge variant="outline" class="border-rose-500/50 text-rose-800 dark:text-rose-200 bg-rose-500/15 font-mono">
            {{ t('tickets.banner.active', { count: activeCriticalTickets.length }) }}
          </Badge>
        </div>
        <p class="text-xs text-rose-800 dark:text-rose-200/90 mt-0.5 truncate max-w-xl">
          {{ t('tickets.banner.station', { station: leadCriticalTicket.stationName || leadCriticalTicket.stationId, title: leadCriticalTicket.title }) }}
        </p>
      </div>
    </div>

    <Button
      variant="outline"
      size="sm"
      @click="emit('selectTicket', leadCriticalTicket)"
      class="border-rose-500/60 bg-transparent text-rose-800 dark:text-rose-100 hover:bg-rose-500/15 hover:text-rose-900 dark:hover:text-rose-50 text-xs gap-1.5 h-8 shrink-0 cursor-pointer"
    >
      <span>{{ t('tickets.banner.triage') }}</span>
      <ArrowRight class="w-3.5 h-3.5" />
    </Button>
  </div>
</template>
