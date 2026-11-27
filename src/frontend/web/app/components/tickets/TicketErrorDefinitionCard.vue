<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { computed, ref, watch } from 'vue'
import { Badge } from '~/components/ui/badge'
import { useAppI18n } from '~/composables/useAppI18n'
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

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

const RESOLUTION_TONES: Record<string, string> = {
  CatalogRevision: 'text-emerald-700 dark:text-emerald-300 bg-emerald-500/10 border-emerald-500/20',
  Current: 'text-sky-700 dark:text-sky-300 bg-sky-500/10 border-sky-500/20',
  History: 'text-amber-700 dark:text-amber-300 bg-amber-500/10 border-amber-500/20',
  Unresolved: 'text-rose-700 dark:text-rose-300 bg-rose-500/10 border-rose-500/20'
}

const resolution = computed(() => {
  const key = props.ticket.errorResolution
  if (!key || !RESOLUTION_TONES[key]) return null
  return { label: tEnum('tickets.errorDefinition.resolution', key), hint: tEnum('tickets.errorDefinition.resolutionHint', key), tone: RESOLUTION_TONES[key] }
})
/** Loaded from the definition's version history when the ticket payload carries ids but no snapshot (list reads). */
const fetched = ref<TicketErrorDefinition | null>(null)
watch(
  () => [props.ticket.errorDefinition, props.ticket.errorDefinitionId, props.ticket.errorDefinitionVersion] as const,
  async ([snapshot, id, v]) => {
    fetched.value = null
    if (snapshot || !id || v == null) return
    try {
      const versions = await apiV1<ErrorTemplateVersion[]>(`ticket-templates/${encodeURIComponent(id)}/versions`)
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
      <span class="text-xs font-medium text-muted-foreground">{{ t('tickets.errorDefinition.title') }}</span>
      <Badge variant="outline" :class="resolution.tone" class="text-2xs font-semibold" :title="resolution.hint">
        {{ resolution.label }}
      </Badge>
    </div>
    <template v-if="definition">
      <div class="flex flex-wrap items-center gap-2">
        <span class="font-semibold text-foreground">{{ definition.errorCode }}</span>
        <span v-if="definition.numericCode != null" class="text-muted-foreground">#{{ definition.numericCode }}</span>
        <Badge variant="outline" class="text-xs">v{{ version }}</Badge>
        <Badge v-if="definition.isRetired" variant="outline" class="text-2xs text-muted-foreground">{{ t('tickets.errorDefinition.retired') }}</Badge>
      </div>
      <p v-if="definition.shortDescription" class="font-sans text-xs text-foreground">{{ definition.shortDescription }}</p>
    </template>
    <p v-else-if="ticket.errorDefinitionId" class="text-muted-foreground">{{ t('tickets.errorDefinition.definition', { id: ticket.errorDefinitionId, version }) }}</p>
    <p v-else class="font-sans text-xs text-muted-foreground">{{ resolution.hint }}</p>
    <dl class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-0.5 text-xs">
      <template v-if="reported">
        <dt class="text-muted-foreground">{{ t('tickets.errorDefinition.reported') }}</dt>
        <dd class="text-foreground break-all">{{ reported }}</dd>
      </template>
      <template v-if="ticket.errorCatalogRevision != null">
        <dt class="text-muted-foreground">{{ t('tickets.errorDefinition.catalogRevision') }}</dt>
        <dd class="text-foreground">
          {{ ticket.errorCatalogRevision }}
          <span v-if="ticket.reportedCatalogRevision != null && ticket.reportedCatalogRevision !== ticket.errorCatalogRevision" class="text-muted-foreground">
            {{ t('tickets.errorDefinition.controllerReported', { revision: ticket.reportedCatalogRevision }) }}
          </span>
        </dd>
      </template>
    </dl>
  </div>
</template>
