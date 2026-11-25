<script setup lang="ts">
import { computed } from 'vue'
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { Badge } from '@/components/ui/badge'
import type { LuaExecutionResult } from '~/types/lua'
import type { ClientLuaRunResult } from '~/utils/lua/browser/sandbox'
import { asKpiResult, explainLuaError } from '~/utils/lua/kpiTemplates'
import { describeRecordedWrite, dryRunSummary } from '~/utils/lua/luaDryRun'
import { isRunRefused, outputLines, refusedWrites, runRefusalReason } from '~/utils/lua/access'
import { ShieldAlertIcon, TerminalIcon } from 'lucide-vue-next'

/**
 * Sandbox console: the last server test run (dry-run writes, KPI card, output, error) or browser run.
 * A run the backend refused ("Run refused: ...") and writes the sandbox refused (`[access] ...` output
 * lines) are shown as notices above the output, not as ordinary log lines.
 */
const props = defineProps<{
  result: LuaExecutionResult | null
  /** The last run in the browser sandbox (shown instead of `result` when newer). */
  browserResult?: ClientLuaRunResult | null
  executing: boolean
}>()

const kpiResult = computed(() => asKpiResult(props.result?.returnValue))
const errorHint = computed(() => explainLuaError(props.result?.error))
const runSummary = computed(() => dryRunSummary(props.result))
const refused = computed(() => isRunRefused(props.result?.error))
const refusal = computed(() => runRefusalReason(props.result?.error))
const lines = computed(() => outputLines(props.result?.output))
const accessRefusals = computed(() => refusedWrites(props.result?.output))
const formatDetail = (value: unknown) => (typeof value === 'number' ? String(value) : JSON.stringify(value))
const formatValue = (value: unknown) => (typeof value === 'object' ? JSON.stringify(value, null, 2) : String(value))
</script>

<template>
  <Card class="border-border bg-card">
    <CardHeader class="flex flex-row items-center justify-between border-b px-4 py-2.5">
      <div class="flex items-center gap-2">
        <TerminalIcon class="h-4 w-4 text-primary" />
        <CardTitle class="font-mono text-xs">
          Sandbox Console Output
        </CardTitle>
      </div>
      <div v-if="browserResult" class="flex items-center gap-3 text-xs">
        <span class="text-muted-foreground">Browser · {{ browserResult.durationMs }} ms</span>
        <Badge :variant="browserResult.success ? 'default' : 'destructive'" class="text-2xs">{{ browserResult.success ? 'Success' : 'Error' }}</Badge>
      </div>
      <div v-else-if="result" class="flex items-center gap-3 text-xs">
        <span v-if="result.duration" class="text-muted-foreground">Time: {{ result.duration }}</span>
        <Badge :variant="result.success ? 'default' : 'destructive'" class="text-2xs">
          {{ result.success ? 'Success' : 'Error' }}
        </Badge>
      </div>
    </CardHeader>

    <CardContent class="max-h-56 space-y-1 overflow-y-auto bg-black/40 p-4 font-mono text-xs text-emerald-300" data-testid="lua-console">
      <div v-if="executing" class="text-muted-foreground">
        Running script in isolated sandbox...
      </div>
      <template v-else-if="browserResult">
        <div class="font-sans text-sky-300">Ran in your browser (read-only sandbox).</div>
        <div v-for="(t, i) in browserResult.effects.toasts" :key="`t${i}`" class="font-sans text-amber-200">toast ({{ t.level }}): {{ t.message }}</div>
        <div v-for="(b, i) in browserResult.effects.badges" :key="`b${i}`" class="font-sans text-indigo-300">badge ({{ b.color }}): {{ b.label }}</div>
        <div v-if="browserResult.output.length" class="whitespace-pre-wrap">{{ browserResult.output.join('\n') }}</div>
        <div v-if="browserResult.returnValue !== undefined && browserResult.returnValue !== null" class="mt-2 border-t border-border/40 pt-2 text-cyan-400">
          <span class="text-muted-foreground">Return: </span>{{ formatValue(browserResult.returnValue) }}
        </div>
        <div v-if="browserResult.error" class="mt-2 rounded border border-red-800/40 bg-red-950/40 p-2 text-red-400">{{ browserResult.error }}</div>
      </template>
      <div v-else-if="!result" class="italic text-muted-foreground/60">
        No execution output yet. Pick a station and click "Test run" above to run this script against its live data.
      </div>
      <template v-else>
        <div v-if="kpiResult" class="mb-2 rounded-lg border border-border/60 bg-background/60 p-3 font-sans text-foreground" data-testid="kpi-result">
          <div class="flex items-baseline justify-between gap-3">
            <span class="text-xs text-muted-foreground">{{ kpiResult.kpi }}<template v-if="kpiResult.station"> · {{ kpiResult.station }}</template></span>
            <span
              v-if="kpiResult.status"
              class="rounded px-1.5 py-0.5 text-2xs font-semibold"
              :class="kpiResult.status === 'ok' ? 'bg-emerald-500/15 text-emerald-500' : 'bg-amber-500/15 text-amber-500'"
            >{{ kpiResult.status.replace('_', ' ') }}</span>
          </div>
          <div class="mt-1 text-2xl font-bold tabular-nums">
            {{ kpiResult.value }}<span class="ml-1 text-sm font-normal text-muted-foreground">{{ kpiResult.unit }}</span>
            <span v-if="kpiResult.target !== undefined" class="ml-2 text-xs font-normal text-muted-foreground">target {{ kpiResult.target }}{{ kpiResult.unit }}</span>
          </div>
          <div v-if="kpiResult.details" class="mt-1 flex flex-wrap gap-x-3 text-2xs text-muted-foreground">
            <span v-for="(v, k) in kpiResult.details" :key="String(k)">{{ k }}: {{ formatDetail(v) }}</span>
          </div>
        </div>
        <div v-if="runSummary" class="font-sans text-amber-300" data-testid="lua-dry-run-summary">{{ runSummary }}</div>
        <ul v-if="result.recordedWrites?.length" class="mb-2 space-y-0.5" data-testid="lua-recorded-writes">
          <li
            v-for="(w, i) in result.recordedWrites"
            :key="i"
            class="whitespace-pre-wrap"
            :class="w.wouldSucceed ? 'text-amber-200' : 'text-red-300'"
          >
            {{ w.wouldSucceed ? '•' : '✗' }} {{ describeRecordedWrite(w) }}<span v-if="!w.wouldSucceed" class="text-muted-foreground"> (would fail: {{ w.reason || 'target not found' }})</span>
          </li>
        </ul>
        <div v-else-if="result.dryRun === false" class="font-sans text-amber-300">Ran for real: writes were applied.</div>
        <div v-if="refused" class="mb-2 flex items-start gap-2 rounded-md border border-rose-500/60 bg-rose-950/60 p-2.5 font-sans text-[13px] text-rose-100" role="alert" data-testid="lua-run-refused">
          <ShieldAlertIcon class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
          <div>
            <div class="font-medium">Run refused</div>
            <div class="[overflow-wrap:anywhere]">{{ refusal }}</div>
          </div>
        </div>
        <div v-if="accessRefusals.length" class="mb-2 flex items-start gap-2 rounded-md border border-amber-500/60 bg-amber-950/60 p-2.5 font-sans text-[13px] text-amber-100" role="status" data-testid="lua-access-refusals">
          <ShieldAlertIcon class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
          <div class="min-w-0">
            <div class="font-medium">{{ accessRefusals.length }} {{ accessRefusals.length === 1 ? 'write was' : 'writes were' }} refused: the run-as user lacks the right</div>
            <ul class="mt-0.5 space-y-0.5">
              <li v-for="(line, i) in accessRefusals" :key="i" class="[overflow-wrap:anywhere]">{{ line }}</li>
            </ul>
            <div class="mt-1 text-amber-200/90">Request access on the script's page if the script should make these writes.</div>
          </div>
        </div>
        <div v-if="lines.length" class="whitespace-pre-wrap" data-testid="lua-output">
          <div v-for="(line, i) in lines" :key="i" :class="line.access ? 'text-amber-300' : ''" :data-access-line="line.access || undefined">{{ line.text }}</div>
        </div>
        <div v-if="!kpiResult && result.returnValue !== undefined && result.returnValue !== null" class="mt-2 border-t border-border/40 pt-2 text-cyan-400">
          <span class="text-muted-foreground">Return: </span>
          {{ formatValue(result.returnValue) }}
        </div>
        <div v-if="result.error && !refused" class="mt-2 rounded border border-red-800/40 bg-red-950/40 p-2 text-red-400">
          {{ result.error }}
          <div v-if="errorHint" class="mt-1 font-sans text-amber-300" data-testid="lua-error-hint">{{ errorHint }}</div>
        </div>
      </template>
    </CardContent>
  </Card>
</template>
