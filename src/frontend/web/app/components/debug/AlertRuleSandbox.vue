<script setup lang="ts">
/**
 * Alert-rule preview sandbox: which stored metric rules a sample would trip. A debug feature, compiled only into
 * dev builds (`__HEIMDALL_DEV__`; AlertRulesManager loads it lazily and a production build drops it) and shown
 * there with HEIMDALL_ENABLE_DEBUG or HEIMDALL_ENABLE_DEV. Nothing is raised or stored.
 */
import { formatTime } from '~/utils/dateFormat'
import { ref } from 'vue'
import { Play, Flame, Zap, Wind, Activity } from 'lucide-vue-next'
import type { AlertRule, TelemetryMetricSample } from '~/types/alertRules'

const props = defineProps<{
  /** Rules the sample would trip (useAlertRules().previewTelemetry). */
  preview: (sample: TelemetryMetricSample) => AlertRule[]
}>()

// Sandbox test log
const sandboxLogs = ref<Array<{ timestamp: string; message: string; type: 'info' | 'alert' | 'ticket' }>>([])

/** Sample telemetry for the preview (no alert, ticket or backend write). */
const SANDBOX_SAMPLES: Record<'thermal' | 'jitter' | 'pressure' | 'vibration', TelemetryMetricSample> = {
  thermal: { targetId: 'preview-op20', targetName: 'OP20 (preview)', targetType: 'machine', metrics: { motor_temp_c: 84.5, cycle_jitter_us: 18.0, vibration_rms_mms: 1.8 } },
  jitter: { targetId: 'preview-ipc', targetName: 'IPC (preview)', targetType: 'controller', metrics: { cycle_jitter_us: 64.8, cpu_usage_pct: 72.0, ram_usage_pct: 64.0 } },
  pressure: { targetId: 'preview-op10', targetName: 'OP10 (preview)', targetType: 'machine', metrics: { pneumatic_pressure_bar: 4.65, cycle_jitter_us: 12.0 } },
  vibration: { targetId: 'preview-op50', targetName: 'OP50 (preview)', targetType: 'machine', metrics: { vibration_rms_mms: 3.45, motor_temp_c: 54.0 } }
}

const handleRunSandbox = async (preset: 'thermal' | 'jitter' | 'pressure' | 'vibration' = 'thermal') => {
  const sample = SANDBOX_SAMPLES[preset]
  sandboxLogs.value.unshift({
    timestamp: formatTime(new Date(), true),
    message: `Previewing ${preset} sample against the stored rules (nothing is raised or stored)...`,
    type: 'info'
  })
  const matches = props.preview(sample)
  for (const rule of matches) {
    sandboxLogs.value.unshift({
      timestamp: formatTime(new Date(), true),
      message: `Would trip "${rule.name}" (${rule.metricKey} ${sample.metrics[rule.metricKey]} ${rule.condition} ${rule.threshold}${rule.unit ? ` ${rule.unit}` : ''}, ${rule.severity}; backend cooldown ${rule.cooldownMinutes} min)`,
      type: 'alert'
    })
  }
  if (matches.length === 0) {
    sandboxLogs.value.unshift({ timestamp: formatTime(new Date(), true), message: 'No enabled metric rule matches this sample.', type: 'info' })
  }
}
</script>

<template>
  <div class="space-y-5">
    <div class="p-5 rounded-lg bg-card border border-border space-y-4">
      <div>
        <h4 class="text-sm font-semibold text-foreground flex items-center gap-2">
          <Play class="w-4 h-4 text-indigo-600 dark:text-indigo-400" />
          <span>Rule Preview Sandbox</span>
        </h4>
        <p class="text-xs text-muted-foreground mt-1">
          Check which stored metric rules a sample would trip. A preview only: alerts are raised by the backend
          from real telemetry, never from here.
        </p>
      </div>

      <div class="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-3">
        <button type="button" @click="handleRunSandbox('thermal')"
                class="p-3 rounded-lg bg-muted/30 hover:bg-muted/60 border border-border text-left transition-colors cursor-pointer group">
          <div class="flex items-center justify-between text-xs text-rose-600 dark:text-rose-400 mb-1">
            <span class="font-semibold flex items-center gap-1">
              <Flame class="w-3.5 h-3.5" /> Thermal Spike
            </span>
            <span class="font-mono text-2xs">84.5 °C</span>
          </div>
          <p class="text-2xs text-muted-foreground group-hover:text-foreground">Spike Laser Cell OP20 spindle temperature
            above 72°C threshold.</p>
        </button>

        <button type="button" @click="handleRunSandbox('jitter')"
                class="p-3 rounded-lg bg-muted/30 hover:bg-muted/60 border border-border text-left transition-colors cursor-pointer group">
          <div class="flex items-center justify-between text-xs text-amber-600 dark:text-amber-400 mb-1">
            <span class="font-semibold flex items-center gap-1">
              <Zap class="w-3.5 h-3.5" /> Soft-PLC Jitter
            </span>
            <span class="font-mono text-2xs">64.8 μs</span>
          </div>
          <p class="text-2xs text-muted-foreground group-hover:text-foreground">Simulate TwinCAT real-time cyclic task
            jitter exceeding 45μs.</p>
        </button>

        <button type="button" @click="handleRunSandbox('pressure')"
                class="p-3 rounded-lg bg-muted/30 hover:bg-muted/60 border border-border text-left transition-colors cursor-pointer group">
          <div class="flex items-center justify-between text-xs text-blue-600 dark:text-blue-400 mb-1">
            <span class="font-semibold flex items-center gap-1">
              <Wind class="w-3.5 h-3.5" /> Pressure Sag
            </span>
            <span class="font-mono text-2xs">4.65 bar</span>
          </div>
          <p class="text-2xs text-muted-foreground group-hover:text-foreground">Drop pneumatic supply line pressure below
            5.4 bar critical limit.</p>
        </button>

        <button type="button" @click="handleRunSandbox('vibration')"
                class="p-3 rounded-lg bg-muted/30 hover:bg-muted/60 border border-border text-left transition-colors cursor-pointer group">
          <div class="flex items-center justify-between text-xs text-teal-600 dark:text-teal-400 mb-1">
            <span class="font-semibold flex items-center gap-1">
              <Activity class="w-3.5 h-3.5" /> Vibration Wave
            </span>
            <span class="font-mono text-2xs">3.45 mm/s</span>
          </div>
          <p class="text-2xs text-muted-foreground group-hover:text-foreground">Simulate robotic fastener drive bearing
            wear and harmonic drift.</p>
        </button>
      </div>

      <!-- Sandbox Output Console -->
      <div class="space-y-2">
        <div class="flex items-center justify-between text-xs text-muted-foreground">
          <span class="font-mono">Real-Time Event Stream Log</span>
          <button type="button" @click="sandboxLogs = []"
                  class="hover:text-foreground transition-colors text-2xs cursor-pointer">
            Clear Log
          </button>
        </div>
        <div
          class="p-3 rounded-lg bg-muted/30 border border-border font-mono text-xs max-h-56 overflow-y-auto space-y-1.5">
          <div v-if="sandboxLogs.length === 0" class="text-muted-foreground italic">
            Ready. Pick a sample above to preview the matching rules.
          </div>
          <div v-for="(log, idx) in sandboxLogs" :key="idx"
               :class="log.type === 'alert' ? 'text-rose-600 dark:text-rose-400' : (log.type === 'ticket' ? 'text-emerald-600 dark:text-emerald-400' : 'text-foreground')"
               class="flex items-start gap-2 text-2xs">
            <span class="text-muted-foreground shrink-0">[{{ log.timestamp }}]</span>
            <span>{{ log.message }}</span>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>
