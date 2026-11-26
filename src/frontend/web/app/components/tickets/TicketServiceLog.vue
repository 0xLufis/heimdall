<script setup lang="ts">
/**
 * Machine service journal entries linked to a ticket (backend `machine_service_logs`, via
 * `GET /api/v1/tickets/{id}/service-logs`). Read-only; newest first.
 */
import { apiV1 } from '~/utils/apiV1'
import { ref, watch } from 'vue'
import { Wrench } from 'lucide-vue-next'
import { Card, CardHeader, CardTitle, CardDescription, CardContent } from '~/components/ui/card'
import { Badge } from '~/components/ui/badge'
import { asFetchError } from '~/utils/fetchError'

export interface MachineServiceLogEntry {
  id: string
  machineId: string
  timestamp: string
  author: string
  /** RoutineService, ShiftHandover, PartReplacement, Calibration, EmergencyRepair, Note. */
  entryType: string
  summary: string
  details?: string | null
  linkedTicketId?: string | null
}

const props = defineProps<{ ticketId: string }>()

const entries = ref<MachineServiceLogEntry[]>([])
const loading = ref(false)
const error = ref('')

async function load() {
  if (!props.ticketId) return
  loading.value = true
  error.value = ''
  try {
    entries.value = await apiV1<MachineServiceLogEntry[]>(`tickets/${encodeURIComponent(props.ticketId)}/service-logs`)
  } catch (caught) {
    const err = asFetchError(caught)
    entries.value = []
    error.value = err?.data?.message || err?.statusMessage || 'The service log could not be loaded.'
  } finally {
    loading.value = false
  }
}

watch(() => props.ticketId, load, { immediate: true })
defineExpose({ reload: load })
</script>

<template>
  <Card class="border-border bg-card" data-testid="ticket-service-log">
    <CardHeader class="pb-3">
      <CardTitle class="text-sm font-bold flex items-center gap-2">
        <Wrench class="size-4 text-muted-foreground" />
        <span>Machine Service Log</span>
      </CardTitle>
      <CardDescription class="text-xs">Service journal entries recorded against this ticket.</CardDescription>
    </CardHeader>
    <CardContent class="space-y-2">
      <p v-if="loading" class="text-xs text-muted-foreground">Loading…</p>
      <p v-else-if="error" class="text-xs text-destructive">{{ error }}</p>
      <p v-else-if="entries.length === 0" class="text-xs text-muted-foreground italic">No service log entries for this ticket.</p>
      <div v-for="entry in entries" v-else :key="entry.id" class="p-3 rounded-lg border border-border space-y-1">
        <div class="flex items-center justify-between gap-2 text-xs">
          <div class="flex items-center gap-2 min-w-0">
            <Badge variant="outline" class="text-xs font-mono shrink-0">{{ entry.entryType }}</Badge>
            <span class="font-medium text-foreground truncate">{{ entry.summary }}</span>
          </div>
          <span class="text-2xs font-mono text-muted-foreground shrink-0">
            {{ new Date(entry.timestamp).toLocaleString([], { dateStyle: 'short', timeStyle: 'short' }) }}
          </span>
        </div>
        <p v-if="entry.details" class="text-xs text-muted-foreground whitespace-pre-wrap">{{ entry.details }}</p>
        <p class="text-2xs text-muted-foreground">{{ entry.author }}</p>
      </div>
    </CardContent>
  </Card>
</template>
