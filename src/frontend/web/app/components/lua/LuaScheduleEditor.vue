<script setup lang="ts">
import { NativeSelect } from '~/components/ui/native-select'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Badge } from '@/components/ui/badge'
import { Skeleton } from '@/components/ui/skeleton'
import { useLuaSchedules } from '~/composables/useLuaSchedules'
import type { LuaMissedRunPolicy, LuaSchedule, LuaScheduleDefinition, LuaScheduleKind, LuaScriptRun } from '~/types/lua'
import {
  WEEKDAY_NAMES,
  browserTimeZone,
  buildCron,
  cronError,
  describeCron,
  describeInterval,
  formatInZone,
  presetFromCron,
  type CronPreset,
  type CronPresetKind
} from '~/utils/lua/cronSchedule'
import { timeZoneLabel, timeZoneSelectOptions } from '~/utils/timeZones'
import LuaRunAsNote from '~/components/lua/LuaRunAsNote.vue'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import { useConfirmDialog } from '~/composables/useConfirmDialog'
import { CalendarClockIcon, PauseIcon, PlayIcon, SaveIcon, ZapIcon, AlertTriangleIcon, Loader2Icon } from 'lucide-vue-next'

/**
 * Schedule of a `Scheduled` Lua script: cron presets or a custom expression (with a readable description), or a
 * fixed interval; IANA time zone; optional window; missed-run policy, time budget and targets; the next five runs
 * as the backend computes them; pause / resume and run now.
 */
const props = defineProps<{
  scriptId: string | null
  /** Engineering administrators change schedules; others see them read-only. */
  canEdit: boolean
  /** A global script seen by a tenant: read-only. */
  readOnly?: boolean
  stations?: Array<{ id: string; label: string }>
}>()

const emit = defineEmits<{
  (e: 'saved', schedule: LuaSchedule): void
  (e: 'ran', run: LuaScriptRun): void
}>()

const api = useLuaSchedules()

const loaded = ref<LuaSchedule | null>(null)
const loading = ref(false)
const saving = ref(false)
const running = ref(false)
const message = ref<{ ok: boolean; text: string } | null>(null)

const kind = ref<LuaScheduleKind>('Cron')
const preset = ref<CronPreset>(presetFromCron('0 * * * *'))
const customExpression = ref('0 * * * *')
const intervalValue = ref(15)
const intervalUnit = ref<'minutes' | 'hours' | 'days'>('minutes')
const timeZone = ref('UTC')
const startsAt = ref('')
const endsAt = ref('')
const enabled = ref(true)
const missedRunPolicy = ref<LuaMissedRunPolicy>('Skip')
const timeoutSeconds = ref(30)
const targetStationIds = ref<string[]>([])
const targetGroupsText = ref('')

const editable = computed(() => props.canEdit && !props.readOnly)
const zones = computed(() => timeZoneSelectOptions(timeZone.value))
// The zone a schedule without its own gets: the script's organisation's (the backend names it).
const defaultZone = computed(() => loaded.value?.defaultTimeZone || 'UTC')
const myZone = browserTimeZone()

const UNIT_SECONDS = { minutes: 60, hours: 3600, days: 86400 } as const

const cronExpression = computed(() => (preset.value.kind === 'custom' ? customExpression.value.trim() : buildCron(preset.value)))
const intervalSeconds = computed(() => Math.round(Number(intervalValue.value) * UNIT_SECONDS[intervalUnit.value]))
const localError = computed(() => (kind.value === 'Cron' ? cronError(cronExpression.value) : intervalSeconds.value < 60 ? 'The interval must be at least one minute.' : null))
const description = computed(() => (kind.value === 'Cron' ? describeCron(cronExpression.value) : describeInterval(intervalSeconds.value)))

/** `<input type="datetime-local">` value (viewer's local time) <-> ISO instant. */
const toLocalInput = (iso?: string | null) => {
  if (!iso) return ''
  const d = new Date(iso)
  if (Number.isNaN(d.getTime())) return ''
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`
}
const fromLocalInput = (value: string) => (value ? new Date(value).toISOString() : null)

const definition = computed<LuaScheduleDefinition>(() => ({
  kind: kind.value,
  cronExpression: kind.value === 'Cron' ? cronExpression.value : null,
  intervalSeconds: kind.value === 'Interval' ? intervalSeconds.value : null,
  timeZone: timeZone.value,
  startsAt: fromLocalInput(startsAt.value),
  endsAt: fromLocalInput(endsAt.value)
}))

function applySchedule(schedule: LuaSchedule) {
  loaded.value = schedule
  kind.value = schedule.kind
  const p = presetFromCron(schedule.cronExpression ?? '0 * * * *')
  preset.value = p
  customExpression.value = schedule.cronExpression ?? '0 * * * *'
  const seconds = schedule.intervalSeconds ?? 900
  intervalUnit.value = seconds % 86400 === 0 ? 'days' : seconds % 3600 === 0 ? 'hours' : 'minutes'
  intervalValue.value = seconds / UNIT_SECONDS[intervalUnit.value]
  // A script without a schedule (or a schedule without a zone) starts from its organisation's zone.
  timeZone.value = (schedule.configured && schedule.timeZone) || schedule.defaultTimeZone || schedule.timeZone || 'UTC'
  startsAt.value = toLocalInput(schedule.startsAt)
  endsAt.value = toLocalInput(schedule.endsAt)
  enabled.value = schedule.enabled
  missedRunPolicy.value = schedule.missedRunPolicy
  timeoutSeconds.value = schedule.timeoutSeconds
  targetStationIds.value = [...schedule.targetStationIds]
  targetGroupsText.value = schedule.targetMachineGroupIds.join(', ')
}

async function load() {
  message.value = null
  loaded.value = null
  if (!props.scriptId) return
  loading.value = true
  try {
    applySchedule(await api.getSchedule(props.scriptId))
  } catch {
    message.value = { ok: false, text: api.error.value ?? 'Failed to load the schedule' }
  } finally {
    loading.value = false
  }
}
watch(() => props.scriptId, load, { immediate: true })

// Next runs, computed by the backend (same library and zone database as the runner), debounced while typing.
const nextRuns = ref<string[]>([])
const previewError = ref<string | null>(null)
const previewing = ref(false)
let previewTimer: ReturnType<typeof setTimeout> | null = null
let previewSeq = 0
watch(definition, (value) => {
  if (previewTimer) clearTimeout(previewTimer)
  if (localError.value) {
    nextRuns.value = []
    previewError.value = localError.value
    return
  }
  previewTimer = setTimeout(async () => {
    const seq = ++previewSeq
    previewing.value = true
    const { preview, error } = await api.preview(value, 5)
    if (seq !== previewSeq) return
    previewing.value = false
    nextRuns.value = preview?.nextRuns ?? []
    previewError.value = error ?? null
  }, 350)
}, { immediate: true, deep: true })
onBeforeUnmount(() => { if (previewTimer) clearTimeout(previewTimer) })

function setPresetKind(next: CronPresetKind) {
  if (next === 'custom') customExpression.value = cronExpression.value
  preset.value = { ...preset.value, kind: next }
}

function toggleWeekday(day: number) {
  const days = new Set(preset.value.weekdays)
  if (days.has(day)) days.delete(day)
  else days.add(day)
  preset.value = { ...preset.value, weekdays: [...days] }
}

const timeOfDay = computed({
  get: () => `${String(preset.value.hour).padStart(2, '0')}:${String(preset.value.minute).padStart(2, '0')}`,
  set: (value: string) => {
    const [h, m] = value.split(':').map(Number)
    preset.value = { ...preset.value, hour: h ?? 0, minute: m ?? 0 }
  }
})

function toggleStation(id: string) {
  targetStationIds.value = targetStationIds.value.includes(id)
    ? targetStationIds.value.filter(s => s !== id)
    : [...targetStationIds.value, id]
}

async function save() {
  if (!props.scriptId || localError.value) return
  saving.value = true
  message.value = null
  try {
    const saved = await api.saveSchedule(props.scriptId, {
      ...definition.value,
      enabled: enabled.value,
      missedRunPolicy: missedRunPolicy.value,
      timeoutSeconds: Number(timeoutSeconds.value),
      targetStationIds: targetStationIds.value,
      targetMachineGroupIds: targetGroupsText.value.split(',').map(s => s.trim()).filter(Boolean)
    })
    applySchedule(saved)
    message.value = { ok: true, text: 'Schedule saved.' }
    emit('saved', saved)
  } catch {
    message.value = { ok: false, text: api.error.value ?? 'Failed to save the schedule' }
  } finally {
    saving.value = false
  }
}

async function togglePaused() {
  if (!props.scriptId || !loaded.value?.configured) {
    enabled.value = !enabled.value
    return
  }
  try {
    const saved = await api.setPaused(props.scriptId, enabled.value)
    applySchedule(saved)
    emit('saved', saved)
  } catch {
    message.value = { ok: false, text: api.error.value ?? 'Failed to change the schedule' }
  }
}

const confirmDialog = useConfirmDialog()

async function runNow() {
  if (!props.scriptId) return
  if (!(await confirmDialog.ask({ title: 'Run this script now, for real?', description: 'Its writes are applied to plant data.', confirmLabel: 'Run now', variant: 'default' }))) return
  running.value = true
  message.value = null
  try {
    const run = await api.runNow(props.scriptId)
    message.value = { ok: run.status === 'Succeeded', text: `Run ${run.status.toLowerCase()} in ${run.durationMs} ms.` }
    emit('ran', run)
  } catch {
    message.value = { ok: false, text: api.error.value ?? 'Failed to run the script' }
  } finally {
    running.value = false
  }
}

const statusNote = computed(() => {
  const s = loaded.value
  if (!s) return null
  if (!s.scriptActive) return 'The script is disabled: the schedule does not run until it is active again.'
  if (!s.scriptScheduled) return 'Save the script with trigger "Scheduled" for the schedule to run.'
  return null
})

defineExpose({ reload: load })
</script>

<template>
  <div class="space-y-4 p-4" data-testid="lua-schedule-editor">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <div class="flex items-center gap-2">
        <CalendarClockIcon class="h-4 w-4 text-primary" />
        <span class="text-sm font-semibold">Schedule</span>
        <Badge v-if="loaded?.configured" :variant="enabled ? 'default' : 'secondary'" class="text-2xs" data-testid="schedule-state">
          {{ enabled ? 'Active' : 'Paused' }}
        </Badge>
        <Badge v-else variant="outline" class="text-2xs">Not saved yet</Badge>
        <Badge v-if="loaded?.running" variant="outline" class="text-2xs gap-1"><Loader2Icon class="h-3 w-3 animate-spin" />Running</Badge>
      </div>
      <div class="flex items-center gap-2">
        <Button v-if="editable" size="sm" variant="outline" class="h-8 gap-1.5 text-xs" data-testid="schedule-pause-toggle" @click="togglePaused">
          <component :is="enabled ? PauseIcon : PlayIcon" class="h-3.5 w-3.5" />
          {{ enabled ? 'Pause' : 'Resume' }}
        </Button>
        <Button size="sm" variant="outline" class="h-8 gap-1.5 text-xs text-amber-600" :disabled="!scriptId || running" data-testid="schedule-run-now" @click="runNow">
          <Loader2Icon v-if="running" class="h-3.5 w-3.5 animate-spin" />
          <ZapIcon v-else class="h-3.5 w-3.5" />
          Run now
        </Button>
        <Button v-if="editable" size="sm" class="h-8 gap-1.5 text-xs" :disabled="!scriptId || saving || !!localError" data-testid="schedule-save" @click="save">
          <SaveIcon class="h-3.5 w-3.5" />
          Save schedule
        </Button>
      </div>
    </div>

    <p v-if="!scriptId" class="text-xs text-muted-foreground">Save the script first; then give it a schedule here.</p>
    <div v-else-if="loading" class="grid gap-4 md:grid-cols-2" data-testid="schedule-skeleton">
      <div class="space-y-2"><Skeleton class="h-7 w-48" /><Skeleton class="h-8 w-full" /><Skeleton class="h-4 w-40" /><Skeleton class="h-8 w-full" /></div>
      <div class="space-y-2"><Skeleton class="h-8 w-full" /><Skeleton class="h-8 w-full" /><Skeleton class="h-16 w-full" /></div>
    </div>

    <template v-else>
      <div v-if="statusNote" class="flex items-center gap-2 rounded-md border border-amber-500/30 bg-amber-500/10 p-2 text-xs text-amber-600">
        <AlertTriangleIcon class="h-3.5 w-3.5 shrink-0" />{{ statusNote }}
      </div>

      <!-- Who scheduled runs execute as: the schedule's last editor, else the script's run-as user. -->
      <LuaRunAsNote
        :run-as-user-id="loaded?.runAsUserId"
        :run-as-user-name="loaded?.runAsUserName"
        :run-as-is-system="loaded?.runAsIsSystem"
        subject="schedule"
        compact
        data-testid="schedule-run-as"
      />

      <fieldset :disabled="!editable" class="grid gap-4 md:grid-cols-2">
        <!-- When -->
        <div class="space-y-2">
          <div class="flex gap-1 text-xs" role="radiogroup" aria-label="Schedule kind">
            <button
              v-for="k in (['Cron', 'Interval'] as const)"
              :key="k"
              type="button"
              class="rounded px-2 py-1"
              :class="kind === k ? 'bg-primary text-primary-foreground' : 'bg-muted text-muted-foreground'"
              :aria-pressed="kind === k"
              @click="kind = k"
            >{{ k === 'Cron' ? 'Calendar (cron)' : 'Fixed interval' }}</button>
          </div>

          <template v-if="kind === 'Cron'">
            <NativeSelect
              :model-value="preset.kind"
              aria-label="Preset"
              data-testid="cron-preset"
              @change="setPresetKind(($event.target as HTMLSelectElement).value as CronPresetKind)"
              size="sm"
              block
            >
              <option value="minutes">Every N minutes</option>
              <option value="hourly">Hourly</option>
              <option value="daily">Daily at…</option>
              <option value="weekly">Weekly on…</option>
              <option value="monthly">Monthly on day…</option>
              <option value="custom">Custom expression</option>
            </NativeSelect>

            <div v-if="preset.kind === 'minutes'" class="flex items-center gap-2 text-xs">
              Every
              <Input v-model.number="preset.everyMinutes" type="number" min="1" max="59" class="h-8 w-20 text-xs" aria-label="Minutes" />
              minutes
            </div>
            <div v-else-if="preset.kind === 'hourly'" class="flex items-center gap-2 text-xs">
              At minute
              <Input v-model.number="preset.minute" type="number" min="0" max="59" class="h-8 w-20 text-xs" aria-label="Minute past the hour" />
              of every hour
            </div>
            <div v-else-if="preset.kind !== 'custom'" class="space-y-2 text-xs">
              <div v-if="preset.kind === 'weekly'" class="flex flex-wrap gap-1" aria-label="Days of week">
                <button
                  v-for="(day, index) in WEEKDAY_NAMES"
                  :key="day"
                  type="button"
                  class="rounded px-1.5 py-0.5"
                  :class="preset.weekdays.includes(index) ? 'bg-primary text-primary-foreground' : 'bg-muted text-muted-foreground'"
                  :aria-pressed="preset.weekdays.includes(index)"
                  @click="toggleWeekday(index)"
                >{{ day.slice(0, 3) }}</button>
              </div>
              <div v-if="preset.kind === 'monthly'" class="flex items-center gap-2">
                On day
                <Input v-model.number="preset.dayOfMonth" type="number" min="1" max="31" class="h-8 w-20 text-xs" aria-label="Day of month" />
              </div>
              <div class="flex items-center gap-2">
                At
                <Input v-model="timeOfDay" type="time" class="h-8 w-28 text-xs" aria-label="Time of day" />
              </div>
            </div>

            <Input
              v-if="preset.kind === 'custom'"
              v-model="customExpression"
              class="h-8 font-mono text-xs"
              placeholder="*/5 * * * *"
              aria-label="Cron expression"
              data-testid="cron-expression"
            />
            <p v-else class="font-mono text-2xs text-muted-foreground" data-testid="cron-expression-preview">{{ cronExpression }}</p>
          </template>

          <div v-else class="flex items-center gap-2 text-xs">
            Every
            <Input v-model.number="intervalValue" type="number" min="1" class="h-8 w-24 text-xs" aria-label="Interval" />
            <SegmentedControl
              v-model="intervalUnit"
              aria-label="Interval unit"
              :options="[{ value: 'minutes', label: 'minutes' }, { value: 'hours', label: 'hours' }, { value: 'days', label: 'days' }]"
            />
          </div>

          <p class="text-xs" :class="localError ? 'text-red-500' : 'text-foreground'" data-testid="schedule-description">
            {{ localError ?? description }}
          </p>

          <div class="flex items-center gap-2 text-xs">
            <label class="shrink-0 text-muted-foreground" for="lua-schedule-tz">Time zone</label>
            <SearchableSelect
              id="lua-schedule-tz"
              v-model="timeZone"
              data-testid="schedule-timezone"
              :options="zones"
              size="sm"
              class="min-w-0 flex-1"
            />
            <button v-if="timeZone !== myZone && editable" type="button" class="shrink-0 text-xs text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground" @click="timeZone = myZone">Use mine</button>
          </div>
          <p class="text-xs text-muted-foreground" data-testid="schedule-default-zone">
            <template v-if="timeZone === defaultZone">This is the organisation's time zone, {{ timeZoneLabel(defaultZone) }}.</template>
            <template v-else>
              The organisation's time zone is {{ timeZoneLabel(defaultZone) }}.
              <button v-if="editable" type="button" class="text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground" @click="timeZone = defaultZone">Use it</button>
            </template>
          </p>

          <div class="grid grid-cols-2 gap-2 text-xs">
            <label class="space-y-1">
              <span class="text-muted-foreground">Not before (optional)</span>
              <Input v-model="startsAt" type="datetime-local" class="h-8 text-xs" />
            </label>
            <label class="space-y-1">
              <span class="text-muted-foreground">Not after (optional)</span>
              <Input v-model="endsAt" type="datetime-local" class="h-8 text-xs" />
            </label>
          </div>
        </div>

        <!-- How -->
        <div class="space-y-3 text-xs">
          <div class="flex items-center justify-between gap-2">
            <span class="text-muted-foreground">Missed runs (backend down, script disabled)</span>
            <SegmentedControl
              v-model="missedRunPolicy"
              data-testid="schedule-missed-policy"
              aria-label="Missed runs"
              :options="[{ value: 'Skip', label: 'Skip them' }, { value: 'RunOnce', label: 'Run once on catch-up' }]"
              block
            />
          </div>
          <label class="flex items-center justify-between gap-2">
            <span class="text-muted-foreground">Time limit per run (seconds)</span>
            <Input v-model.number="timeoutSeconds" type="number" min="1" :max="loaded?.maxTimeoutSeconds ?? 300" class="h-8 w-24 text-xs" />
          </label>
          <div class="space-y-1">
            <span class="text-muted-foreground">Target stations (<code>context_target_station_ids</code>)</span>
            <div class="flex max-h-24 flex-wrap gap-1 overflow-y-auto rounded-md border border-border/60 p-1.5">
              <button
                v-for="s in stations ?? []"
                :key="s.id"
                type="button"
                class="rounded px-1.5 py-0.5"
                :class="targetStationIds.includes(s.id) ? 'bg-primary text-primary-foreground' : 'bg-muted text-muted-foreground'"
                :aria-pressed="targetStationIds.includes(s.id)"
                @click="toggleStation(s.id)"
              >{{ s.label }}</button>
              <span v-if="!stations?.length" class="text-muted-foreground/70">No stations loaded</span>
            </div>
          </div>
          <label class="block space-y-1">
            <span class="text-muted-foreground">Target machine group ids, comma separated (<code>context_target_machine_group_ids</code>)</span>
            <Input v-model="targetGroupsText" class="h-8 text-xs" placeholder="line-1, packaging" />
          </label>
        </div>
      </fieldset>

      <div class="rounded-md border border-border/60 bg-muted/20 p-3" data-testid="schedule-next-runs">
        <div class="mb-1 flex items-center justify-between text-xs font-medium">
          <span>Next runs ({{ timeZone }})</span>
          <Loader2Icon v-if="previewing" class="h-3 w-3 animate-spin text-muted-foreground" />
        </div>
        <p v-if="previewError" class="text-xs text-red-500" data-testid="schedule-preview-error">{{ previewError }}</p>
        <ol v-else-if="nextRuns.length" class="space-y-0.5 font-mono text-2xs text-muted-foreground">
          <li v-for="run in nextRuns" :key="run">{{ formatInZone(run, timeZone) }}</li>
        </ol>
        <p v-else class="text-xs text-muted-foreground">No upcoming run in this window.</p>
      </div>

      <p v-if="loaded?.configured" class="text-2xs text-muted-foreground">
        <template v-if="loaded.nextRunAt">Next run {{ formatInZone(loaded.nextRunAt, loaded.timeZone) }}. </template>
        <template v-if="loaded.lastRunAt">Last run {{ formatInZone(loaded.lastRunAt, loaded.timeZone) }} ({{ loaded.lastRunStatus }}).</template>
      </p>
    </template>

    <p v-if="message" class="text-xs" :class="message.ok ? 'text-emerald-500' : 'text-red-500'" role="status">{{ message.text }}</p>
    <ConfirmActionDialog v-bind="confirmDialog.props.value" @confirm="confirmDialog.confirm" @update:open="confirmDialog.setOpen" />
  </div>
</template>
