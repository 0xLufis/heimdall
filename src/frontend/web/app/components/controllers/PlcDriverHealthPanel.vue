<script setup lang="ts">
import { computed } from 'vue'
import { Cable } from 'lucide-vue-next'
import { relativeTimeLabel } from '~/utils/dateFormat'
import { plcDriversFromSystemMetadata, plcDriverTone, type PlcDriverTone } from '~/utils/plcDrivers'

/**
 * The edge agent's PLC drivers on this client PC (`system_metadata.PlcDrivers` from the last agent
 * report): per driver its connection state, last read and publish, counters and the last error.
 * Renders nothing when the agent runs no PLC driver.
 */
const props = defineProps<{
  systemMetadata?: Record<string, any> | null
}>()

const drivers = computed(() => plcDriversFromSystemMetadata(props.systemMetadata))

const toneClass: Record<PlcDriverTone, string> = {
  success: 'text-emerald-700 dark:text-emerald-400 bg-emerald-500/10 border-emerald-500/30',
  warning: 'text-amber-700 dark:text-amber-400 bg-amber-500/10 border-amber-500/30',
  error: 'text-rose-700 dark:text-rose-400 bg-rose-500/10 border-rose-500/30',
  neutral: 'text-muted-foreground bg-muted/60 border-border'
}

const at = (iso: string | null) => (iso ? relativeTimeLabel(iso) : 'never')
const exact = (iso: string | null) => (iso ? new Date(iso).toLocaleString() : undefined)
</script>

<template>
  <div v-if="drivers.length > 0" class="rounded-xl border border-border bg-muted/20 p-4 space-y-3" data-testid="plc-driver-health">
    <div class="flex items-center gap-2 text-sm font-semibold text-foreground">
      <Cable class="w-4 h-4 text-primary" />
      <span>PLC Drivers</span>
      <span class="text-[11px] font-normal text-muted-foreground">(agent report)</span>
    </div>

    <div class="space-y-2">
      <div
        v-for="d in drivers"
        :key="d.name"
        class="rounded-lg border border-border bg-card p-3 text-xs space-y-1.5"
        data-testid="plc-driver"
      >
        <div class="flex items-start justify-between gap-2">
          <div class="min-w-0">
            <div class="font-semibold text-foreground truncate">
              {{ d.name }}
              <span v-if="d.kind" class="ml-1 font-mono text-[10px] text-muted-foreground">{{ d.kind }}</span>
            </div>
            <div v-if="d.endpoint" class="font-mono text-[11px] text-muted-foreground truncate" :title="d.endpoint">{{ d.endpoint }}</div>
          </div>
          <span
            class="shrink-0 text-[10px] font-bold uppercase px-1.5 py-0.5 rounded border"
            :class="toneClass[plcDriverTone(d)]"
            data-testid="plc-driver-state"
          >
            {{ d.state }}
          </span>
        </div>

        <div class="grid grid-cols-2 sm:grid-cols-4 gap-x-3 gap-y-1 text-[11px]">
          <div><span class="text-muted-foreground">Last read </span><span class="text-foreground" :title="exact(d.lastReadAt)">{{ at(d.lastReadAt) }}</span></div>
          <div><span class="text-muted-foreground">Last publish </span><span class="text-foreground" :title="exact(d.lastPublishedAt)">{{ at(d.lastPublishedAt) }}</span></div>
          <div v-if="d.pointsConfigured > 0">
            <span class="text-muted-foreground">Points </span>
            <span :class="d.pointsGood < d.pointsConfigured ? 'text-amber-600 dark:text-amber-400' : 'text-foreground'">{{ d.pointsGood }}/{{ d.pointsConfigured }} good</span>
          </div>
          <div><span class="text-muted-foreground">Reads </span><span class="font-mono text-foreground">{{ d.readCount }}</span></div>
          <div><span class="text-muted-foreground">Publishes </span><span class="font-mono text-foreground">{{ d.publishCount }}</span></div>
          <div>
            <span class="text-muted-foreground">Errors </span>
            <span class="font-mono" :class="d.errorCount > 0 ? 'text-rose-600 dark:text-rose-400' : 'text-foreground'" data-testid="plc-driver-errors">{{ d.errorCount }}</span>
          </div>
          <div><span class="text-muted-foreground">Reconnects </span><span class="font-mono text-foreground">{{ d.reconnectCount }}</span></div>
          <div v-if="d.lastConnectedAt"><span class="text-muted-foreground">Connected </span><span class="text-foreground" :title="exact(d.lastConnectedAt)">{{ at(d.lastConnectedAt) }}</span></div>
        </div>

        <div v-if="d.detail" class="text-[11px] text-muted-foreground">{{ d.detail }}</div>
        <div
          v-if="d.lastError"
          class="text-[11px] rounded-md border border-rose-500/30 bg-rose-500/5 px-2 py-1 text-rose-700 dark:text-rose-400 break-words"
          data-testid="plc-driver-last-error"
        >
          Last error<span v-if="d.lastErrorAt" :title="exact(d.lastErrorAt)"> ({{ at(d.lastErrorAt) }})</span>: {{ d.lastError }}
        </div>
      </div>
    </div>
  </div>
</template>
