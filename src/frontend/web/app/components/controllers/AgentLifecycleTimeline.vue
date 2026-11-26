<script setup lang="ts">
import { formatDateTime } from '~/utils/dateFormat'
import { computed } from 'vue'
import { Power, PowerOff, Plug, Unplug, History, LifeBuoy } from 'lucide-vue-next'
import { Badge } from '~/components/ui/badge'
import {
  formatDowntime, lifecycleEntrySeverity, lifecycleEntryTitle, previousRunLabel, stopReasonLabel,
  type AgentLifecycleTimelineEntry, type LifecycleSeverity
} from '~/utils/agentLifecycle'

/**
 * Agent lifecycle timeline of one client PC: starts (with how the previous run ended: orderly stop,
 * crash, kill, power loss / OS crash), graceful stops (reason and initiator), the MQTT last will
 * (connection lost), reconnects and damaged files the running agent recovered: the stored history (`agent-events`, paged with "Older reports")
 * merged with `systemMetadata.AgentLifecycle` and the live `AgentLifecycleChanged` reports.
 * A failed load of the stored history is said, with a retry: without it the timeline would pass the
 * agent's latest report per phase off as its whole history.
 */
const props = defineProps<{
  entries: AgentLifecycleTimelineEntry[] | undefined
  state?: string | null
  /** More stored reports exist before the oldest shown. */
  hasMore?: boolean
  loading?: boolean
  /** Why the stored history could not be read; null when it could. */
  error?: string | null
  /** The failure was an older page: the entries shown are the stored history's newer part. */
  olderFailed?: boolean
}>()
const emit = defineEmits<{ (e: 'load-older'): void; (e: 'retry'): void }>()

const list = computed(() => props.entries ?? [])

const DOT: Record<LifecycleSeverity, string> = {
  success: 'bg-emerald-500',
  info: 'bg-sky-500',
  warning: 'bg-amber-500',
  error: 'bg-rose-500',
  critical: 'bg-red-700',
  neutral: 'bg-muted-foreground'
}
const TEXT: Record<LifecycleSeverity, string> = {
  success: 'text-emerald-700 dark:text-emerald-400',
  info: 'text-sky-700 dark:text-sky-400',
  warning: 'text-amber-700 dark:text-amber-400',
  error: 'text-rose-700 dark:text-rose-400',
  critical: 'text-red-700 dark:text-red-400',
  neutral: 'text-muted-foreground'
}

function icon(phase: string) {
  switch (phase) {
    case 'started': return Power
    case 'stopping': return PowerOff
    case 'connection_lost': return Unplug
    case 'recovered': return LifeBuoy
    default: return Plug
  }
}

function when(at: string | null) {
  return at ? formatDateTime(at) : 'time unknown'
}

function by(initiator: string | null, initiatedBy: string | null) {
  if (!initiator && !initiatedBy) return ''
  return ` by ${[initiator, initiatedBy && `(${initiatedBy})`].filter(Boolean).join(' ')}`
}
</script>

<template>
  <section class="space-y-3" data-testid="agent-lifecycle-timeline">
    <div class="flex items-center justify-between">
      <h3 class="text-xs font-semibold text-foreground flex items-center gap-2">
        <History class="w-4 h-4" /> Agent lifecycle
      </h3>
      <Badge v-if="state" variant="outline" class="text-2xs">{{ state }}</Badge>
    </div>

    <div v-if="error && !olderFailed" role="alert" class="rounded-md border border-destructive/30 bg-destructive/10 px-3 py-2 text-xs text-destructive space-y-1" data-testid="agent-lifecycle-error">
      <p>
        The stored lifecycle history could not be loaded<template v-if="list.length">; only the agent's latest report of each phase is shown</template>.
        <button type="button" class="ml-1 font-medium underline disabled:opacity-50" :disabled="loading" data-testid="agent-lifecycle-retry" @click="emit('retry')">
          {{ loading ? 'Loading…' : 'Retry' }}
        </button>
      </p>
      <p class="text-2xs text-destructive/80">{{ error }}</p>
    </div>

    <p v-if="list.length === 0 && !(error && !olderFailed)" class="text-xs text-muted-foreground">
      No lifecycle report from this agent yet (agents report start, stop and connection loss since contract heimdall.lifecycle/1).
    </p>

    <ol v-else class="relative border-l border-border ml-2 space-y-4">
      <li v-for="(entry, i) in list" :key="`${entry.phase}-${entry.sessionId}-${entry.at}-${i}`" class="ml-4" data-testid="agent-lifecycle-entry">
        <span class="absolute -left-1.5 mt-1 h-3 w-3 rounded-full border-2 border-card" :class="DOT[lifecycleEntrySeverity(entry)]" />
        <div class="flex items-center gap-2 text-xs font-semibold" :class="TEXT[lifecycleEntrySeverity(entry)]">
          <component :is="icon(entry.phase)" class="w-3.5 h-3.5" />
          {{ lifecycleEntryTitle(entry) }}
          <span class="font-normal text-muted-foreground">{{ when(entry.at) }}</span>
        </div>
        <div class="text-2xs text-muted-foreground space-y-0.5 mt-0.5">
          <p v-if="entry.phase === 'started' && entry.previousClassification" :class="TEXT[lifecycleEntrySeverity(entry)]">
            Previous run: {{ previousRunLabel(entry.previousClassification, entry.previousCause) }}{{ by(entry.previousInitiator, entry.previousInitiatedBy) }}
            <span v-if="entry.downtimeSeconds !== null" class="text-muted-foreground"> - down {{ formatDowntime(entry.downtimeSeconds) }}</span>
          </p>
          <p v-if="entry.crash" class="font-mono break-all">
            {{ entry.crash.exceptionType }}<span v-if="entry.crash.message">: {{ entry.crash.message }}</span>
            <span v-if="entry.crash.activity" class="font-sans"> (while {{ entry.crash.activity }})</span>
          </p>
          <p v-if="entry.phase === 'stopping' && entry.stopReason">
            {{ stopReasonLabel(entry.stopReason) }}{{ by(entry.stopInitiator, entry.stopInitiatedBy) }}
          </p>
          <p v-if="entry.isLastWill">
            Published by the broker for the dropped connection: agent crash, power loss, OS crash and network outage look the same here;
            the next start report classifies it.
          </p>
          <p v-if="entry.message && entry.message !== lifecycleEntryTitle(entry)">{{ entry.message }}</p>
          <p v-if="entry.sessionId || entry.agentVersion" class="font-mono text-2xs">
            <span v-if="entry.sessionId">session {{ entry.sessionId }}</span>
            <span v-if="entry.agentVersion"> · v{{ entry.agentVersion }}</span>
          </p>
        </div>
      </li>
    </ol>
    <p v-if="error && olderFailed" role="alert" class="ml-6 text-2xs text-destructive" data-testid="agent-lifecycle-older-error">
      Older reports could not be loaded: {{ error }}
    </p>
    <button
      v-if="hasMore"
      type="button"
      class="ml-6 text-2xs text-primary hover:underline disabled:opacity-50"
      :disabled="loading"
      data-testid="agent-lifecycle-older"
      @click="emit('load-older')"
    >
      {{ loading ? 'Loading…' : 'Older reports' }}
    </button>
  </section>
</template>
