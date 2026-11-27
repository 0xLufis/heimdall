<script setup lang="ts">
import { NativeSelect } from '~/components/ui/native-select'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { computed, ref, watch } from 'vue'
import { BellRing, Hand, Users } from 'lucide-vue-next'
import {
  HANDOVER_MODES, KNOWN_ROLES, TARGET_KINDS,
  formatMinutes, handoverHint, handoverLabel, parseDuration, roleName,
  type EscalationCell, type EscalationDirectory, type HandoverMode, type MatrixIssue, type TargetKind
} from '~/utils/escalationMatrix'
import { useAppI18n } from '~/composables/useAppI18n'
import { localizedRoleLabel } from '~/utils/roleDisplay'

/**
 * Inline editor of one matrix cell (inside the grid's popover): enabled, threshold (minutes or "2h 30m"), target
 * (kind and the group / user / role / contact), handover. Every change is emitted at once; the grid validates.
 */
// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()
const props = defineProps<{
  cell: EscalationCell
  rowLabel: string
  levelLabel: string
  directory: EscalationDirectory | null
  errors?: MatrixIssue[]
  warnings?: MatrixIssue[]
  readonly?: boolean
}>()

const emit = defineEmits<{ update: [patch: Partial<EscalationCell>] }>()

const thresholdText = ref(String(props.cell.thresholdMinutes))
watch(() => props.cell.thresholdMinutes, (m) => {
  if (parseDuration(thresholdText.value) !== m) thresholdText.value = String(m)
})
const parsedThreshold = computed(() => parseDuration(thresholdText.value))

function commitThreshold() {
  const minutes = parsedThreshold.value
  if (minutes !== null && minutes !== props.cell.thresholdMinutes) emit('update', { thresholdMinutes: minutes })
}

const PRESETS = [5, 15, 30, 60, 120, 240, 480, 1440]

const kind = computed(() => props.cell.target?.kind as TargetKind)
const roles = computed(() => props.directory?.roles?.length ? props.directory.roles.map(r => r.id) : [...KNOWN_ROLES])

function setKind(next: string) {
  emit('update', { target: { kind: next, value: null, label: null } })
}

function pick(list: { id: string; name: string }[] | undefined, id: string) {
  const entry = list?.find(e => e.id === id)
  emit('update', { target: { kind: kind.value, value: id || null, label: entry?.name ?? null } })
}

/** The stored label stays the English role name (server data); the UI shows the role in the current language. */
function setRole(role: string) {
  emit('update', { target: { kind: 'Role', value: role || null, label: role ? roleName(role) : null } })
}

function setExternal(text: string) {
  emit('update', { target: { kind: 'External', value: text, label: text } })
}

const HANDOVER_ICONS = { Notification: BellRing, HandOff: Hand, ParallelWork: Users } as const
const inputClass = 'h-8 w-full rounded-md border border-input bg-background px-2 text-sm focus-visible:outline-2 focus-visible:outline-ring disabled:opacity-60'
</script>

<template>
  <div class="space-y-3 text-sm" data-testid="escalation-cell-editor">
    <div class="flex items-start justify-between gap-2">
      <div>
        <p class="text-2xs font-semibold text-muted-foreground">{{ rowLabel }}</p>
        <p class="font-semibold">{{ levelLabel }}</p>
      </div>
      <label class="inline-flex items-center gap-2 text-xs cursor-pointer select-none">
        <input
          type="checkbox"
          class="size-4 accent-orange-600"
          :checked="cell.enabled"
          :disabled="readonly"
          data-testid="cell-enabled"
          @change="emit('update', { enabled: ($event.target as HTMLInputElement).checked })"
        >
        {{ t('escalations.cell.enabled') }}
      </label>
    </div>

    <fieldset :disabled="readonly || !cell.enabled" class="space-y-3 disabled:opacity-60">
      <div class="space-y-1">
        <label class="text-xs font-medium" for="cell-threshold">{{ t('escalations.cell.threshold') }}</label>
        <div class="flex gap-2">
          <input
            id="cell-threshold"
            v-model="thresholdText"
            :class="inputClass"
            inputmode="text"
            :placeholder="t('escalations.cell.thresholdPlaceholder')"
            data-testid="cell-threshold"
            :aria-invalid="parsedThreshold === null"
            @blur="commitThreshold"
            @keydown.enter.prevent="commitThreshold"
          >
          <span class="shrink-0 self-center text-xs text-muted-foreground tabular-nums w-20 text-right">
            {{ parsedThreshold === null ? t('escalations.cell.notADuration') : formatMinutes(parsedThreshold) }}
          </span>
        </div>
        <div class="flex flex-wrap gap-1">
          <button
            v-for="p in PRESETS"
            :key="p"
            type="button"
            class="rounded border border-border px-1.5 py-0.5 text-xs tabular-nums hover:bg-muted cursor-pointer"
            :class="cell.thresholdMinutes === p ? 'bg-muted font-semibold' : ''"
            @click="thresholdText = String(p); commitThreshold()"
          >{{ formatMinutes(p) }}</button>
        </div>
      </div>

      <div class="space-y-1">
        <label class="text-xs font-medium" for="cell-target-kind">{{ t('escalations.cell.escalateTo') }}</label>
        <NativeSelect
          id="cell-target-kind"
          :model-value="kind"
          data-testid="cell-target-kind"
          @change="setKind(($event.target as HTMLSelectElement).value)"
          size="sm"
          block
        >
          <option v-for="k in TARGET_KINDS" :key="k" :value="k">{{ tEnum('tickets.escalation.targetKind', k) }}</option>
        </NativeSelect>
        <p v-if="kind === 'DedicatedEngineer'" class="text-2xs text-muted-foreground">
          {{ t('escalations.cell.engineerHint') }}
        </p>
        <SearchableSelect
          v-else-if="kind === 'PersonnelGroup'"
          :model-value="cell.target.value ?? ''"
          :aria-label="t('tickets.escalation.dialog.personnelGroup')"
          data-testid="cell-target-group"
          @update:model-value="pick(directory?.groups, $event)"
          :options="[...(cell.target.value && !directory?.groups.some(g => g.id === cell.target.value) ? [{ id: cell.target.value, label: cell.target.label ?? cell.target.value }] : []), ...(directory?.groups ?? []).map(g => ({ id: g.id, label: g.name, sublabel: g.detail ?? undefined }))]"
          :placeholder="t('tickets.escalation.dialog.chooseGroup')"
          size="sm"
        />
        <SearchableSelect
          v-else-if="kind === 'User'"
          :model-value="cell.target.value ?? ''"
          :aria-label="t('tickets.escalation.dialog.user')"
          data-testid="cell-target-user"
          @update:model-value="pick(directory?.users, $event)"
          :options="[...(cell.target.value && !directory?.users.some(u => u.id === cell.target.value) ? [{ id: cell.target.value, label: cell.target.label ?? cell.target.value }] : []), ...(directory?.users ?? []).map(u => ({ id: u.id, label: u.name, sublabel: u.detail ?? undefined }))]"
          :placeholder="t('tickets.escalation.dialog.chooseUser')"
          size="sm"
        />
        <SearchableSelect
          v-else-if="kind === 'Role'"
          :model-value="cell.target.value ?? ''"
          :aria-label="t('tickets.escalation.dialog.role')"
          data-testid="cell-target-role"
          @update:model-value="setRole($event)"
          :options="roles.map(r => ({ id: r, label: localizedRoleLabel(r) }))"
          :placeholder="t('tickets.escalation.dialog.chooseRole')"
          clearable
          empty-value=""
          size="sm"
        />
        <input
          v-else
          :class="inputClass"
          :value="cell.target.value ?? ''"
          maxlength="255"
          :placeholder="t('escalations.cell.externalPlaceholder')"
          :aria-label="t('tickets.escalation.dialog.externalContact')"
          data-testid="cell-target-external"
          @change="setExternal(($event.target as HTMLInputElement).value)"
        >
      </div>

      <div class="space-y-1">
        <span class="text-xs font-medium">{{ t('tickets.escalation.dialog.handover') }}</span>
        <div class="grid grid-cols-3 gap-1" role="radiogroup" :aria-label="t('tickets.escalation.dialog.handover')">
          <button
            v-for="mode in HANDOVER_MODES"
            :key="mode"
            type="button"
            role="radio"
            :aria-checked="cell.handover === mode"
            :title="handoverHint(mode)"
            class="flex flex-col items-center gap-0.5 rounded-md border px-1 py-1.5 text-xs cursor-pointer hover:bg-muted"
            :class="cell.handover === mode ? 'border-foreground bg-muted font-semibold' : 'border-border text-muted-foreground'"
            :data-handover="mode"
            @click="emit('update', { handover: mode as HandoverMode })"
          >
            <component :is="HANDOVER_ICONS[mode]" class="size-3.5" aria-hidden="true" />
            {{ handoverLabel(mode) }}
          </button>
        </div>
        <p class="text-2xs text-muted-foreground">{{ handoverHint(cell.handover) }}</p>
      </div>
    </fieldset>

    <ul v-if="(errors?.length ?? 0) + (warnings?.length ?? 0) > 0" class="space-y-1 text-xs" role="alert">
      <li v-for="e in errors" :key="e.path + e.message" class="text-destructive">{{ e.message }}</li>
      <li v-for="w in warnings" :key="w.path + w.message" class="text-amber-700 dark:text-amber-400">{{ w.message }}</li>
    </ul>
  </div>
</template>
