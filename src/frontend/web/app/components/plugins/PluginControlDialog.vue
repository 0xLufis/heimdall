<script setup lang="ts">
/**
 * One control command for one plugin on one client PC: start / stop / restart / roll back (a confirmation) or
 * configure (a form from the plugin's configuration schema when the registered manifest is known, else a JSON
 * editor). After it is queued the dialog follows the command as the plugin push does: queued, delivered, then the
 * outcome the agent reported (done / failed with its reason), or expired.
 *
 * Secret values: nothing is pre-filled (the server does not know the effective configuration, and the agent answers
 * secrets as `***`); a secret field is a password input and is sent only when typed in; nothing typed is shown back.
 *
 * Data: `POST /api/clients/{id}/plugin-control` (EndpointConfigManagement), `GET /api/clients/{id}/commands`.
 */
import { apiV1 } from '~/utils/apiV1'
import { computed, ref, watch } from 'vue'
import { RefreshCw } from 'lucide-vue-next'
import { Dialog, DialogDescription, DialogFooter, DialogHeader, DialogScrollContent, DialogTitle } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { NativeSelect } from '~/components/ui/native-select'
import StatusBadge from '~/components/common/StatusBadge.vue'
import { fetchErrorMessage } from '~/utils/fetchError'
import { organizationlessRefusalMessage } from '~/utils/organizationlessControl'
import { formatDateTime } from '~/utils/dateFormat'
import { controllerPath } from '~/utils/entityLinks'
import type { ReportedPlugin } from '~/utils/agentPlugins'
import { agentOutcomeDetail, deliveryOf, type AgentCommandRow, type PushDelivery } from '~/utils/pluginPush'
import {
  CONTROL_DELIVERY_INFO, PLUGIN_OPERATION_LABELS, commandOfControl, configurationFromForm, parseConfigurationJson, schemaFields,
  type PluginConfigurationSchema, type PluginControlBody, type PluginControlOperation
} from '~/utils/pluginControl'

const props = defineProps<{
  open: boolean
  clientPcId: string
  clientPcName: string
  /** Null: no organisation; undefined: not known. */
  organizationId?: string | null
  plugin: ReportedPlugin | null
  operation: PluginControlOperation | null
  /** The configuration schema of the registered manifest; null when it is not known (built-in or not readable). */
  schema?: PluginConfigurationSchema | null
}>()
const emit = defineEmits<{ 'update:open': [value: boolean]; queued: [] }>()

type Step = 'ask' | 'result'
const step = ref<Step>('ask')

const label = computed(() => props.operation ? PLUGIN_OPERATION_LABELS[props.operation] : '')
const pluginName = computed(() => props.plugin?.name || props.plugin?.pluginId || '')

// ── configure ───────────────────────────────────────────────────────────────
const fields = computed(() => schemaFields(props.schema))
const values = ref<Record<string, string | number>>({})
const cleared = ref<Set<string>>(new Set())
const enabledChoice = ref<'' | 'true' | 'false'>('')
const jsonText = ref('')
const formProblems = ref<string[]>([])

function toggleClear(name: string, on: boolean) {
  const next = new Set(cleared.value)
  if (on) next.add(name); else next.delete(name)
  cleared.value = next
}

/** The body of the request, or the problems that keep it from being sent. */
function buildBody(): PluginControlBody | null {
  const plugin = props.plugin
  const operation = props.operation
  if (!plugin || !operation) return null
  if (operation !== 'configure') return { pluginId: plugin.pluginId, operation }
  const problems: string[] = []
  let configuration: Record<string, unknown> = {}
  if (fields.value) {
    const built = configurationFromForm(fields.value, values.value, cleared.value)
    configuration = built.configuration
    problems.push(...built.problems)
  } else {
    const parsed = parseConfigurationJson(jsonText.value)
    if ('error' in parsed) problems.push(parsed.error)
    else configuration = parsed.configuration
  }
  const body: PluginControlBody = { pluginId: plugin.pluginId, operation }
  if (enabledChoice.value) body.enabled = enabledChoice.value === 'true'
  if (Object.keys(configuration).length) body.configuration = configuration
  if (!problems.length && body.enabled === undefined && !body.configuration) problems.push('Nothing to change: switch the plugin on or off, or enter at least one value.')
  formProblems.value = problems
  return problems.length ? null : body
}

// ── result ──────────────────────────────────────────────────────────────────
const delivery = ref<PushDelivery>('sending')
const error = ref('')
const sentAt = ref(0)
const command = ref<AgentCommandRow | null>(null)
const refreshing = ref(false)
const lastChecked = ref<Date | null>(null)

async function send() {
  const body = buildBody()
  if (!body) return
  step.value = 'result'
  delivery.value = 'sending'
  error.value = ''
  command.value = null
  sentAt.value = Date.now()
  try {
    await $fetch(`/api/clients/${encodeURIComponent(props.clientPcId)}/plugin-control`, { method: 'POST', body })
    delivery.value = 'queued'
    emit('queued')
  } catch (caught) {
    delivery.value = 'not-queued'
    error.value = organizationlessRefusalMessage(caught, props.organizationId) ?? fetchErrorMessage(caught, 'The server did not queue the command.')
    return
  }
  // Nothing typed stays in the dialog once it is sent.
  values.value = {}
  jsonText.value = ''
  await refresh()
}

async function refresh() {
  if (!props.plugin || !props.operation || delivery.value === 'not-queued' || delivery.value === 'sending') return
  refreshing.value = true
  try {
    const res = await apiV1<{ items: AgentCommandRow[] }>(`AgentCommand/${encodeURIComponent(props.clientPcId)}`, { query: { status: 'all', limit: 50 } })
    const found = commandOfControl(res?.items, sentAt.value, props.plugin.pluginId, props.operation)
    if (found || !command.value) {
      command.value = found
      delivery.value = deliveryOf(found)
    }
    lastChecked.value = new Date()
  } catch {
    // The list is a second look; the answer already said "queued".
  } finally {
    refreshing.value = false
  }
}

watch(() => [props.open, props.plugin?.pluginId, props.operation] as const, ([open]) => {
  if (!open) return
  step.value = 'ask'
  values.value = {}
  cleared.value = new Set()
  enabledChoice.value = ''
  jsonText.value = ''
  formProblems.value = []
  delivery.value = 'sending'
  error.value = ''
  command.value = null
  lastChecked.value = null
}, { immediate: true })

const question = computed(() => {
  const p = props.plugin
  switch (props.operation) {
    case 'start': return `Start ${pluginName.value} on ${props.clientPcName}?`
    case 'stop': return `Stop ${pluginName.value} on ${props.clientPcName}? A stopped service plugin starts again when the agent restarts while it is enabled; switch it off under Configure to keep it off.`
    case 'restart': return `Restart ${pluginName.value} on ${props.clientPcName}?`
    case 'rollback': return `Roll ${pluginName.value} on ${props.clientPcName} back from ${p?.version || 'the current version'} to ${p?.previousVersion}? The agent swaps the two versions: ${p?.version || 'the current one'} becomes the version kept for a rollback.`
    default: return ''
  }
})
const inputType = (type: string) => (type === 'integer' || type === 'number' ? 'number' : 'text')
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogScrollContent class="sm:max-w-xl">
      <div v-if="plugin && operation" class="contents" data-testid="plugin-control-dialog" :data-step="step" :data-operation="operation">
        <DialogHeader>
          <DialogTitle>{{ label }} {{ pluginName }}</DialogTitle>
          <DialogDescription>
            The server queues a signed control command for {{ clientPcName }}. The agent fetches it with its next report and reports the outcome.
          </DialogDescription>
        </DialogHeader>

        <div v-if="step === 'ask'" class="space-y-3 text-[13px]">
          <p v-if="operation !== 'configure'" data-testid="plugin-control-question">{{ question }}</p>
          <template v-else>
            <div class="space-y-1">
              <label for="plugin-control-enabled" class="text-xs font-semibold text-muted-foreground">Enabled</label>
              <NativeSelect id="plugin-control-enabled" v-model="enabledChoice" size="md" block aria-label="Enabled" data-testid="plugin-control-enabled">
                <option value="">Leave as it is ({{ plugin.enabled ? 'on' : 'off' }})</option>
                <option value="true">On</option>
                <option value="false">Off</option>
              </NativeSelect>
            </div>

            <div v-if="fields" class="space-y-3" data-testid="plugin-control-form">
              <p class="text-xs text-muted-foreground">
                Only the values you enter are sent; the others stay as the agent has them. The current values are not shown: the server does not keep them, and secret values are never shown.
              </p>
              <div v-for="field in fields" :key="field.name" class="space-y-1">
                <label :for="`plugin-control-field-${field.name}`" class="flex flex-wrap items-baseline gap-x-2 text-xs font-semibold text-muted-foreground">
                  <span class="font-mono text-foreground">{{ field.name }}</span>
                  <span>{{ field.type }}{{ field.required ? ', required' : '' }}{{ field.secret ? ', secret' : '' }}</span>
                </label>
                <NativeSelect
                  v-if="field.type === 'boolean' || field.options.length"
                  :id="`plugin-control-field-${field.name}`"
                  v-model="values[field.name]"
                  size="md"
                  block
                  :disabled="cleared.has(field.name)"
                  :aria-label="field.name"
                  :data-testid="`plugin-control-field-${field.name}`"
                >
                  <option value="">Leave as it is</option>
                  <template v-if="field.type === 'boolean'">
                    <option value="true">Yes</option>
                    <option value="false">No</option>
                  </template>
                  <option v-for="o in field.options" v-else :key="o" :value="o">{{ o }}</option>
                </NativeSelect>
                <Input
                  v-else
                  :id="`plugin-control-field-${field.name}`"
                  v-model="values[field.name]"
                  :type="field.secret ? 'password' : inputType(field.type)"
                  :autocomplete="field.secret ? 'new-password' : 'off'"
                  :placeholder="field.secret ? 'Leave empty to keep the secret' : (field.defaultText ? `Default: ${field.defaultText}` : (field.type === 'array' ? 'Comma separated' : ''))"
                  :min="field.minimum ?? undefined"
                  :max="field.maximum ?? undefined"
                  :disabled="cleared.has(field.name)"
                  class="h-9 text-sm bg-background"
                  :data-testid="`plugin-control-field-${field.name}`"
                />
                <p v-if="field.description" class="text-xs text-muted-foreground">{{ field.description }}</p>
                <label class="flex items-center gap-2 text-xs text-muted-foreground">
                  <input type="checkbox" class="size-3.5 accent-primary" :checked="cleared.has(field.name)" @change="toggleClear(field.name, ($event.target as HTMLInputElement).checked)">
                  Remove the value (the default applies)
                </label>
              </div>
            </div>

            <div v-else class="space-y-1" data-testid="plugin-control-json">
              <label for="plugin-control-json" class="text-xs font-semibold text-muted-foreground">Configuration values (JSON object)</label>
              <textarea
                id="plugin-control-json"
                v-model="jsonText"
                rows="6"
                spellcheck="false"
                placeholder="{ &quot;sampleRateHz&quot;: 2000 }"
                class="w-full rounded-md border border-border bg-background px-3 py-2 text-xs font-mono text-foreground focus:outline-none focus:ring-1 focus:ring-ring"
              />
              <p class="text-xs text-muted-foreground">
                The plugin's configuration schema is not available here (a built-in plugin, or a registered plugin you may not read), so the agent checks the values against it. Only the names you enter change; <span class="font-mono">null</span> removes a value. The current values are not shown.
              </p>
            </div>

            <ul v-if="formProblems.length" class="list-disc pl-5 text-xs text-rose-700 dark:text-rose-300" role="alert" data-testid="plugin-control-problems">
              <li v-for="p in formProblems" :key="p">{{ p }}</li>
            </ul>
          </template>
        </div>

        <div v-else class="space-y-2 text-[13px]" data-testid="plugin-control-result" :data-delivery="delivery">
          <div class="flex flex-wrap items-center justify-between gap-2">
            <span class="flex flex-wrap items-center gap-2">
              <StatusBadge :tone="CONTROL_DELIVERY_INFO[delivery].tone" :label="CONTROL_DELIVERY_INFO[delivery].label" />
              <span v-if="lastChecked" class="text-xs text-muted-foreground">checked {{ formatDateTime(lastChecked, true) }}</span>
            </span>
            <Button v-if="delivery !== 'not-queued' && delivery !== 'sending'" type="button" size="sm" variant="outline" class="h-8 gap-1.5" :disabled="refreshing" data-testid="plugin-control-refresh" @click="refresh">
              <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" />Check again
            </Button>
          </div>
          <p class="text-xs text-muted-foreground" data-testid="plugin-control-detail">
            <template v-if="delivery === 'not-queued'">{{ error }}</template>
            <template v-else>
              {{ CONTROL_DELIVERY_INFO[delivery].meaning }}
              <template v-if="agentOutcomeDetail(command)">{{ ` ${agentOutcomeDetail(command)}` }}</template>
            </template>
          </p>
          <p v-if="delivery !== 'not-queued' && delivery !== 'sending'" class="text-xs text-muted-foreground">
            Matched by time: the first "{{ operation }}" command for this plugin queued since you sent it.
            <NuxtLink :to="controllerPath(clientPcId, 'commands')" class="text-link underline decoration-link/40 underline-offset-2 hover:decoration-link">All commands</NuxtLink>
          </p>
        </div>

        <DialogFooter>
          <template v-if="step === 'ask'">
            <Button type="button" variant="ghost" size="sm" @click="emit('update:open', false)">Cancel</Button>
            <Button type="button" size="sm" :variant="operation === 'rollback' || operation === 'stop' ? 'destructive' : 'default'" data-testid="plugin-control-send" @click="send">
              {{ operation === 'configure' ? 'Queue the change' : `Queue: ${label.toLowerCase()}` }}
            </Button>
          </template>
          <Button v-else type="button" size="sm" :disabled="delivery === 'sending'" data-testid="plugin-control-done" @click="emit('update:open', false)">Done</Button>
        </DialogFooter>
      </div>
    </DialogScrollContent>
  </Dialog>
</template>
