<script setup lang="ts">
import { countLabel } from '~/utils/plural'
import { formatDateTime } from '~/utils/dateFormat'
import { NativeSelect } from '~/components/ui/native-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { computed, onMounted, ref } from 'vue'
import { toast } from 'vue-sonner'
import { Plug, Plus, RefreshCw, Trash2, KeyRound, FlaskConical, Copy, Pencil, X, CheckCircle2, AlertTriangle } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import SkeletonPageHeader from '~/components/skeletons/SkeletonPageHeader.vue'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { fetchErrorMessage } from '~/utils/fetchError'
import {
  GENERIC_TRACKER_PRESETS,
  providerLabel,
  trackerConnectionsApi,
  type ConnectionInput,
  type TaskTrackerConnection
} from '~/utils/taskTracking'

/**
 * Integrations: connections to external task trackers (Jira Cloud / Data Center, generic REST
 * trackers such as GitHub, GitLab or Azure DevOps). Linked tasks of these trackers gate the closing of
 * maintenance tickets; statuses arrive by webhook or by polling. Tokens are write-only; the webhook
 * secret is shown once when generated. Changes need functional-settings rights (backend policy).
 */
definePageMeta({
  layout: 'shadcn-dashboard'
})

interface Form {
  id: string | null
  provider: 'jira' | 'generic'
  name: string
  enabled: boolean
  baseUrl: string
  deployment: 'cloud' | 'datacenter'
  username: string
  apiToken: string
  defaultProjectKey: string
  defaultIssueType: string
  settingsJson: string
  autoCloseTickets: boolean
  pollIntervalSeconds: number
  webhooksEnabled: boolean
}

const blankForm = (): Form => ({
  id: null, provider: 'jira', name: '', enabled: true, baseUrl: '', deployment: 'cloud', username: '', apiToken: '',
  defaultProjectKey: '', defaultIssueType: 'Task', settingsJson: '', autoCloseTickets: true, pollIntervalSeconds: 300, webhooksEnabled: false
})

// In the script rather than inline: vue-tsc 3 mangles a "//" inside a template expression (it emits "/*" and a
// stray "*/"), which ends the narrowing of `form` for the rest of the form block.
const BASE_URL_PLACEHOLDER: Record<Form['provider'], string> = {
  jira: 'https://your-site.atlassian.net',
  generic: 'https://api.example.com'
}

const connections = ref<TaskTrackerConnection[]>([])
const loading = ref(false)
const loadError = ref<string | null>(null)
const form = ref<Form | null>(null)
const saving = ref(false)
/** The server's refusal of the last save (e.g. an internal address), kept in the form until the next attempt. */
const saveError = ref<string | null>(null)
const revealedSecret = ref<{ id: string; secret: string } | null>(null)
const testKey = ref<Record<string, string>>({})
const testResult = ref<Record<string, { success: boolean; message: string }>>({})

const { showSkeleton, track: trackInitialLoad } = useInitialLoad(() => connections.value.length > 0)

const origin = computed(() => window.location.origin)
const webhookUrl = (c: TaskTrackerConnection) => `${origin.value}/api/integrations/task-trackers/webhooks/${c.id}`

async function load() {
  loading.value = true
  loadError.value = null
  try {
    connections.value = await trackerConnectionsApi.list()
  } catch (err) {
    loadError.value = fetchErrorMessage(err, 'The connections could not be loaded.')
  } finally {
    loading.value = false
  }
}

onMounted(() => trackInitialLoad(load()))

function startCreate() {
  saveError.value = null
  form.value = blankForm()
}

function startEdit(c: TaskTrackerConnection) {
  saveError.value = null
  form.value = {
    id: c.id, provider: c.provider, name: c.name, enabled: c.enabled, baseUrl: c.baseUrl ?? '', deployment: c.deployment ?? 'cloud',
    username: c.username ?? '', apiToken: '', defaultProjectKey: c.defaultProjectKey ?? '', defaultIssueType: c.defaultIssueType ?? '',
    settingsJson: c.settingsJson ?? '', autoCloseTickets: c.autoCloseTickets, pollIntervalSeconds: c.pollIntervalSeconds, webhooksEnabled: c.webhooksEnabled
  }
}

function applyPreset(id: string) {
  const preset = GENERIC_TRACKER_PRESETS.find(p => p.id === id)
  if (!preset || !form.value) return
  form.value.settingsJson = JSON.stringify(preset.settings, null, 2)
  if (!form.value.name) form.value.name = preset.label
  if (!form.value.baseUrl) form.value.baseUrl = preset.baseUrlHint
}

async function save() {
  const f = form.value
  if (!f) return
  const body: ConnectionInput = {
    name: f.name.trim(),
    enabled: f.enabled,
    baseUrl: f.baseUrl.trim(),
    username: f.username.trim(),
    defaultProjectKey: f.defaultProjectKey.trim(),
    defaultIssueType: f.defaultIssueType.trim(),
    settingsJson: f.provider === 'generic' ? f.settingsJson : undefined,
    autoCloseTickets: f.autoCloseTickets,
    pollIntervalSeconds: Number(f.pollIntervalSeconds) || 300,
    webhooksEnabled: f.webhooksEnabled
  }
  if (f.provider === 'jira') body.deployment = f.deployment
  // An empty token field on edit keeps the stored token.
  if (f.apiToken || !f.id) body.apiToken = f.apiToken || undefined
  saving.value = true
  saveError.value = null
  try {
    if (f.id) {
      const updated = await trackerConnectionsApi.update(f.id, body)
      connections.value = connections.value.map(c => (c.id === updated.id ? updated : c))
      toast.success('Connection saved.')
    } else {
      const created = await trackerConnectionsApi.create({ ...body, provider: f.provider })
      connections.value = [...connections.value, created.connection]
      revealedSecret.value = { id: created.connection.id, secret: created.webhookSecret }
      toast.success('Connection created. Copy the webhook secret now: it is shown only once.')
    }
    form.value = null
  } catch (err) {
    saveError.value = fetchErrorMessage(err, 'The connection could not be saved.')
    toast.error(saveError.value)
  } finally {
    saving.value = false
  }
}

async function remove(c: TaskTrackerConnection) {
  try {
    await trackerConnectionsApi.remove(c.id)
    connections.value = connections.value.filter(x => x.id !== c.id)
    toast.success(`${c.name} deleted.`)
  } catch (err) {
    toast.error(fetchErrorMessage(err, 'The connection could not be deleted.'))
  }
}

async function test(c: TaskTrackerConnection) {
  try {
    testResult.value = { ...testResult.value, [c.id]: await trackerConnectionsApi.test(c.id, testKey.value[c.id]?.trim() || undefined) }
  } catch (err) {
    testResult.value = { ...testResult.value, [c.id]: { success: false, message: fetchErrorMessage(err, 'The test failed.') } }
  }
}

async function rotate(c: TaskTrackerConnection) {
  try {
    const result = await trackerConnectionsApi.rotateSecret(c.id)
    revealedSecret.value = { id: c.id, secret: result.secret }
    toast.success('New webhook secret generated; the old one no longer works.')
  } catch (err) {
    toast.error(fetchErrorMessage(err, 'The secret could not be rotated.'))
  }
}

async function copy(text: string) {
  try {
    await navigator.clipboard.writeText(text)
    toast.success('Copied.')
  } catch {
    toast.error('Copy failed; select the text instead.')
  }
}

function when(value: string | null) {
  return value ? formatDateTime(value) : 'never'
}
</script>

<template>
  <div class="space-y-6 pb-12">
    <template v-if="showSkeleton">
      <SkeletonPageHeader :actions="2" />
      <SkeletonCardGrid :count="2" grid-class="grid-cols-1 xl:grid-cols-2" card-class="h-64" />
    </template>
    <template v-else>
      <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 border-b border-border pb-5">
        <div>
          <h1 class="text-2xl font-semibold tracking-tight text-foreground flex items-center gap-3">
            <Plug class="h-6 w-6 shrink-0 text-muted-foreground" />
            <span>Integrations</span>
          </h1>
          <p class="text-sm text-muted-foreground mt-1">
            Task trackers whose issues can be linked to maintenance tickets. A Resolved ticket closes once its blocking tasks are done.
            The built-in <NuxtLink to="/dashboard/tasks" class="text-primary hover:underline">task board</NuxtLink> needs no connection.
          </p>
        </div>
        <div class="flex items-center gap-2">
          <Button variant="outline" size="sm" class="h-8 gap-1.5 text-xs" :disabled="loading" @click="load">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': loading }" /> Refresh
          </Button>
          <Button size="sm" class="h-8 gap-1.5 text-xs" data-testid="integration-new" @click="startCreate">
            <Plus class="size-3.5" /> Add connection
          </Button>
        </div>
      </div>

      <p v-if="loadError" class="text-sm text-rose-600 dark:text-rose-400">{{ loadError }}</p>

      <div
        v-if="revealedSecret"
        class="rounded-lg border border-amber-500/40 bg-amber-500/10 p-4 space-y-2 text-sm"
        data-testid="integration-secret"
      >
        <div class="flex items-center justify-between">
          <span class="font-semibold text-amber-800 dark:text-amber-300 flex items-center gap-1.5"><KeyRound class="size-4" /> Webhook secret (shown once)</span>
          <Button variant="ghost" size="sm" class="h-6 w-6 p-0" aria-label="Dismiss" @click="revealedSecret = null"><X class="size-3.5" /></Button>
        </div>
        <div class="flex items-center gap-2">
          <code class="font-mono text-xs break-all flex-1">{{ revealedSecret.secret }}</code>
          <Button variant="outline" size="sm" class="h-7 gap-1 text-xs" @click="copy(revealedSecret.secret)"><Copy class="size-3" /> Copy</Button>
        </div>
        <p class="text-xs text-muted-foreground">
          Jira Cloud: enter it as the webhook secret (signed deliveries). Jira Data Center and trackers without signing:
          append <code>?secret=&lt;secret&gt;</code> to the webhook URL or send it in <code>X-Heimdall-Webhook-Token</code>.
        </p>
      </div>

      <!-- Create / edit form -->
      <div v-if="form" class="rounded-lg border border-border bg-card p-4 space-y-3 max-w-4xl" data-testid="integration-form">
        <div class="flex items-center justify-between">
          <h2 class="text-sm font-bold">{{ form.id ? `Edit ${form.name}` : 'New connection' }}</h2>
          <Button variant="ghost" size="sm" class="h-6 w-6 p-0" aria-label="Cancel" @click="form = null"><X class="size-3.5" /></Button>
        </div>
        <div class="grid grid-cols-1 md:grid-cols-3 gap-2 text-xs">
          <div class="space-y-1">
            <span class="text-muted-foreground">Provider</span>
            <SegmentedControl
              v-model="form.provider"
              :disabled="!!form.id"
              aria-label="Provider"
              :options="[{ value: 'jira', label: 'Jira' }, { value: 'generic', label: 'Generic REST tracker' }]"
              block
            />
          </div>
          <label class="space-y-1">
            <span class="text-muted-foreground">Name</span>
            <Input v-model="form.name" class="h-8 text-xs" placeholder="Plant Jira" />
          </label>
          <label class="space-y-1">
            <span class="text-muted-foreground">Base URL</span>
            <Input v-model="form.baseUrl" class="h-8 text-xs" :placeholder="BASE_URL_PLACEHOLDER[form.provider]" />
            <span class="block text-2xs text-muted-foreground">
              Loopback, link-local and private addresses are refused; an on-premise tracker on a private network needs the
              deployment to list that network (<code>TaskTrackers:AllowedPrivateNetworks</code>).
            </span>
          </label>
          <template v-if="form.provider === 'jira'">
            <div class="space-y-1">
              <span class="text-muted-foreground">Deployment</span>
              <SegmentedControl
                v-model="form.deployment"
                aria-label="Deployment"
                :options="[{ value: 'cloud', label: 'Jira Cloud (API token)' }, { value: 'datacenter', label: 'Data Center / Server (PAT)' }]"
                block
              />
            </div>
            <label class="space-y-1">
              <span class="text-muted-foreground">{{ form.deployment === 'cloud' ? 'Account e-mail' : 'User name (optional, with password)' }}</span>
              <Input v-model="form.username" class="h-8 text-xs" />
            </label>
          </template>
          <label v-else class="space-y-1">
            <span class="text-muted-foreground">User name (Basic auth only)</span>
            <Input v-model="form.username" class="h-8 text-xs" />
          </label>
          <label class="space-y-1">
            <span class="text-muted-foreground">{{ form.provider === 'jira' ? (form.deployment === 'cloud' ? 'API token' : 'Personal access token') : 'Token' }}</span>
            <Input v-model="form.apiToken" type="password" autocomplete="new-password" class="h-8 text-xs" :placeholder="form.id ? 'unchanged' : ''" />
          </label>
          <template v-if="form.provider === 'jira'">
            <label class="space-y-1">
              <span class="text-muted-foreground">Project key for new issues</span>
              <Input v-model="form.defaultProjectKey" class="h-8 text-xs" placeholder="MAINT" />
            </label>
            <label class="space-y-1">
              <span class="text-muted-foreground">Issue type</span>
              <Input v-model="form.defaultIssueType" class="h-8 text-xs" placeholder="Task" />
            </label>
          </template>
          <label class="space-y-1">
            <span class="text-muted-foreground">Poll interval (seconds)</span>
            <Input v-model.number="form.pollIntervalSeconds" type="number" min="60" max="86400" class="h-8 text-xs" />
          </label>
        </div>
        <div v-if="form.provider === 'generic'" class="space-y-1 text-xs">
          <div class="flex items-center gap-2">
            <span class="text-muted-foreground">Settings (JSON)</span>
            <NativeSelect
              aria-label="Preset"
              @change="applyPreset(($event.target as HTMLSelectElement).value)"
              size="sm"
              block
            >
              <option value="">Preset…</option>
              <option v-for="p in GENERIC_TRACKER_PRESETS" :key="p.id" :value="p.id">{{ p.label }}</option>
            </NativeSelect>
          </div>
          <textarea
            v-model="form.settingsJson"
            rows="8"
            spellcheck="false"
            class="w-full rounded-lg border border-border bg-background px-2.5 py-1.5 font-mono text-2xs"
            placeholder="{&quot;statusUrlTemplate&quot;: &quot;{baseUrl}/issues/{key}&quot;, &quot;statusPath&quot;: &quot;state&quot;, &quot;doneValues&quot;: [&quot;closed&quot;]}"
          />
        </div>
        <div class="flex flex-wrap gap-4 text-xs">
          <label class="flex items-center gap-1.5"><input v-model="form.enabled" type="checkbox"> Enabled</label>
          <label class="flex items-center gap-1.5"><input v-model="form.webhooksEnabled" type="checkbox"> Receive webhooks</label>
          <label class="flex items-center gap-1.5"><input v-model="form.autoCloseTickets" type="checkbox"> Close Resolved tickets automatically when their tasks are done</label>
        </div>
        <p v-if="saveError" class="flex items-start gap-1.5 text-xs text-rose-600 dark:text-rose-400" role="alert" data-testid="integration-save-error">
          <AlertTriangle class="size-3.5 mt-0.5 shrink-0" aria-hidden="true" />
          {{ saveError }}
        </p>
        <div class="flex justify-end gap-2">
          <Button variant="ghost" size="sm" class="h-7 text-xs" @click="form = null">Cancel</Button>
          <Button size="sm" class="h-7 text-xs" :disabled="saving || !form.name.trim()" data-testid="integration-save" @click="save">Save</Button>
        </div>
      </div>

      <p v-if="!loading && !loadError && connections.length === 0 && !form" class="text-sm text-muted-foreground">
        No tracker connections yet. Native tasks on the task board work without one.
      </p>

      <div class="grid grid-cols-1 xl:grid-cols-2 gap-4">
        <article
          v-for="c in connections"
          :key="c.id"
          class="rounded-lg border border-border bg-card p-4 space-y-3 text-xs"
          :data-testid="`integration-${c.id}`"
        >
          <header class="flex items-start justify-between gap-2">
            <div>
              <h2 class="text-sm font-bold text-foreground flex items-center gap-2">
                {{ c.name }}
                <span class="text-2xs font-semibold px-1.5 py-0.5 rounded border border-border text-muted-foreground">
                  {{ providerLabel(c.provider) }}{{ c.provider === 'jira' ? ` ${c.deployment === 'datacenter' ? 'Data Center' : 'Cloud'}` : '' }}
                </span>
                <span v-if="!c.enabled" class="text-2xs font-semibold px-1.5 py-0.5 rounded border border-border text-muted-foreground">Disabled</span>
              </h2>
              <p class="text-muted-foreground break-all">{{ c.baseUrl || 'URL templates in settings' }}</p>
            </div>
            <div class="flex gap-1">
              <Button variant="ghost" size="sm" class="h-7 w-7 p-0" title="Edit" @click="startEdit(c)"><Pencil class="size-3.5" /></Button>
              <Button
                variant="ghost" size="sm" class="h-7 w-7 p-0"
                :disabled="c.linkCount > 0"
                :title="c.linkCount > 0 ? 'Tickets still link tasks through this connection; disable it instead' : 'Delete'"
                @click="remove(c)"
              ><Trash2 class="size-3.5" /></Button>
            </div>
          </header>

          <dl class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
            <dt class="text-muted-foreground">Credentials</dt>
            <dd>{{ c.hasApiToken ? 'Token stored' : 'No token' }}{{ c.username ? ` (${c.username})` : '' }}</dd>
            <dt class="text-muted-foreground">Linked tasks</dt>
            <dd>{{ c.linkCount }}</dd>
            <dt class="text-muted-foreground">Auto-close</dt>
            <dd>{{ c.autoCloseTickets ? 'On' : 'Off' }}</dd>
            <dt class="text-muted-foreground">Polling</dt>
            <dd>every {{ c.pollIntervalSeconds }} s{{ c.webhooksEnabled ? ' (at most every 30 min with webhooks)' : '' }}; last {{ when(c.lastPolledAt) }}</dd>
            <dt class="text-muted-foreground">Webhooks</dt>
            <dd>{{ c.webhooksEnabled ? `On, last delivery ${when(c.lastWebhookAt)}` : 'Off' }}</dd>
          </dl>

          <p v-if="c.lastError" class="flex items-start gap-1.5 text-amber-800 dark:text-amber-400">
            <AlertTriangle class="size-3.5 shrink-0 mt-0.5" />
            <span>{{ c.lastError }} ({{ countLabel(c.consecutiveFailures, 'failure') }} in a row, next try {{ when(c.nextPollAt) }})</span>
          </p>

          <div v-if="c.webhooksEnabled" class="space-y-1">
            <span class="text-muted-foreground">Webhook URL</span>
            <div class="flex items-center gap-2">
              <code class="font-mono text-2xs break-all flex-1">{{ webhookUrl(c) }}</code>
              <Button variant="outline" size="sm" class="h-6 px-2 text-2xs gap-1" @click="copy(webhookUrl(c))"><Copy class="size-3" /></Button>
              <Button variant="outline" size="sm" class="h-6 px-2 text-2xs gap-1" title="Generate a new secret" @click="rotate(c)"><KeyRound class="size-3" /> New secret</Button>
            </div>
          </div>

          <div class="flex items-center gap-2 pt-1 border-t border-border">
            <Input v-model="testKey[c.id]" placeholder="Issue key to read (optional)" class="h-7 text-xs flex-1" />
            <Button variant="outline" size="sm" class="h-7 text-xs gap-1" @click="test(c)"><FlaskConical class="size-3.5" /> Test</Button>
          </div>
          <p
            v-if="testResult[c.id]"
            class="flex items-center gap-1.5"
            :class="testResult[c.id]!.success ? 'text-emerald-700 dark:text-emerald-400' : 'text-rose-600 dark:text-rose-400'"
          >
            <CheckCircle2 v-if="testResult[c.id]!.success" class="size-3.5" />
            <AlertTriangle v-else class="size-3.5" />
            {{ testResult[c.id]!.message }}
          </p>
        </article>
      </div>
    </template>
  </div>
</template>
