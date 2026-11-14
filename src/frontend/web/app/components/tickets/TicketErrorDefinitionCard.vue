<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Badge } from '~/components/ui/badge'
import type { ErrorTemplateVersion, MaintenanceTicket, TicketErrorDefinition } from '~/types/maintenance'

/**
 * The versioned error definition the backend resolved a ticket's reported code to (versioned error
 * catalog): definition name / number / version, the catalog revision it was resolved against, and how
 * (stated revision, current catalog, history, or unresolved), next to what the client actually sent.
 */
const props = defineProps<{
  ticket: Pick<MaintenanceTicket, 'alarmCode' | 'reportedErrorNumber' | 'reportedErrorName' | 'reportedCatalogRevision'
    | 'errorResolution' | 'errorDefinitionId' | 'errorDefinitionVersion' | 'errorCatalogRevision' | 'errorDefinition'>
}>()

const RESOLUTION_LABELS: Record<string, { label: string; hint: string; tone: string }> = {
  CatalogRevision: {
    label: 'Catalog revision',
    hint: 'Resolved against the catalog revision the controller reported.',
    tone: 'text-emerald-700 dark:text-emerald-300 bg-emerald-500/10 border-emerald-500/20'
  },
  Current: {
    label: 'Current catalog',
    hint: 'Resolved against the current error catalog.',
    tone: 'text-sky-700 dark:text-sky-300 bg-sky-500/10 border-sky-500/20'
  },
  History: {
    label: 'Earlier version',
    hint: 'The code is no longer current (renamed, renumbered or deleted); resolved through the definition history.',
    tone: 'text-amber-700 dark:text-amber-300 bg-amber-500/10 border-amber-500/20'
  },
  Unresolved: {
    label: 'Unresolved',
    hint: 'The code matches no error definition in the catalog; the raw code is kept on the ticket.',
    tone: 'text-rose-700 dark:text-rose-300 bg-rose-500/10 border-rose-500/20'
  }
}

const resolution = computed(() => (props.ticket.errorResolution ? RESOLUTION_LABELS[props.ticket.errorResolution] : null))
/** Loaded from the definition's version history when the ticket payload carries ids but no snapshot (list reads). */
const fetched = ref<TicketErrorDefinition | null>(null)
watch(
  () => [props.ticket.errorDefinition, props.ticket.errorDefinitionId, props.ticket.errorDefinitionVersion] as const,
  async ([snapshot, id, v]) => {
    fetched.value = null
    if (snapshot || !id || v == null) return
    try {
      const versions = await $fetch<ErrorTemplateVersion[]>(`/api/tickets/templates/${encodeURIComponent(id)}/versions`)
      const match = versions.find(x => x.version === v)
      if (match && props.ticket.errorDefinitionId === id) fetched.value = { ...match, definitionId: id }
    } catch {
      // The ids stay visible; the catalog may be another organization's or unreachable.
    }
  },
  { immediate: true }
)
const definition = computed(() => props.ticket.errorDefinition ?? fetched.value)
const version = computed(() => definition.value?.version ?? props.ticket.errorDefinitionVersion ?? null)
const reported = computed(() => {
  const parts: string[] = []
  if (props.ticket.alarmCode) parts.push(props.ticket.alarmCode)
  if (props.ticket.reportedErrorName && props.ticket.reportedErrorName !== props.ticket.alarmCode) parts.push(props.ticket.reportedErrorName)
  if (props.ticket.reportedErrorNumber != null && String(props.ticket.reportedErrorNumber) !== props.ticket.alarmCode) parts.push(`#${props.ticket.reportedErrorNumber}`)
  return parts.join(' / ')
})
</script>

<template>
  <div v-if="resolution" class="rounded-lg border border-border bg-muted/40 p-2.5 space-y-1.5" data-testid="ticket-error-definition">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <span class="text-[11px] font-semibold text-muted-foreground uppercase tracking-wide">Error definition</span>
      <Badge variant="outline" :class="resolution.tone" class="text-[10px] font-semibold" :title="resolution.hint">
        {{ resolution.label }}
      </Badge>
    </div>
    <template v-if="definition">
      <div class="flex flex-wrap items-center gap-2">
        <span class="font-semibold text-foreground">{{ definition.errorCode }}</span>
        <span v-if="definition.numericCode != null" class="text-muted-foreground">#{{ definition.numericCode }}</span>
        <Badge variant="outline" class="text-[10px]">v{{ version }}</Badge>
        <Badge v-if="definition.isRetired" variant="outline" class="text-[10px] text-muted-foreground">retired</Badge>
      </div>
      <p v-if="definition.shortDescription" class="font-sans text-xs text-foreground">{{ definition.shortDescription }}</p>
    </template>
    <p v-else-if="ticket.errorDefinitionId" class="text-muted-foreground">Definition {{ ticket.errorDefinitionId }} v{{ version }}</p>
    <p v-else class="font-sans text-xs text-muted-foreground">{{ resolution.hint }}</p>
    <dl class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-0.5 text-[11px]">
      <template v-if="reported">
        <dt class="text-muted-foreground">Reported</dt>
        <dd class="text-foreground break-all">{{ reported }}</dd>
      </template>
      <template v-if="ticket.errorCatalogRevision != null">
        <dt class="text-muted-foreground">Catalog revision</dt>
        <dd class="text-foreground">
          {{ ticket.errorCatalogRevision }}
          <span v-if="ticket.reportedCatalogRevision != null && ticket.reportedCatalogRevision !== ticket.errorCatalogRevision" class="text-muted-foreground">
            (controller reported {{ ticket.reportedCatalogRevision }})
          </span>
        </dd>
      </template>
    </dl>
  </div>
</template>
