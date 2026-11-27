<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { NativeSelect } from '~/components/ui/native-select'
import { SearchableSelect } from '~/components/ui/searchable-select'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '~/components/ui/dialog'
import { asFetchError, backendErrorMessage } from '~/utils/fetchError'
import {
  HANDOVER_MODES, KNOWN_ROLES, TARGET_KINDS,
  formatMinutes, handoverHint, handoverLabel, levelTone, localizedTargetLabel, roleName, rowLabel,
  type EscalationDirectory, type HandoverMode, type TargetKind, type TicketEscalationState
} from '~/utils/escalationMatrix'
import { useAppI18n } from '~/composables/useAppI18n'
import { localizedRoleLabel } from '~/utils/roleDisplay'

/**
 * Manual escalation onto a matrix level: pick the level (its target and handover come from the ticket's matrix
 * row, with the people they resolve to), optionally another target, the handover and a reason. Posts
 * `POST /api/v1/escalations/tickets/{id}/escalate`; emits the new escalation state.
 */
const props = defineProps<{
  open: boolean
  ticketId: string | null
  /** The ticket's escalation state if the caller has it (else it is loaded on open). */
  state?: TicketEscalationState | null
}>()

const emit = defineEmits<{ 'update:open': [open: boolean]; escalated: [state: TicketEscalationState] }>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()
const loaded = ref<TicketEscalationState | null>(null)
const loadError = ref('')
const level = ref<number>(1)
const handover = ref<HandoverMode | ''>('')
const reason = ref('')
const override = ref(false)
const overrideKind = ref<TargetKind>('External')
const overrideValue = ref('')
const directory = ref<EscalationDirectory | null>(null)
const submitting = ref(false)
const submitError = ref('')

const current = computed(() => props.state ?? loaded.value)
const steps = computed(() => current.value?.ladder ?? [])
const chosen = computed(() => steps.value.find(s => s.level === level.value) ?? null)

watch(() => [props.open, props.ticketId] as const, async ([open, id]) => {
  if (!open || !id) return
  submitError.value = ''
  reason.value = ''
  override.value = false
  overrideValue.value = ''
  handover.value = ''
  if (!props.state) {
    loaded.value = null
    loadError.value = ''
    try {
      loaded.value = await apiV1<TicketEscalationState>(`/api/v1/escalations/tickets/${id}`)
    } catch (caught) {
      loadError.value = backendErrorMessage(asFetchError(caught)?.data, t('tickets.escalation.dialog.loadFailed'))
    }
  }
  const s = current.value
  level.value = s ? Math.min(Math.max(1, s.level + 1), Math.max(1, s.ladder.length)) : 1
}, { immediate: true })

watch(override, async (on) => {
  if (on && !directory.value) {
    directory.value = await apiV1<EscalationDirectory>('/api/v1/escalations/directory').catch(() => null)
  }
})

const overrideLabel = computed(() => {
  const list = overrideKind.value === 'PersonnelGroup' ? directory.value?.groups : overrideKind.value === 'User' ? directory.value?.users : undefined
  if (list) return list.find(e => e.id === overrideValue.value)?.name ?? null
  if (overrideKind.value === 'Role') return overrideValue.value ? roleName(overrideValue.value) : null
  return overrideValue.value || null
})

const canSubmit = computed(() => !!props.ticketId && !!current.value && !submitting.value
  && (!override.value || overrideKind.value === 'DedicatedEngineer' || overrideValue.value.trim().length > 0))

async function submit() {
  if (!canSubmit.value || !props.ticketId) return
  submitting.value = true
  submitError.value = ''
  try {
    const result = await apiV1<TicketEscalationState>(`/api/v1/escalations/tickets/${props.ticketId}/escalate`, {
      method: 'POST',
      body: {
        level: level.value,
        reason: reason.value.trim() || null,
        handover: handover.value || null,
        target: override.value ? { kind: overrideKind.value, value: overrideValue.value.trim() || null, label: overrideLabel.value } : null
      }
    })
    toast.success(t('tickets.escalation.dialog.escalated', { level: result.level, name: result.levelName ?? '' }).trim())
    emit('escalated', result)
    emit('update:open', false)
  } catch (caught) {
    submitError.value = backendErrorMessage(asFetchError(caught)?.data, t('tickets.escalation.dialog.failed'))
  } finally {
    submitting.value = false
  }
}

const inputClass = 'h-9 w-full rounded-md border border-input bg-background px-2 text-sm'
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent class="sm:max-w-xl max-h-[90vh] overflow-y-auto" data-testid="ticket-escalate-dialog">
      <DialogHeader>
        <DialogTitle>{{ t('tickets.escalation.dialog.title') }}</DialogTitle>
        <DialogDescription>
          <template v-if="current">
            {{ current.ticketNumber || current.title }} · {{ t('tickets.escalation.panel.row', { row: rowLabel(current.rowKey) }) }}
            <template v-if="current.level > 0"> · {{ t('tickets.escalation.dialog.reachedLevel', { level: current.level }) }}</template>
          </template>
          <template v-else>{{ t('tickets.escalation.dialog.chooseLevel') }}</template>
        </DialogDescription>
      </DialogHeader>

      <p v-if="loadError" class="text-sm text-destructive" role="alert">{{ loadError }}</p>
      <div v-else-if="!current" class="text-sm text-muted-foreground">{{ t('common.state.loading') }}</div>
      <div v-else class="space-y-4">
        <fieldset class="space-y-1.5">
          <legend class="text-xs font-medium mb-1">{{ t('tickets.escalation.dialog.level') }}</legend>
          <label
            v-for="s in steps"
            :key="s.levelId"
            class="flex items-start gap-3 rounded-lg border p-2.5 cursor-pointer"
            :class="level === s.level ? 'border-foreground bg-muted/50' : 'border-border hover:bg-muted/30'"
            :data-escalate-level="s.level"
          >
            <input v-model="level" type="radio" name="escalate-level" :value="s.level" class="mt-1 accent-orange-600">
            <span class="shrink-0 rounded-full border px-1.5 text-xs font-bold" :class="levelTone(s.level)">L{{ s.level }}</span>
            <span class="min-w-0 flex-1 text-sm">
              <span class="font-semibold">{{ s.name }}</span>
              <span v-if="s.current" class="ml-1.5 text-xs font-medium text-muted-foreground">{{ t('tickets.escalation.panel.current') }}</span>
              <span class="block text-xs text-muted-foreground truncate">
                {{ localizedTargetLabel(s.targetKind, s.targetValue, s.targetLabel) }} · {{ handoverLabel(s.handover) }}
                <template v-if="s.enabled"> · {{ t('tickets.escalation.dialog.automaticAfter', { duration: formatMinutes(s.thresholdMinutes) }) }}</template>
                <template v-else> · {{ t('tickets.escalation.panel.manualOnly') }}</template>
              </span>
              <span v-if="s.recipients.length" class="block text-xs truncate">{{ s.recipients.map(r => r.name).join(', ') }}</span>
            </span>
          </label>
        </fieldset>

        <div class="space-y-1.5">
          <label class="inline-flex items-center gap-2 text-sm cursor-pointer">
            <input v-model="override" type="checkbox" class="size-4 accent-orange-600" data-testid="override-target">
            {{ t('tickets.escalation.dialog.overrideTarget', { target: chosen ? localizedTargetLabel(chosen.targetKind, chosen.targetValue, chosen.targetLabel) : t('tickets.escalation.dialog.levelTarget') }) }}
          </label>
          <div v-if="override" class="grid gap-2 sm:grid-cols-2">
            <NativeSelect
              v-model="overrideKind"
              :aria-label="t('tickets.escalation.dialog.targetKind')"
              @change="overrideValue = ''"
              size="sm"
              block
            >
              <option v-for="k in TARGET_KINDS" :key="k" :value="k">{{ t(`tickets.escalation.targetKind.${k}`) }}</option>
            </NativeSelect>
            <SearchableSelect
              v-if="overrideKind === 'PersonnelGroup'"
              v-model="overrideValue"
              :aria-label="t('tickets.escalation.dialog.personnelGroup')"
              :options="(directory?.groups ?? []).map(g => ({ id: g.id, label: g.name }))"
              :placeholder="t('tickets.escalation.dialog.chooseGroup')"
              clearable
              empty-value=""
              size="sm"
            />
            <SearchableSelect
              v-else-if="overrideKind === 'User'"
              v-model="overrideValue"
              :aria-label="t('tickets.escalation.dialog.user')"
              :options="(directory?.users ?? []).map(u => ({ id: u.id, label: u.name }))"
              :placeholder="t('tickets.escalation.dialog.chooseUser')"
              clearable
              empty-value=""
              size="sm"
            />
            <SearchableSelect
              v-else-if="overrideKind === 'Role'"
              v-model="overrideValue"
              :aria-label="t('tickets.escalation.dialog.role')"
              :options="KNOWN_ROLES.map(r => ({ id: r, label: localizedRoleLabel(r) }))"
              :placeholder="t('tickets.escalation.dialog.chooseRole')"
              clearable
              empty-value=""
              size="sm"
            />
            <input v-else-if="overrideKind === 'External'" v-model="overrideValue" :class="inputClass" maxlength="255" :placeholder="t('tickets.escalation.dialog.externalPlaceholder')" :aria-label="t('tickets.escalation.dialog.externalContact')" data-testid="override-external">
            <p v-else class="text-xs text-muted-foreground self-center">{{ t('tickets.escalation.dialog.responsibleEngineer') }}</p>
          </div>
        </div>

        <div class="space-y-1">
          <label class="text-xs font-medium" for="escalate-handover">{{ t('tickets.escalation.dialog.handover') }}</label>
          <NativeSelect
            id="escalate-handover"
            v-model="handover"
            size="sm"
            block
          >
            <option value="">{{ t('tickets.escalation.dialog.asLevelSays', { mode: handoverLabel(chosen?.handover || 'Notification') }) }}</option>
            <option v-for="m in HANDOVER_MODES" :key="m" :value="m">{{ handoverLabel(m) }} – {{ handoverHint(m) }}</option>
          </NativeSelect>
        </div>

        <div class="space-y-1">
          <label class="text-xs font-medium" for="escalate-reason">{{ t('tickets.escalation.dialog.reason') }}</label>
          <textarea id="escalate-reason" v-model="reason" rows="3" maxlength="1000" class="w-full rounded-md border border-input bg-background p-2 text-sm" :placeholder="t('tickets.escalation.dialog.reasonPlaceholder')" data-testid="escalate-reason" />
        </div>
        <p v-if="submitError" class="text-sm text-destructive" role="alert">{{ submitError }}</p>
      </div>

      <DialogFooter>
        <button type="button" class="h-9 px-3 rounded-md border border-border text-sm cursor-pointer" @click="emit('update:open', false)">{{ t('common.actions.cancel') }}</button>
        <button type="button" class="h-9 px-3 rounded-md bg-orange-600 text-white text-sm font-semibold cursor-pointer disabled:opacity-40" :disabled="!canSubmit" data-testid="confirm-escalate" @click="submit">
          {{ submitting ? t('tickets.escalation.dialog.escalating') : t('tickets.escalation.dialog.escalateTo', { level }) }}
        </button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
