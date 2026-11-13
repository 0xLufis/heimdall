<script setup lang="ts">
import { ref, watch } from 'vue'
import { RefreshCw } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import type { AgentCrashReport } from '~/types/diagnostics'
import { asFetchError } from '~/utils/fetchError'

/** Crash reports of one client PC (or of the whole organisation without `clientPcId`). */
const props = withDefaults(defineProps<{
  clientPcId?: string | null
  limit?: number
}>(), {
  clientPcId: null,
  limit: 20
})

const BYTES_PER_MB = 1024 * 1024

const reports = ref<AgentCrashReport[]>([])
const loading = ref(false)
const error = ref('')
const expandedId = ref<string | null>(null)

async function load() {
  loading.value = true
  error.value = ''
  try {
    const query: Record<string, string | number> = { limit: props.limit }
    if (props.clientPcId) query.clientPcId = props.clientPcId
    const data = await $fetch<AgentCrashReport[]>('/api/diagnostics/crash-reports', { query })
    reports.value = Array.isArray(data) ? data : []
  } catch (caught) {
    const err = asFetchError(caught)
    const status = err?.statusCode ?? err?.status
    error.value = status === 403
      ? 'Crash reports need the EndpointConfigManagement right.'
      : (err?.data?.message || err?.message || 'Crash reports could not be loaded.')
  } finally {
    loading.value = false
  }
}

watch(() => props.clientPcId, load, { immediate: true })

const formatTime = (value: string) => {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? value : date.toLocaleString()
}
</script>

<template>
  <section class="space-y-2" aria-labelledby="crash-reports-title">
    <div class="flex items-center justify-between">
      <h5 id="crash-reports-title" class="text-xs font-black uppercase tracking-widest text-foreground">Agent Crash Reports</h5>
      <Button variant="ghost" size="sm" class="h-7 text-xs gap-1" :disabled="loading" @click="load">
        <RefreshCw class="w-3 h-3" :class="loading ? 'animate-spin' : ''" /> Refresh
      </Button>
    </div>
    <p v-if="error" class="text-xs text-destructive" role="alert">{{ error }}</p>
    <p v-else-if="!loading && reports.length === 0" class="text-xs text-muted-foreground">No crash reports.</p>
    <ul v-else class="space-y-1.5">
      <li v-for="r in reports" :key="r.id" class="rounded-lg border border-border bg-muted/20 text-xs">
        <button
          type="button"
          class="w-full flex items-center justify-between gap-2 p-2 text-left cursor-pointer"
          :aria-expanded="expandedId === r.id"
          @click="expandedId = expandedId === r.id ? null : r.id"
        >
          <span class="min-w-0">
            <span class="font-semibold text-foreground">{{ r.reason || 'Crash' }}</span>
            <span v-if="r.exceptionType" class="ml-1 font-mono text-muted-foreground">{{ r.exceptionType }}</span>
          </span>
          <span class="shrink-0 font-mono text-[11px] text-muted-foreground">{{ formatTime(r.crashedAtUtc) }}</span>
        </button>
        <div v-if="expandedId === r.id" class="px-2 pb-2 space-y-1.5">
          <p class="font-mono text-[11px] text-muted-foreground">
            {{ r.hostname }} · exit {{ r.exitCode }} · {{ Math.round(r.workingSetBytes / BYTES_PER_MB) }} MB · {{ r.threadCount }} threads
          </p>
          <pre v-if="r.stackTrace" class="max-h-48 overflow-auto rounded bg-background border border-border p-2 text-[10px] leading-snug whitespace-pre-wrap">{{ r.stackTrace }}</pre>
        </div>
      </li>
    </ul>
  </section>
</template>
