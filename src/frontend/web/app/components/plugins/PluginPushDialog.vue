<script setup lang="ts">
/**
 * Pushing a registered plugin to client PCs, in three steps:
 *  1. Choose the targets: a filterable checklist of the client PCs with their online state, what
 *     each agent already reports for this plugin, and whether it can apply the declared confinement.
 *  2. Confirm: what is about to be queued, and the targets that will refuse or run it unconfined.
 *  3. Result per target, in the words that are true: "queued" (the server stored a signed
 *     INSTALL_PLUGIN command), "delivered" (the agent fetched it), then the outcome the agent
 *     reported for the command: "run by the agent", or "failed" with the agent's reason ("expired"
 *     only for a command the agent never fetched). "Installed" appears only when the agent's own
 *     report (`plugin:<id>`) shows the pushed version. Each target links to its client PC page,
 *     Software tab (Plugins). The push
 *     answers the id of the command it queued; the row follows that command (and shows who queued
 *     it). Only a backend without the id is matched by time instead, and the row says so.
 *
 * Data: `POST /api/v1/plugin/{id}/push/agent/{clientPcId}` (PluginManagement),
 * `GET /api/clients/{id}/commands` for the delivery state, the client PC list for what agents report.
 */
import { apiV1 } from '~/utils/apiV1'
import { computed, ref, watch } from 'vue'
import { RefreshCw, Search } from 'lucide-vue-next'
import { Dialog, DialogDescription, DialogFooter, DialogHeader, DialogScrollContent, DialogTitle } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { ChipGroup } from '~/components/ui/chip'
import StatusBadge from '~/components/common/StatusBadge.vue'
import { useControllers } from '~/composables/useControllers'
import { controllerPath } from '~/utils/entityLinks'
import { controllerOnline, controllerState } from '~/utils/stationStatus'
import { fetchErrorMessage } from '~/utils/fetchError'
import { organizationlessRefusalMessage } from '~/utils/organizationlessControl'
import { useRbacPermission } from '~/composables/useRbacPermission'
import { formatDateTime } from '~/utils/dateFormat'
import { confinementLevelInfo, effectiveConfinementLevel, isLuaPlugin, pluginRunState, reportedPlugins, type PluginManifest, type ReportedPlugin } from '~/utils/agentPlugins'
import {
  CONFINEMENT_OUTLOOK_INFO, PUSH_DELIVERY_INFO, agentConfirmation, agentOutcomeDetail, assessPushTarget, commandOfPush, deliveryOf, pushTargetName, pushedCommandId,
  type AgentCommandRow, type PluginPushResponse, type PushDelivery, type PushTarget, type PushTargetAssessment
} from '~/utils/pluginPush'

const props = defineProps<{ open: boolean; plugin: PluginManifest | null }>()
const emit = defineEmits<{ 'update:open': [value: boolean] }>()

type Step = 'choose' | 'confirm' | 'result'
const step = ref<Step>('choose')
const { controllers, fetchControllers } = useControllers({ poll: false })
// Client PCs without an organisation take pushes from system administrators only (the backend answers 404).
const { checkCapability } = useRbacPermission()
const loadingTargets = ref(false)

const level = computed(() => confinementLevelInfo(effectiveConfinementLevel(props.plugin)))
/** A Lua plugin runs in the agent's Lua sandbox: its OS confinement level is not applied and never refused. */
const lua = computed(() => isLuaPlugin(props.plugin))
const pluginLabel = computed(() => props.plugin ? `${props.plugin.name || props.plugin.pluginId}${props.plugin.version ? ` ${props.plugin.version}` : ''}` : '')

// ── 1 Choose ────────────────────────────────────────────────────────────────
interface TargetRow { target: PushTarget; name: string; online: boolean; assessment: PushTargetAssessment }
const search = ref('')
const stateFilter = ref<'all' | 'online' | 'selected'>('all')
const selected = ref<Set<string>>(new Set())

const rows = computed<TargetRow[]>(() => {
  const plugin = props.plugin
  if (!plugin) return []
  return (controllers.value as PushTarget[])
    .map(target => ({ target, name: pushTargetName(target), online: controllerOnline(target.lastOnline), assessment: assessPushTarget(plugin, target, { canAdministerSystem: checkCapability('canAdministerSystem') }) }))
    .sort((a, b) => Number(b.online) - Number(a.online) || a.name.localeCompare(b.name))
})
const visibleRows = computed(() => {
  const q = search.value.trim().toLowerCase()
  return rows.value.filter(r =>
    (stateFilter.value === 'all' || (stateFilter.value === 'online' ? r.online : selected.value.has(r.target.id)))
    && (!q || r.name.toLowerCase().includes(q) || String(r.target.hostname ?? '').toLowerCase().includes(q) || String(r.target.osVersion ?? '').toLowerCase().includes(q))
  )
})
const stateOptions = computed(() => [
  { value: 'all', label: 'All', count: rows.value.length },
  { value: 'online', label: 'Online', count: rows.value.filter(r => r.online).length },
  { value: 'selected', label: 'Selected', count: selected.value.size }
])
const selectedRows = computed(() => rows.value.filter(r => selected.value.has(r.target.id)))
const selectableVisible = computed(() => visibleRows.value.filter(r => r.assessment.canReceive))
const allVisibleSelected = computed(() => selectableVisible.value.length > 0 && selectableVisible.value.every(r => selected.value.has(r.target.id)))

function toggle(id: string, on: boolean) {
  const next = new Set(selected.value)
  if (on) next.add(id); else next.delete(id)
  selected.value = next
}
function toggleVisible() {
  const next = new Set(selected.value)
  const on = !allVisibleSelected.value
  for (const r of selectableVisible.value) { if (on) next.add(r.target.id); else next.delete(r.target.id) }
  selected.value = next
}
const reportedLine = (reported: ReportedPlugin | null) => reported
  ? `Reports ${reported.version || 'an unknown version'}, ${pluginRunState(reported).label.toLowerCase()}`
  : 'Does not report this plugin'

// ── 2 Confirm ───────────────────────────────────────────────────────────────
const refusing = computed(() => selectedRows.value.filter(r => r.assessment.outlook === 'refuses'))
const unconfined = computed(() => selectedRows.value.filter(r => r.assessment.outlook === 'unconfined'))
const offline = computed(() => selectedRows.value.filter(r => !r.online))

// ── 3 Result ────────────────────────────────────────────────────────────────
interface PushResult {
  id: string
  name: string
  delivery: PushDelivery
  /** Why the server did not queue it. */
  error: string
  pushedAt: number
  /** Id of the command this push queued, from the push answer; null from a backend that sends none. */
  commandId: string | null
  command: AgentCommandRow | null
  /** What the agent reported for this plugin before the push. */
  reportedBefore: ReportedPlugin | null
}
const results = ref<PushResult[]>([])
const pushing = ref(false)
const refreshing = ref(false)
const lastChecked = ref<Date | null>(null)

const reportedNow = (id: string): ReportedPlugin | null => {
  const target = (controllers.value as PushTarget[]).find(c => c.id === id)
  return reportedPlugins(target?.inventoryItems).find(p => p.pluginId === props.plugin?.pluginId) ?? null
}
const confirmationOf = (r: PushResult) => props.plugin && r.delivery !== 'not-queued' && r.delivery !== 'sending'
  ? agentConfirmation(props.plugin, r.reportedBefore, reportedNow(r.id))
  : null
const summary = computed(() => {
  const count = (d: PushDelivery) => results.value.filter(r => r.delivery === d).length
  const parts = [
    count('queued') ? `${count('queued')} queued` : '',
    count('delivered') ? `${count('delivered')} delivered` : '',
    count('completed') ? `${count('completed')} run by the agent` : '',
    count('failed') ? `${count('failed')} failed` : '',
    count('expired') ? `${count('expired')} expired` : '',
    count('not-queued') ? `${count('not-queued')} not queued` : ''
  ].filter(Boolean)
  return parts.join(', ')
})

async function push() {
  const plugin = props.plugin
  if (!plugin || !selectedRows.value.length) return
  pushing.value = true
  step.value = 'result'
  results.value = selectedRows.value.map(r => ({ id: r.target.id, name: r.name, delivery: 'sending' as PushDelivery, error: '', pushedAt: Date.now(), commandId: null, command: null, reportedBefore: r.assessment.reported }))
  // One request per target, one after the other: each answer is that target's own.
  for (const result of results.value) {
    result.pushedAt = Date.now()
    try {
      const answer = await apiV1<PluginPushResponse>(`Plugin/${encodeURIComponent(plugin.pluginId)}/push/agent/${encodeURIComponent(result.id)}`, { method: 'POST' })
      result.commandId = pushedCommandId(answer)
      result.delivery = 'queued'
    } catch (caught) {
      result.delivery = 'not-queued'
      const organizationId = (controllers.value as PushTarget[]).find(c => c.id === result.id)?.organizationId
      result.error = organizationlessRefusalMessage(caught, organizationId, [403, 404]) ?? fetchErrorMessage(caught, 'The server did not queue the command.')
    }
  }
  pushing.value = false
  await refreshResults()
}

/** Re-reads each queued target's command list (queued / delivered / the agent's outcome / expired) and what the agents report. */
async function refreshResults() {
  refreshing.value = true
  try {
    await Promise.all([
      fetchControllers(true),
      ...results.value.filter(r => r.delivery !== 'not-queued' && r.delivery !== 'sending').map(async (result) => {
        try {
          const res = await $fetch<{ items: AgentCommandRow[] }>(`/api/clients/${encodeURIComponent(result.id)}/commands`, { query: { status: 'all', limit: 50 } })
          const command = commandOfPush(res?.items, result.pushedAt, result.commandId)
          // A command followed by id that the list (latest 50) no longer holds keeps its last known state.
          if (!command && result.commandId && result.command) return
          result.command = command
          result.delivery = deliveryOf(command)
        } catch {
          // The list is a second look; the push answer already said "queued".
        }
      })
    ])
    lastChecked.value = new Date()
  } finally {
    refreshing.value = false
  }
}

watch(() => [props.open, props.plugin?.pluginId] as const, async ([open]) => {
  if (!open) return
  step.value = 'choose'
  search.value = ''
  stateFilter.value = 'all'
  selected.value = new Set()
  results.value = []
  loadingTargets.value = true
  try { await fetchControllers(true) } finally { loadingTargets.value = false }
})

const softwareTab = (id: string) => controllerPath(id, 'software')
const commandsTab = (id: string) => controllerPath(id, 'commands')
/** "Command 1a2b3c4d, queued by Sally Vance": which command this row follows and who queued it. */
function commandLine(r: PushResult): string {
  const id = r.commandId || r.command?.id
  if (!id) return ''
  const by = r.command?.createdBy ? `, queued by ${r.command.createdBy}` : ''
  return `Command ${String(id).slice(0, 8)}${by}`
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogScrollContent class="sm:max-w-3xl">
      <div v-if="plugin" class="contents" data-testid="plugin-push-dialog" :data-step="step">
        <DialogHeader>
          <DialogTitle>Push {{ pluginLabel }} to agents</DialogTitle>
          <DialogDescription>
            The server queues a signed install command for each client PC you choose. The agent fetches it with its next report and decides there whether it can install the plugin.
          </DialogDescription>
        </DialogHeader>

        <div v-if="lua" class="rounded-md border border-border bg-muted/30 px-3 py-2 text-[13px]" data-testid="plugin-push-confinement" data-runtime="lua">
          <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
            <span class="text-muted-foreground">Runtime</span>
            <StatusBadge tone="info" label="Lua sandbox in the agent" />
          </div>
          <p class="mt-1 text-xs text-muted-foreground">A Lua plugin runs inside the agent; its sandbox and the capabilities it declares limit what the script can do. No OS confinement applies, so no agent refuses it for its confinement level.</p>
        </div>
        <div v-else class="rounded-md border border-border bg-muted/30 px-3 py-2 text-[13px]" data-testid="plugin-push-confinement">
          <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
            <span class="text-muted-foreground">Declared confinement</span>
            <StatusBadge :tone="level.tone" :label="level.label" />
            <span v-if="!plugin.confinement?.level" class="text-xs text-muted-foreground">default</span>
          </div>
          <p class="mt-1 text-xs text-muted-foreground">{{ level.meaning }} An agent that cannot apply it refuses the plugin, unless its own agent.json sets AllowUnconfinedPlugins.</p>
        </div>

        <!-- 1 Choose -->
        <div v-if="step === 'choose'" class="space-y-3">
          <div class="flex flex-wrap items-center gap-2">
            <div class="relative flex-1 min-w-48">
              <Search class="absolute left-2.5 top-1/2 -translate-y-1/2 size-4 text-muted-foreground" aria-hidden="true" />
              <Input v-model="search" type="search" placeholder="Filter by name, host or operating system…" class="h-9 pl-8 text-sm bg-background" aria-label="Filter client PCs" data-testid="plugin-push-search" />
            </div>
            <ChipGroup v-model="stateFilter" :options="stateOptions" nowrap aria-label="Show" />
          </div>

          <p v-if="loadingTargets && !rows.length" class="py-6 text-sm text-muted-foreground" role="status">Loading the client PCs…</p>
          <p v-else-if="!rows.length" class="py-6 text-sm text-muted-foreground">No client PC is registered. An agent appears here after its first report.</p>
          <template v-else>
            <div class="flex items-center justify-between gap-2 text-xs text-muted-foreground">
              <span role="status" data-testid="plugin-push-count">{{ selected.size }} selected · {{ visibleRows.length }} of {{ rows.length }} shown</span>
              <button type="button" class="underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground hover:text-foreground cursor-pointer disabled:opacity-50 disabled:cursor-default" :disabled="!selectableVisible.length" data-testid="plugin-push-select-shown" @click="toggleVisible">
                {{ allVisibleSelected ? 'Clear the shown ones' : 'Select all shown' }}
              </button>
            </div>
            <ul class="max-h-[22rem] overflow-y-auto rounded-md border border-border divide-y divide-border" aria-label="Client PCs" data-testid="plugin-push-targets">
              <li v-if="!visibleRows.length" class="px-3 py-6 text-sm text-muted-foreground">No client PC matches.</li>
              <li v-for="row in visibleRows" :key="row.target.id" class="px-3 py-2">
                <label class="flex items-start gap-3" :class="row.assessment.canReceive ? 'cursor-pointer' : 'opacity-60'">
                  <input
                    type="checkbox"
                    class="mt-1 size-4 shrink-0 accent-primary"
                    :checked="selected.has(row.target.id)"
                    :disabled="!row.assessment.canReceive"
                    :data-testid="`plugin-push-target-${row.target.id}`"
                    @change="toggle(row.target.id, ($event.target as HTMLInputElement).checked)"
                  >
                  <span class="min-w-0 flex-1">
                    <span class="flex flex-wrap items-center gap-x-2 gap-y-0.5">
                      <span class="font-medium text-[13px] text-foreground [overflow-wrap:anywhere]">{{ row.name }}</span>
                      <StatusBadge plain :tone="controllerState(row.target.lastOnline).tone" :label="controllerState(row.target.lastOnline).label" />
                      <StatusBadge
                        v-if="row.assessment.outlook === 'refuses' || row.assessment.outlook === 'unconfined'"
                        :tone="CONFINEMENT_OUTLOOK_INFO[row.assessment.outlook].tone"
                        :label="CONFINEMENT_OUTLOOK_INFO[row.assessment.outlook].label"
                      />
                    </span>
                    <span class="block text-xs text-muted-foreground">
                      {{ row.target.osVersion || 'Operating system not reported' }} · {{ reportedLine(row.assessment.reported) }}
                    </span>
                    <span v-if="!row.assessment.canReceive" class="block text-xs text-muted-foreground" data-testid="plugin-push-blocked">{{ row.assessment.blockedReason }}</span>
                    <span v-else-if="row.assessment.outlook === 'refuses' || row.assessment.outlook === 'unconfined'" class="block text-xs text-amber-900 dark:text-amber-300">{{ row.assessment.reason }}</span>
                  </span>
                </label>
              </li>
            </ul>
          </template>
        </div>

        <!-- 2 Confirm -->
        <div v-else-if="step === 'confirm'" class="space-y-3 text-[13px]" data-testid="plugin-push-confirm">
          <p>
            Queue the installation of <span class="font-medium">{{ pluginLabel }}</span> on
            <span class="font-medium tabular-nums">{{ selectedRows.length }}</span> client {{ selectedRows.length === 1 ? 'PC' : 'PCs' }}:
          </p>
          <p class="text-muted-foreground [overflow-wrap:anywhere]">{{ selectedRows.map(r => r.name).join(', ') }}</p>
          <div v-if="refusing.length" class="rounded-md border border-amber-600/40 bg-amber-500/10 px-3 py-2 text-amber-900 dark:text-amber-200" role="alert" data-testid="plugin-push-warning-refuse">
            <p class="font-medium">{{ refusing.length }} of them will refuse the plugin</p>
            <ul class="mt-1 list-disc pl-5 space-y-0.5">
              <li v-for="r in refusing" :key="r.target.id"><span class="font-medium">{{ r.name }}:</span> {{ r.assessment.reason }}</li>
            </ul>
          </div>
          <div v-if="unconfined.length" class="rounded-md border border-amber-600/40 bg-amber-500/10 px-3 py-2 text-amber-900 dark:text-amber-200" role="alert" data-testid="plugin-push-warning-unconfined">
            <p class="font-medium">{{ unconfined.length }} of them will run it without the declared confinement</p>
            <ul class="mt-1 list-disc pl-5 space-y-0.5">
              <li v-for="r in unconfined" :key="r.target.id"><span class="font-medium">{{ r.name }}:</span> {{ r.assessment.reason }}</li>
            </ul>
          </div>
          <p v-if="offline.length" class="text-muted-foreground" data-testid="plugin-push-offline-note">
            {{ offline.length }} {{ offline.length === 1 ? 'is' : 'are' }} not online ({{ offline.map(r => r.name).join(', ') }}): the command waits in the queue until the agent reports again.
          </p>
          <p class="text-muted-foreground">
            For the others, whether the agent can confine the plugin is decided on the agent. You will see "queued", "delivered" and then the outcome the agent reports for the command, with its reason when it failed; "installed" shows only once the agent reports the plugin itself.
          </p>
        </div>

        <!-- 3 Result -->
        <div v-else class="space-y-3" data-testid="plugin-push-result">
          <div class="flex flex-wrap items-center justify-between gap-2">
            <p class="text-[13px]" role="status" data-testid="plugin-push-summary">
              <template v-if="pushing">Queuing…</template>
              <template v-else>{{ summary || 'Nothing was queued.' }}<span v-if="lastChecked" class="text-muted-foreground"> · checked {{ formatDateTime(lastChecked, true) }}</span></template>
            </p>
            <Button type="button" size="sm" variant="outline" class="h-8 gap-1.5" :disabled="pushing || refreshing" data-testid="plugin-push-refresh" @click="refreshResults">
              <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" />Check again
            </Button>
          </div>
          <ul class="rounded-md border border-border divide-y divide-border" aria-label="Result per client PC">
            <li v-for="r in results" :key="r.id" class="px-3 py-2 text-[13px]" :data-testid="`plugin-push-result-${r.id}`" :data-delivery="r.delivery">
              <div class="flex flex-wrap items-center justify-between gap-x-3 gap-y-1">
                <NuxtLink :to="softwareTab(r.id)" class="font-medium text-link underline decoration-link/40 underline-offset-2 hover:decoration-link [overflow-wrap:anywhere]" title="Client PC page, Software tab: the plugins the agent reports">{{ r.name }}</NuxtLink>
                <span class="flex flex-wrap items-center gap-2">
                  <StatusBadge :tone="PUSH_DELIVERY_INFO[r.delivery].tone" :label="PUSH_DELIVERY_INFO[r.delivery].label" />
                  <StatusBadge v-if="confirmationOf(r)" :tone="confirmationOf(r)!.tone" :label="confirmationOf(r)!.label" />
                </span>
              </div>
              <p class="mt-0.5 text-xs text-muted-foreground">
                <template v-if="r.delivery === 'not-queued'">{{ r.error }}</template>
                <template v-else>
                  {{ PUSH_DELIVERY_INFO[r.delivery].meaning }}
                  <template v-if="r.delivery === 'delivered' && r.command?.deliveredAt">{{ ` Delivered ${formatDateTime(r.command.deliveredAt, true)}.` }}</template>
                  <template v-if="agentOutcomeDetail(r.command)">{{ ` ${agentOutcomeDetail(r.command)}` }}</template>
                  <template v-if="confirmationOf(r)">{{ ` ${confirmationOf(r)!.detail}` }}</template>
                  <template v-else-if="r.delivery !== 'sending'">{{ ' The agent has not reported this plugin.' }}</template>
                </template>
              </p>
              <p v-if="r.delivery !== 'not-queued' && r.delivery !== 'sending' && commandLine(r)" class="mt-0.5 text-xs text-muted-foreground" :data-testid="`plugin-push-command-${r.id}`">
                <NuxtLink :to="commandsTab(r.id)" class="text-link underline decoration-link/40 underline-offset-2 hover:decoration-link" :title="`Command ${r.commandId || r.command?.id} in this client PC's command list`">{{ commandLine(r) }}</NuxtLink>
                <template v-if="!r.commandId">{{ ' · matched by time: the server did not answer a command id, so this is the first install command queued since the push.' }}</template>
              </p>
            </li>
          </ul>
          <p class="text-xs text-muted-foreground">
            Open a client PC to see what its agent reports under Software, Plugins: the installed version, its run state and the confinement the agent applied or why it refused.
          </p>
        </div>

        <DialogFooter>
          <template v-if="step === 'choose'">
            <Button type="button" variant="ghost" size="sm" @click="emit('update:open', false)">Cancel</Button>
            <Button type="button" size="sm" :disabled="!selected.size" data-testid="plugin-push-next" @click="step = 'confirm'">Continue with {{ selected.size }} selected</Button>
          </template>
          <template v-else-if="step === 'confirm'">
            <Button type="button" variant="ghost" size="sm" @click="step = 'choose'">Back</Button>
            <Button type="button" size="sm" data-testid="plugin-push-confirm-button" @click="push">Queue the install {{ selectedRows.length === 1 ? 'command' : 'commands' }}</Button>
          </template>
          <Button v-else type="button" size="sm" :disabled="pushing" data-testid="plugin-push-done" @click="emit('update:open', false)">Done</Button>
        </DialogFooter>
      </div>
    </DialogScrollContent>
  </Dialog>
</template>
