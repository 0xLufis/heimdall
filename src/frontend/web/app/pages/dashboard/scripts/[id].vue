<script setup lang="ts">
/**
 * One Lua script on its own page: /dashboard/scripts/<id>.
 * What the script is and when it runs: trigger, state, who it runs as and which access grants it
 * holds, its schedule with the next and last run, the run history and the source (read-only). Editing, test runs and the schedule editor stay in the
 * workbench (/dashboard/scripts?script=<id>), which this page links to.
 *
 * Data: `/api/v1/lua/scripts` (the scripts the caller may see), the script's schedule and runs
 * (`useLuaSchedules`); a finished run (hub `LuaScriptRunFinished`) refreshes the schedule.
 */
import { enumLabel } from '~/utils/enumLabels'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { Code, Pencil, Play, RefreshCw } from 'lucide-vue-next'
import { toast } from 'vue-sonner'
import { Button } from '~/components/ui/button'
import PageHeader from '~/components/common/PageHeader.vue'
import PageSection from '~/components/common/PageSection.vue'
import PageState from '~/components/common/PageState.vue'
import DetailLayout from '~/components/common/DetailLayout.vue'
import PropertyList, { type PropertyItem } from '~/components/common/PropertyList.vue'
import StatusBadge, { type StatusTone } from '~/components/common/StatusBadge.vue'
import SkeletonPage from '~/components/skeletons/SkeletonPage.vue'
import LuaRunHistory from '~/components/lua/LuaRunHistory.vue'
import LuaRunAsNote from '~/components/lua/LuaRunAsNote.vue'
import LuaAccessGrantsPanel from '~/components/lua/LuaAccessGrantsPanel.vue'
import { buildEntityLink } from '~/utils/entityLinks'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { useLuaSchedules } from '~/composables/useLuaSchedules'
import { useAuthSession } from '~/composables/useAuthSession'
import { describeCron, describeInterval, formatInZone } from '~/utils/lua/cronSchedule'
import { roleSatisfies } from '~/utils/roles'
import { isRunRefused, runAsSummary, runRefusalReason } from '~/utils/lua/access'
import { formatDateTime } from '~/utils/dateFormat'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'
import type { LuaSchedule, LuaScriptRecord } from '~/types/lua'

definePageMeta({ layout: 'shadcn-dashboard' })

const route = useRoute()
const scriptRef = computed(() => {
  const raw = route.params?.id
  return String(Array.isArray(raw) ? raw[0] : raw ?? '')
})

const scripts = ref<LuaScriptRecord[]>([])
const loadError = ref<{ kind: 'forbidden' | 'error'; message: string } | null>(null)
const script = computed(() => scripts.value.find(s => s.id === scriptRef.value) ?? null)
const { showSkeleton, track } = useInitialLoad(() => !!script.value)

usePageBreadcrumb(() => script.value?.name ?? '', { title: () => (script.value ? `${script.value.name} · Lua Automation` : 'Lua Automation') })

async function loadScripts() {
  try {
    scripts.value = (await $fetch<LuaScriptRecord[]>('/api/v1/lua/scripts')) || []
    loadError.value = null
  } catch (caught) {
    const status = asFetchError(caught)?.statusCode
    loadError.value = status === 401 || status === 403
      ? { kind: 'forbidden', message: '' }
      : { kind: 'error', message: fetchErrorMessage(caught, 'The scripts could not be loaded.') }
  }
}

// ── Schedule ────────────────────────────────────────────────────────────────
const api = useLuaSchedules()
const schedule = ref<LuaSchedule | null>(null)
const scheduleLoaded = ref(false)
const history = ref<InstanceType<typeof LuaRunHistory> | null>(null)

async function loadSchedule() {
  const id = script.value?.id
  if (!id) return
  try {
    const loaded = await api.getSchedule(id)
    if (script.value?.id === id) schedule.value = loaded
  } catch {
    if (script.value?.id === id) schedule.value = null
  } finally {
    scheduleLoaded.value = true
  }
}

const scheduleState = computed<{ label: string; tone: StatusTone }>(() => {
  const s = schedule.value
  if (!s || !s.configured) return { label: 'No schedule', tone: 'neutral' }
  if (!s.scriptActive) return { label: 'Script disabled', tone: 'neutral' }
  if (!s.scriptScheduled) return { label: 'Trigger is not Scheduled', tone: 'warn' }
  if (!s.enabled) return { label: 'Paused', tone: 'warn' }
  if (s.running) return { label: 'Running', tone: 'info' }
  if (!s.nextRunAt) return { label: 'Finished', tone: 'neutral' }
  return { label: 'Active', tone: 'ok' }
})

const scheduleFacts = computed<PropertyItem[]>(() => {
  const s = schedule.value
  if (!s || !s.configured) return []
  const who = runAsSummary(s)
  return [
    { key: 'when', label: 'Runs', value: s.kind === 'Interval' ? describeInterval(s.intervalSeconds) : (describeCron(s.cronExpression) ?? s.cronExpression), hint: s.timeZone },
    { key: 'next', label: 'Next run', value: s.nextRunAt ? formatInZone(s.nextRunAt, s.timeZone) : '' },
    { key: 'last', label: 'Last run', value: s.lastRunAt ? formatDateTime(s.lastRunAt) : 'Never', hint: s.lastRunAt ? s.lastRunStatus : null },
    { key: 'runAs', label: 'Scheduled runs as', value: who.label, to: who.userId ? buildEntityLink('user', who.userId) : null, hint: who.kind === 'system' ? 'the script shipped with Heimdall' : null },
    { key: 'timeout', label: 'Timeout', value: `${s.timeoutSeconds} s` },
    { key: 'stations', label: 'Target stations', value: s.targetStationIds?.length ? `${s.targetStationIds.length}` : 'All in scope' },
    { key: 'groups', label: 'Target machine groups', value: s.targetMachineGroupIds?.length ? `${s.targetMachineGroupIds.length}` : '', hidden: !s.targetMachineGroupIds?.length },
    { key: 'changed', label: 'Changed', value: s.updatedAt ? formatDateTime(s.updatedAt) : '', hint: s.updatedBy }
  ]
})

const { userRole } = useAuthSession()
const canRun = computed(() => roleSatisfies(userRole.value, 'EngineeringAdministration'))
const running = ref(false)
async function runNow() {
  if (!script.value) return
  running.value = true
  try {
    const run = await api.runNow(script.value.id)
    toast.success(`Run ${run.status?.toLowerCase?.() ?? 'started'}.`)
    await Promise.all([loadSchedule(), loadScripts()])
    history.value?.reload?.()
  } catch (err) {
    toast.error(fetchErrorMessage(err, 'The script could not be run.'))
  } finally {
    running.value = false
  }
}

const words = (value: unknown) => enumLabel(value, '')
const lines = computed(() => (script.value?.code ?? '').split('\n'))

const facts = computed<PropertyItem[]>(() => {
  const s = script.value
  if (!s) return []
  const who = runAsSummary(s)
  return [
    { key: 'trigger', label: 'Trigger', value: words(s.triggerType) },
    { key: 'state', label: 'State', value: s.isActive ? 'Enabled' : 'Disabled' },
    { key: 'runAs', label: 'Runs as', value: who.label, to: who.userId ? buildEntityLink('user', who.userId) : null, hint: who.kind === 'system' ? 'shipped with Heimdall; saving makes it run as the editor' : null },
    { key: 'last', label: 'Last executed', value: s.lastExecutedAt ? formatDateTime(s.lastExecutedAt) : 'Never', hint: s.lastExecutedAt ? (s.lastExecutionSuccess ? 'succeeded' : 'failed') : null },
    { key: 'created', label: 'Created', value: formatDateTime(s.createdAt), hint: s.createdBy },
    { key: 'updated', label: 'Updated', value: formatDateTime(s.updatedAt) },
    { key: 'organisation', label: 'Organisation', value: s.organizationId || 'Global (platform-owned)' },
    { key: 'id', label: 'Record id', value: s.id, mono: true }
  ]
})

const refreshing = ref(false)
async function refresh() {
  refreshing.value = true
  try {
    await loadScripts()
    await loadSchedule()
    history.value?.reload?.()
  } finally {
    refreshing.value = false
  }
}

watch(() => script.value?.id, (id, previous) => {
  if (!id || id === previous) return
  schedule.value = null
  scheduleLoaded.value = false
  void loadSchedule()
})

let unsubscribe: (() => void) | null = null
onMounted(() => {
  void track(loadScripts())
  unsubscribe = api.onRunFinished?.(() => { void loadSchedule() }) ?? null
})
onBeforeUnmount(() => unsubscribe?.())
</script>

<template>
  <div class="pb-12" data-testid="script-page">
    <SkeletonPage v-if="showSkeleton" variant="detail" label="Loading the script…" />
    <PageState v-else-if="loadError && !script" :kind="loadError.kind" entity="script" :message="loadError.message" back-to="/dashboard/scripts" back-label="Lua Automation" @retry="refresh" />
    <PageState v-else-if="!script" kind="not-found" entity="script" :reference="scriptRef" back-to="/dashboard/scripts" back-label="Lua Automation" />

    <div v-else class="space-y-6">
      <PageHeader :title="script.name" :icon="Code" back-to="/dashboard/scripts" back-label="Lua Automation" test-id="script-title">
        <template #status>
          <StatusBadge :tone="script.isActive ? 'ok' : 'neutral'" :label="script.isActive ? 'Enabled' : 'Disabled'" data-testid="script-state" />
          <StatusBadge v-if="script.lastExecutedAt && script.lastExecutionSuccess === false" tone="bad" :label="isRunRefused(script.lastExecutionError) ? 'Last run refused' : 'Last run failed'" />
          <StatusBadge v-if="script.runAsIsSystem" tone="info" label="Runs as System" data-testid="script-runs-as-system" />
          <StatusBadge v-else-if="!script.runAsUserId" tone="warn" label="No run-as user" data-testid="script-no-run-as" />
        </template>
        <template #meta>
          <span>{{ words(script.triggerType) }}</span>
          <span v-if="script.description">{{ script.description }}</span>
        </template>
        <template #actions>
          <Button as-child size="sm" class="h-8 gap-1.5">
            <NuxtLink :to="{ path: '/dashboard/scripts', query: { script: script.id } }" data-testid="script-edit"><Pencil class="size-3.5" />Edit in workbench</NuxtLink>
          </Button>
          <Button v-if="schedule?.configured" size="sm" variant="outline" class="h-8 gap-1.5 cursor-pointer" :disabled="!canRun || running" data-testid="script-run" @click="runNow">
            <Play class="size-3.5" />{{ running ? 'Running…' : 'Run now' }}
          </Button>
          <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" aria-label="Refresh" @click="refresh">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" />
          </Button>
        </template>
      </PageHeader>

      <p v-if="script.lastExecutionError" class="text-sm rounded-md border border-rose-600/40 bg-rose-500/10 text-rose-800 dark:text-rose-300 px-3 py-2 break-words" data-testid="script-last-error">
        <template v-if="isRunRefused(script.lastExecutionError)"><span class="font-medium">Run refused:</span> {{ runRefusalReason(script.lastExecutionError) }}</template>
        <template v-else>Last error: {{ script.lastExecutionError }}</template>
      </p>

      <DetailLayout>
        <PageSection title="Schedule" data-testid="script-schedule">
          <template #actions><StatusBadge :tone="scheduleState.tone" :label="scheduleState.label" /></template>
          <p v-if="!scheduleLoaded" class="text-sm text-muted-foreground" role="status">Loading the schedule…</p>
          <PropertyList v-else-if="scheduleFacts.length" :items="scheduleFacts" hide-empty />
          <p v-else class="text-sm text-muted-foreground">
            {{ script.triggerType === 'Scheduled' ? 'No schedule is set yet. Give the script one in the workbench.' : `This script runs on its trigger (${words(script.triggerType)}), not on a schedule.` }}
          </p>
        </PageSection>

        <PageSection title="Run-as identity and access" data-testid="script-access">
          <template #actions>
            <NuxtLink to="/dashboard/scripts/access-requests" class="text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">All access requests</NuxtLink>
          </template>
          <div class="space-y-4">
            <LuaRunAsNote :run-as-user-id="script.runAsUserId" :run-as-user-name="script.runAsUserName" :run-as-is-system="script.runAsIsSystem" />
            <LuaAccessGrantsPanel :script="script" :can-request="canRun" />
          </div>
        </PageSection>

        <!-- The run history carries its own heading and refresh. -->
        <PageSection>
          <LuaRunHistory ref="history" :script-id="script.id" />
        </PageSection>

        <PageSection title="Source" :count="`${lines.length} lines`" description="Read-only. Edit and test it in the workbench." flush>
          <pre class="max-h-[32rem] overflow-auto px-4 py-3 text-xs leading-5 font-mono" data-testid="script-source" tabindex="0"><code>{{ script.code }}</code></pre>
        </PageSection>

        <template #rail>
          <PageSection title="Script" plain :level="3">
            <PropertyList :items="facts" hide-empty dense data-testid="script-facts" />
          </PageSection>
        </template>
      </DetailLayout>
    </div>
  </div>
</template>
