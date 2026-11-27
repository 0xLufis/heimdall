<script setup lang="ts">
import { NativeSelect } from '~/components/ui/native-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { priorityOptions, severityOptions } from '~/utils/levelOptions'
import { computed, onMounted, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { Link2, Plus, RefreshCw, Trash2, ExternalLink, Lock, LockOpen, ListChecks } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { fetchErrorMessage } from '~/utils/fetchError'
import { useAuthSession } from '~/composables/useAuthSession'
import {
  closureGate,
  closureGateLiftRefusal,
  providerLabel,
  statusCategoryClass,
  statusCategoryLabel,
  supportsTaskLinks,
  taskLinksApi,
  trackerConnectionsApi,
  type TaskPriority,
  type TaskSeverity,
  type TaskTrackerConnection,
  type TicketTaskLink
} from '~/utils/taskTracking'
import { TASK_PRIORITIES } from '~/utils/taskBoardView'
import { useAppI18n } from '~/composables/useAppI18n'

/**
 * "Linked tasks" of a maintenance ticket: native board tasks, Jira issues and generic tracker issues
 * with their status, add by key / URL, create a new task from the ticket, refresh, unlink and the
 * "blocks closure" toggle. Emits the closure gate (`gate`), so the ticket's Close action can be
 * disabled with the reason before the backend answers 409; `ticket-changed` when a refresh
 * auto-closed the ticket.
 */
const props = defineProps<{
  ticketId: string
  ticketStatus?: string
  /** The ticket's priority: a new board task inherits it unless another one is picked. */
  ticketPriority?: string
  /** Hide the add / create controls (read-only views). */
  readonly?: boolean
}>()

const emit = defineEmits<{
  gate: [state: { canClose: boolean; reason: string | null }]
  'ticket-changed': [status: string]
}>()

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()
const priorityChoices = () => [{ value: '', label: t('tickets.links.inherited', { priority: tEnum('tickets.priority', inheritedPriority.value) }) }, ...priorityOptions(undefined, v => tEnum('tickets.priority', v))]
const severityChoices = () => [
  { value: '', label: t('tickets.links.default') },
  ...severityOptions().map(o => ({ ...o, label: tEnum('tickets.taskSeverity', o.value), title: tEnum('tickets.taskSeverityHint', o.value) }))
]

// Unblocking or unlinking a blocking task that is not done needs DelegationManagement (403 otherwise).
const { userRole } = useAuthSession()
const liftRefusal = (link: TicketTaskLink): string | null => closureGateLiftRefusal(link, userRole.value)

const links = ref<TicketTaskLink[]>([])
const connections = ref<TaskTrackerConnection[]>([])
const loading = ref(false)
const busy = ref(false)
const loadError = ref<string | null>(null)
const mode = ref<'none' | 'link' | 'create'>('none')
/** '' = native task board, otherwise a connection id. */
const target = ref('')
const keyOrUrl = ref('')
const newTitle = ref('')
const blocksClosure = ref(true)
/** '' = inherit (priority: the ticket's; severity: Critical for a line stop, else Moderate). */
const newPriority = ref<'' | TaskPriority>('')
const newSeverity = ref<'' | TaskSeverity>('')
const inheritedPriority = computed(() =>
  (TASK_PRIORITIES as readonly string[]).find(p => p.toLowerCase() === (props.ticketPriority ?? '').toLowerCase()) ?? 'Medium')

const supported = computed(() => supportsTaskLinks(props.ticketId))
const gate = computed(() => closureGate(links.value))
const targetConnection = computed(() => connections.value.find(c => c.id === target.value) ?? null)
const canCreateInTarget = computed(() => !targetConnection.value || targetConnection.value.provider === 'jira')
const enabledConnections = computed(() => connections.value.filter(c => c.enabled))

watch(gate, value => emit('gate', value), { immediate: true })

async function load() {
  if (!supported.value) return
  loading.value = true
  loadError.value = null
  try {
    const result = await taskLinksApi.list(props.ticketId)
    links.value = result.links
  } catch (err) {
    loadError.value = fetchErrorMessage(err, t('tickets.links.loadFailed'))
  } finally {
    loading.value = false
  }
}

async function loadConnections() {
  try {
    connections.value = await trackerConnectionsApi.list()
  } catch {
    connections.value = []
  }
}

onMounted(() => {
  load()
  if (!props.readonly) loadConnections()
})
watch(() => props.ticketId, () => { links.value = []; load() })
// A status change elsewhere (SignalR, another tab) may come from a task: reload the links.
watch(() => props.ticketStatus, (now, before) => { if (before && now !== before) load() })

async function run(action: () => Promise<unknown>, success?: string) {
  busy.value = true
  try {
    await action()
    if (success) toast.success(success)
  } catch (err) {
    toast.error(fetchErrorMessage(err, t('tickets.links.changeFailed')))
  } finally {
    busy.value = false
  }
}

function openMode(next: 'link' | 'create') {
  mode.value = mode.value === next ? 'none' : next
  keyOrUrl.value = ''
  newTitle.value = ''
  newPriority.value = ''
  newSeverity.value = ''
  blocksClosure.value = true
}

async function submitLink() {
  if (!keyOrUrl.value.trim()) return
  await run(async () => {
    const link = await taskLinksApi.add(props.ticketId, {
      keyOrUrl: keyOrUrl.value.trim(),
      connectionId: target.value || null,
      provider: target.value ? undefined : 'heimdall',
      blocksClosure: blocksClosure.value
    })
    links.value = [...links.value, link]
    mode.value = 'none'
  }, t('tickets.links.linked'))
}

async function submitCreate() {
  await run(async () => {
    const link = await taskLinksApi.create(props.ticketId, {
      title: newTitle.value.trim() || undefined,
      connectionId: target.value || null,
      provider: target.value ? undefined : 'heimdall',
      blocksClosure: blocksClosure.value,
      ...(!target.value && newPriority.value ? { priority: newPriority.value } : {}),
      ...(!target.value && newSeverity.value ? { severity: newSeverity.value } : {})
    })
    links.value = [...links.value, link]
    mode.value = 'none'
  }, t('tickets.links.createdAndLinked'))
}

async function refreshAll() {
  await run(async () => {
    const result = await taskLinksApi.refresh(props.ticketId)
    links.value = result.links
    if (props.ticketStatus && result.ticketStatus !== props.ticketStatus) emit('ticket-changed', result.ticketStatus)
  })
}

async function toggleBlocking(link: TicketTaskLink) {
  await run(async () => {
    const updated = await taskLinksApi.setBlocking(props.ticketId, link.id, !link.blocksClosure)
    links.value = links.value.map(l => (l.id === link.id ? updated : l))
  })
}

async function unlink(link: TicketTaskLink) {
  await run(async () => {
    await taskLinksApi.remove(props.ticketId, link.id)
    links.value = links.value.filter(l => l.id !== link.id)
  }, t('tickets.links.unlinked', { key: link.externalKey }))
}

function sourceLabel(link: TicketTaskLink) {
  return link.connectionName || providerLabel(link.provider)
}

defineExpose({ reload: load, links, gate })
</script>

<template>
  <section class="p-3 bg-muted/20 border border-border rounded-lg space-y-2" data-testid="linked-tasks-panel">
    <div class="flex items-center justify-between gap-2">
      <span class="text-xs font-medium text-muted-foreground flex items-center gap-1.5">
        <ListChecks class="size-3.5" />
        {{ t('tickets.links.title') }}
        <span v-if="links.length" class="font-mono normal-case">({{ links.length }})</span>
      </span>
      <div v-if="supported" class="flex items-center gap-1">
        <Button
          variant="ghost" size="sm" class="h-6 px-2 text-xs gap-1"
          :disabled="busy || loading || links.length === 0"
          :title="t('tickets.links.refreshTitle')"
          data-testid="linked-tasks-refresh"
          @click="refreshAll"
        >
          <RefreshCw class="size-3" :class="{ 'animate-spin': busy || loading }" />
        </Button>
        <template v-if="!readonly">
          <Button variant="outline" size="sm" class="h-6 px-2 text-xs gap-1" :disabled="busy" data-testid="linked-tasks-link" @click="openMode('link')">
            <Link2 class="size-3" /> {{ t('tickets.links.link') }}
          </Button>
          <Button variant="outline" size="sm" class="h-6 px-2 text-xs gap-1" :disabled="busy" data-testid="linked-tasks-create" @click="openMode('create')">
            <Plus class="size-3" /> {{ t('tickets.links.new') }}
          </Button>
        </template>
      </div>
    </div>

    <p v-if="!supported" class="text-xs text-muted-foreground">{{ t('tickets.links.unsupported') }}</p>
    <p v-else-if="loadError" class="text-xs text-rose-600 dark:text-rose-400">{{ loadError }}</p>
    <p v-else-if="!loading && links.length === 0 && mode === 'none'" class="text-xs text-muted-foreground">
      {{ t('tickets.links.empty') }}
    </p>

    <!-- Add / create form -->
    <div v-if="mode !== 'none'" class="space-y-2 rounded-lg border border-border bg-background p-2" data-testid="linked-tasks-form">
      <div class="grid grid-cols-1 sm:grid-cols-2 gap-2">
        <NativeSelect
          v-model="target"
          :aria-label="t('tickets.links.tracker')"
          size="sm"
          block
        >
          <option value="">{{ t('tickets.links.heimdallBoard') }}</option>
          <option v-for="c in enabledConnections" :key="c.id" :value="c.id" :disabled="mode === 'create' && c.provider !== 'jira'">
            {{ c.name }} ({{ providerLabel(c.provider) }})
          </option>
        </NativeSelect>
        <Input
          v-if="mode === 'link'"
          v-model="keyOrUrl"
          :placeholder="target ? t('tickets.links.keyOrUrl') : t('tickets.links.taskKey')"
          class="h-7 text-xs"
          data-testid="linked-tasks-key"
          @keydown.enter="submitLink"
        />
        <Input
          v-else
          v-model="newTitle"
          :placeholder="t('tickets.links.newTitle')"
          class="h-7 text-xs"
          data-testid="linked-tasks-title"
          @keydown.enter="submitCreate"
        />
      </div>
      <div v-if="mode === 'create' && !target" class="space-y-1.5">
        <div class="flex items-center gap-2">
          <span class="w-14 shrink-0 text-xs text-muted-foreground">{{ t('tickets.links.priority') }}</span>
          <SegmentedControl
            v-model="newPriority"
            :aria-label="t('tickets.links.taskPriority')"
            data-testid="linked-tasks-priority"
            :options="priorityChoices()"
            size="sm"
            block
          />
        </div>
        <div class="flex items-center gap-2">
          <span class="w-14 shrink-0 text-xs text-muted-foreground">{{ t('tickets.links.severity') }}</span>
          <SegmentedControl
            v-model="newSeverity"
            :aria-label="t('tickets.links.taskSeverity')"
            :title="newSeverity ? tEnum('tickets.taskSeverityHint', newSeverity) : t('tickets.links.severityDefaultHint')"
            data-testid="linked-tasks-severity"
            :options="severityChoices()"
            size="sm"
            block
          />
        </div>
      </div>
      <div class="flex items-center justify-between gap-2">
        <label class="flex items-center gap-1.5 text-2xs text-muted-foreground">
          <input v-model="blocksClosure" type="checkbox" class="size-3.5">
          {{ t('tickets.links.blocksClosing') }}
        </label>
        <div class="flex gap-1">
          <Button variant="ghost" size="sm" class="h-6 px-2 text-xs" @click="mode = 'none'">{{ t('common.actions.cancel') }}</Button>
          <Button
            v-if="mode === 'link'"
            size="sm" class="h-6 px-2 text-xs"
            :disabled="busy || !keyOrUrl.trim()"
            data-testid="linked-tasks-submit"
            @click="submitLink"
          >{{ t('tickets.links.linkTask') }}</Button>
          <Button
            v-else
            size="sm" class="h-6 px-2 text-xs"
            :disabled="busy || !canCreateInTarget"
            data-testid="linked-tasks-submit"
            @click="submitCreate"
          >{{ t('tickets.links.createAndLink') }}</Button>
        </div>
      </div>
    </div>

    <!-- Links -->
    <ul v-if="links.length" class="space-y-1.5">
      <li
        v-for="link in links"
        :key="link.id"
        class="flex items-start gap-2 rounded-lg border border-border bg-background px-2 py-1.5"
        :data-testid="`linked-task-${link.externalKey}`"
      >
        <div class="min-w-0 flex-1">
          <div class="flex items-center gap-1.5 flex-wrap">
            <a
              v-if="link.url"
              :href="link.provider === 'heimdall' && link.externalKey ? `/dashboard/tasks/${encodeURIComponent(link.externalKey)}` : link.url"
              :target="link.provider === 'heimdall' ? undefined : '_blank'"
              rel="noopener noreferrer"
              class="font-mono text-xs font-semibold text-primary hover:underline inline-flex items-center gap-0.5"
            >
              {{ link.externalKey }}
              <ExternalLink v-if="link.provider !== 'heimdall'" class="size-3" />
            </a>
            <span v-else class="font-mono text-xs font-semibold">{{ link.externalKey }}</span>
            <span
              class="text-xs font-semibold px-1.5 py-0.5 rounded-md border"
              :class="statusCategoryClass(link.statusCategory)"
              :data-status-category="link.statusCategory"
            >{{ link.status || statusCategoryLabel(link.statusCategory) }}</span>
            <span class="text-2xs text-muted-foreground">{{ sourceLabel(link) }}</span>
          </div>
          <p v-if="link.title" class="text-xs text-foreground truncate" :title="link.title">{{ link.title }}</p>
          <p v-if="link.lastSyncError" class="text-xs text-amber-700 dark:text-amber-400 truncate" :title="link.lastSyncError">
            {{ link.lastSyncError }}
          </p>
        </div>
        <div class="flex items-center gap-0.5 shrink-0">
          <Button
            variant="ghost" size="sm" class="h-6 w-6 p-0"
            :disabled="busy || readonly || !!liftRefusal(link)"
            :title="liftRefusal(link) ?? (link.blocksClosure ? t('tickets.links.blockingTitle') : t('tickets.links.notBlockingTitle'))"
            :data-testid="`linked-task-blocking-${link.externalKey}`"
            @click="toggleBlocking(link)"
          >
            <Lock v-if="link.blocksClosure" class="size-3.5 text-amber-600" />
            <LockOpen v-else class="size-3.5 text-muted-foreground" />
          </Button>
          <Button
            v-if="!readonly"
            variant="ghost" size="sm" class="h-6 w-6 p-0"
            :disabled="busy || !!liftRefusal(link)"
            :title="liftRefusal(link) ?? t('tickets.links.unlinkTitle')"
            :data-testid="`linked-task-unlink-${link.externalKey}`"
            @click="unlink(link)"
          >
            <Trash2 class="size-3.5 text-muted-foreground" />
          </Button>
        </div>
      </li>
    </ul>

    <p
      v-if="!gate.canClose"
      class="text-xs text-amber-800 dark:text-amber-400 flex items-start gap-1"
      data-testid="linked-tasks-gate"
    >
      <Lock class="size-3 mt-0.5 shrink-0" />
      <span>{{ gate.reason }} {{ t('tickets.links.gateSuffix') }}</span>
    </p>
  </section>
</template>
