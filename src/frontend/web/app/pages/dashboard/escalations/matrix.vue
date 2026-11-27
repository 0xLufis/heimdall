<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { formatDateTime, formatTime } from '~/utils/dateFormat'
import { SegmentedControl } from '~/components/ui/segmented-control'
import { priorityOptions } from '~/utils/levelOptions'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { onBeforeRouteLeave, useRoute } from 'vue-router'
import { AlertCircle, AlertTriangle, ArrowLeft, Eye, History, Lock, Plus, RotateCcw, Save, ShieldCheck } from 'lucide-vue-next'
import { toast } from 'vue-sonner'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '~/components/ui/dialog'
import EscalationMatrixGrid from '~/components/escalations/EscalationMatrixGrid.vue'
import EscalationLadder from '~/components/escalations/EscalationLadder.vue'
import EscalationVersionHistory from '~/components/escalations/EscalationVersionHistory.vue'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import { useConfirmDialog } from '~/composables/useConfirmDialog'
import { asFetchError, backendErrorMessage } from '~/utils/fetchError'
import {
  MAX_CHANGE_NOTE_LENGTH, MAX_LEVELS,
  addLevel, cloneMatrix, diffMatrices, formatMinutes, handoverLabel, levelTone, localizedStoredTargetLabel, localizedTargetLabel, matricesEqual, normalizeMatrix, rowLabel, validateMatrix,
  type EscalationDirectory, type EscalationMatrix, type MatrixIssue, type MatrixResponse, type TicketEscalationState
} from '~/utils/escalationMatrix'
import { useAppI18n } from '~/composables/useAppI18n'

definePageMeta({ layout: 'shadcn-dashboard' })

/**
 * Escalation matrix editor: when an unresolved ticket escalates (minutes since it was created), to whom and how,
 * per ticket class (line stop, priority) and level. Everyone with ticket access sees it; managers and
 * administrators edit it (`EscalationMatrixManagement`). Saves are versioned with a change note; the history
 * shows each version's differences and restores one as a new version.
 */
// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()
const route = useRoute()
const organizationQuery = computed<Record<string, string>>((): Record<string, string> =>
  typeof route.query.organizationId === 'string' && route.query.organizationId ? { organizationId: route.query.organizationId } : {})

const response = ref<MatrixResponse | null>(null)
const saved = ref<EscalationMatrix | null>(null)
const draft = ref<EscalationMatrix | null>(null)
const directory = ref<EscalationDirectory | null>(null)
const loadError = ref('')
const { showSkeleton, track } = useInitialLoad(() => draft.value !== null)

const canEdit = computed(() => response.value?.canEdit === true)
const doc = computed(() => response.value?.matrix ?? null)
const validation = computed(() => validateMatrix(draft.value))
const dirty = computed(() => !!draft.value && !!saved.value && !matricesEqual(draft.value, saved.value))
const changes = computed(() => saved.value && draft.value ? diffMatrices(saved.value, draft.value) : [])

async function load() {
  loadError.value = ''
  try {
    const [matrix, dir] = await Promise.all([
      apiV1<MatrixResponse>('/api/v1/escalations/matrix', { query: organizationQuery.value }),
      apiV1<EscalationDirectory>('/api/v1/escalations/directory', { query: organizationQuery.value }).catch(() => null)
    ])
    applyResponse(matrix)
    directory.value = dir
  } catch (caught) {
    loadError.value = backendErrorMessage(asFetchError(caught)?.data, t('escalations.matrix.loadFailed'))
  }
}

function applyResponse(matrix: MatrixResponse) {
  response.value = matrix
  saved.value = normalizeMatrix(matrix.matrix.definition)
  draft.value = cloneMatrix(saved.value)
}

onMounted(() => { void track(load()) })

function discard() {
  if (saved.value) draft.value = cloneMatrix(saved.value)
}

function addLevelClicked() {
  const next = draft.value ? addLevel(draft.value) : null
  if (next) draft.value = next
}

// ─── Save ───────────────────────────────────────────────────────────────────
const saveOpen = ref(false)
const changeNote = ref('')
const saving = ref(false)
const serverIssues = ref<MatrixIssue[]>([])
const saveError = ref('')

function openSave() {
  saveError.value = ''
  serverIssues.value = []
  saveOpen.value = true
}

async function save() {
  if (!draft.value || !doc.value || !changeNote.value.trim()) return
  saving.value = true
  saveError.value = ''
  try {
    const result = await apiV1<MatrixResponse>('/api/v1/escalations/matrix', {
      method: 'PUT',
      query: organizationQuery.value,
      body: { definition: draft.value, expectedVersion: doc.value.ownVersion, changeNote: changeNote.value.trim() }
    })
    applyResponse(result)
    saveOpen.value = false
    changeNote.value = ''
    toast.success(t('escalations.matrix.savedToast', { version: result.matrix.version }))
  } catch (caught) {
    const err = asFetchError(caught)
    const data = err?.data as { errors?: MatrixIssue[]; data?: { errors?: MatrixIssue[] } } | undefined
    serverIssues.value = data?.errors ?? data?.data?.errors ?? []
    const status = err?.statusCode ?? err?.response?.status
    saveError.value = status === 409
      ? t('escalations.matrix.conflict')
      : backendErrorMessage(err?.data, t('escalations.matrix.saveFailed'))
  } finally {
    saving.value = false
  }
}

// In-app confirmations (were the browser's confirm()): restoring over unsaved changes, leaving with unsaved changes.
const confirmDialog = useConfirmDialog()

async function restore(version: number) {
  if (!doc.value) return
  if (dirty.value && !(await confirmDialog.ask({ title: t('escalations.matrix.restoreConfirm.title'), description: t('escalations.matrix.restoreConfirm.description'), confirmLabel: t('escalations.matrix.restoreConfirm.confirm') }))) return
  try {
    const result = await apiV1<MatrixResponse>(`/api/v1/escalations/matrix/versions/${version}/restore`, {
      method: 'POST',
      query: organizationQuery.value,
      body: { expectedVersion: doc.value.ownVersion }
    })
    applyResponse(result)
    historyOpen.value = false
    toast.success(version === 0
      ? t('escalations.matrix.restoredDefault', { version: result.matrix.version })
      : t('escalations.matrix.restoredVersion', { from: version, version: result.matrix.version }))
  } catch (caught) {
    toast.error(backendErrorMessage(asFetchError(caught)?.data, t('escalations.matrix.restoreFailed')))
  }
}

const historyOpen = ref(false)

// ─── Unsaved-changes guard ──────────────────────────────────────────────────
onBeforeRouteLeave(async () => {
  if (!dirty.value) return true
  return confirmDialog.ask({ title: t('escalations.matrix.leaveConfirm.title'), description: t('escalations.matrix.leaveConfirm.description'), confirmLabel: t('escalations.matrix.leaveConfirm.confirm') })
})
function beforeUnload(e: BeforeUnloadEvent) {
  if (dirty.value) {
    e.preventDefault()
    e.returnValue = ''
  }
}
onMounted(() => window.addEventListener('beforeunload', beforeUnload))
onBeforeUnmount(() => window.removeEventListener('beforeunload', beforeUnload))

// ─── Preview: a hypothetical ticket under the draft ─────────────────────────
const previewPriority = ref<'Critical' | 'High' | 'Medium' | 'Low'>('High')
const previewLineStop = ref(false)
const previewElapsed = ref(45)
const preview = ref<TicketEscalationState | null>(null)
const previewError = ref('')
const previewNow = ref(0)
let previewTimer: ReturnType<typeof setTimeout> | null = null

async function runPreview() {
  if (!draft.value || validation.value.errors.length > 0) {
    preview.value = null
    previewError.value = validation.value.errors.length ? t('escalations.matrix.preview.fixErrors') : ''
    return
  }
  try {
    previewNow.value = Date.now()
    preview.value = await apiV1<TicketEscalationState>('/api/v1/escalations/matrix/preview', {
      method: 'POST',
      query: organizationQuery.value,
      body: { priority: previewPriority.value, isLineStop: previewLineStop.value, elapsedMinutes: previewElapsed.value, definition: draft.value }
    })
    previewError.value = ''
  } catch (caught) {
    previewError.value = backendErrorMessage(asFetchError(caught)?.data, t('escalations.matrix.preview.failed'))
  }
}

watch([draft, previewPriority, previewLineStop, previewElapsed], () => {
  if (previewTimer) clearTimeout(previewTimer)
  previewTimer = setTimeout(() => { void runPreview() }, 350)
}, { deep: true })
onBeforeUnmount(() => { if (previewTimer) clearTimeout(previewTimer) })

const previewSteps = computed(() => (preview.value?.ladder ?? []).filter(s => s.enabled).map(s => ({
  level: s.level, levelId: s.levelId, name: s.name, minutes: s.thresholdMinutes, reached: s.reached, current: s.current
})))
const previewCreatedAt = computed(() => previewNow.value ? new Date(previewNow.value - previewElapsed.value * 60_000).toISOString() : null)

const updatedLabel = computed(() => doc.value?.updatedAt ? formatDateTime(doc.value.updatedAt) : '')
const previewPriorityOptions = computed(() => priorityOptions(['Critical', 'High', 'Medium', 'Low'] as const, v => tEnum('tickets.priority', v)))
const runnerLabel = computed(() => doc.value?.runnerLastRunAt ? formatTime(doc.value.runnerLastRunAt) : null)
</script>

<template>
  <div class="space-y-5 pb-12" data-testid="escalation-matrix-page">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <div class="min-w-0">
        <NuxtLink to="/dashboard/escalations" class="inline-flex items-center gap-1 text-xs text-muted-foreground hover:text-foreground">
          <ArrowLeft class="size-3.5" /> {{ t('nav.items.escalations') }}
        </NuxtLink>
        <h1 class="text-2xl font-bold tracking-tight text-foreground">{{ t('escalations.common.matrix') }}</h1>
        <p class="text-sm text-muted-foreground">
          {{ t('escalations.matrix.subtitle') }}
        </p>
      </div>
      <div v-if="draft" class="flex flex-wrap items-center gap-2">
        <button type="button" class="inline-flex items-center gap-1.5 h-8 px-3 rounded-md border border-border text-xs hover:bg-muted/50 cursor-pointer" data-testid="open-history" @click="historyOpen = true">
          <History class="size-3.5" /> {{ t('escalations.matrix.history') }}
        </button>
        <template v-if="canEdit">
          <button type="button" class="hidden md:inline-flex items-center gap-1.5 h-8 px-3 rounded-md border border-border text-xs hover:bg-muted/50 cursor-pointer disabled:opacity-40" :disabled="draft.levels.length >= MAX_LEVELS" data-testid="add-level" @click="addLevelClicked">
            <Plus class="size-3.5" /> {{ t('escalations.matrix.addLevel') }}
          </button>
          <button type="button" class="inline-flex items-center gap-1.5 h-8 px-3 rounded-md border border-border text-xs hover:bg-muted/50 cursor-pointer disabled:opacity-40" :disabled="!dirty" data-testid="discard" @click="discard">
            <RotateCcw class="size-3.5" /> {{ t('escalations.matrix.discard') }}
          </button>
          <button
            type="button"
            class="inline-flex items-center gap-1.5 h-8 px-3 rounded-md bg-primary text-primary-foreground text-xs font-medium cursor-pointer disabled:opacity-40"
            :disabled="!dirty || validation.errors.length > 0"
            :title="validation.errors.length ? t('escalations.matrix.fixErrorsFirst') : dirty ? t('escalations.matrix.saveAsNewVersion') : t('escalations.matrix.noChanges')"
            data-testid="save-matrix"
            @click="openSave"
          >
            <Save class="size-3.5" /> {{ t('common.actions.save') }}{{ dirty ? ` (${changes.length})` : '' }}
          </button>
        </template>
      </div>
    </div>

    <template v-if="showSkeleton">
      <SkeletonTable :rows="10" :columns="5" :toolbar="false" />
    </template>

    <div v-else-if="!draft" class="rounded-lg border border-border p-8 text-center text-sm text-muted-foreground" role="alert">
      {{ loadError || t('escalations.matrix.loadFailed') }}
      <button type="button" class="ml-2 text-primary hover:underline cursor-pointer" @click="track(load())">{{ t('common.actions.retry') }}</button>
    </div>

    <template v-else>
      <!-- status strip -->
      <div class="flex flex-wrap items-center gap-x-4 gap-y-2 rounded-lg border border-border bg-card px-4 py-2.5 text-xs">
        <span class="inline-flex items-center gap-1.5 font-medium">
          <ShieldCheck class="size-3.5 text-muted-foreground" aria-hidden="true" />
          {{ doc?.version ? t('escalations.common.version', { version: doc.version }) : t('escalations.common.builtInDefault') }}
          <template v-if="doc?.inherited"> · {{ doc.inheritedFrom === 'platform' ? t('escalations.matrix.inheritedPlatform') : t('escalations.matrix.inheritedBuiltIn') }}</template>
        </span>
        <span v-if="updatedLabel" class="text-muted-foreground">{{ t('escalations.matrix.savedBy', { time: updatedLabel, name: doc?.updatedBy }) }}<template v-if="doc?.changeNote"> · “{{ doc.changeNote }}”</template></span>
        <span class="text-muted-foreground">{{ runnerLabel ? t('escalations.matrix.runnerLastRan', { time: runnerLabel }) : t('escalations.matrix.runnerNever') }}</span>
        <label class="ml-auto inline-flex items-center gap-2 cursor-pointer select-none">
          <input v-model="draft.suspendWhilePending" type="checkbox" class="size-4 accent-orange-600" :disabled="!canEdit" data-testid="suspend-pending">
          {{ t('escalations.matrix.holdWhilePending') }}
        </label>
        <span v-if="!canEdit" class="inline-flex items-center gap-1 text-muted-foreground"><Lock class="size-3.5" /> {{ t('escalations.matrix.readOnly') }}</span>
        <span v-if="dirty" class="inline-flex items-center gap-1 font-medium text-amber-700 dark:text-amber-400" role="status">● {{ t('escalations.matrix.unsaved') }}</span>
      </div>

      <!-- validation summary -->
      <div v-if="validation.errors.length || validation.warnings.length" class="rounded-lg border p-3 text-xs space-y-1" :class="validation.errors.length ? 'border-destructive/50 bg-destructive/5' : 'border-amber-500/50 bg-amber-500/5'" role="alert" data-testid="matrix-issues">
        <p v-for="e in validation.errors" :key="e.path + e.message" class="flex gap-1.5 text-destructive"><AlertCircle class="size-3.5 shrink-0 mt-px" />{{ e.message }}</p>
        <p v-for="w in validation.warnings" :key="w.path + w.message" class="flex gap-1.5 text-amber-700 dark:text-amber-400"><AlertTriangle class="size-3.5 shrink-0 mt-px" />{{ w.message }}</p>
      </div>

      <EscalationMatrixGrid v-model:matrix="draft" :validation="validation" :directory="directory" :readonly="!canEdit" />

      <!-- preview -->
      <section class="rounded-lg border border-border bg-card p-4 space-y-3" aria-labelledby="preview-heading" data-testid="matrix-preview">
        <div class="flex flex-wrap items-end gap-3">
          <h2 id="preview-heading" class="mr-auto text-sm font-semibold flex items-center gap-1.5"><Eye class="size-4" /> {{ t('escalations.matrix.preview.title') }}{{ dirty ? ` ${t('escalations.matrix.preview.withChanges')}` : '' }}</h2>
          <div class="text-xs space-y-1">
            <span class="block text-muted-foreground">{{ t('escalations.matrix.preview.priority') }}</span>
            <SegmentedControl
              v-model="previewPriority"
              data-testid="preview-priority"
              :aria-label="t('escalations.matrix.preview.priority')"
              :options="previewPriorityOptions"
            />
          </div>
          <label class="text-xs inline-flex items-center gap-1.5 h-8">
            <input v-model="previewLineStop" type="checkbox" class="size-4 accent-orange-600"> {{ t('tickets.escalation.row.LineStop') }}
          </label>
          <label class="text-xs space-y-1 w-full sm:w-64">
            <span class="block text-muted-foreground">{{ t('escalations.matrix.preview.openFor', { duration: formatMinutes(previewElapsed) }) }}</span>
            <input v-model.number="previewElapsed" type="range" min="0" max="2880" step="5" class="w-full accent-orange-600" :aria-label="t('escalations.matrix.preview.elapsedLabel')">
          </label>
        </div>
        <p v-if="previewError" class="text-xs text-muted-foreground">{{ previewError }}</p>
        <template v-else-if="preview">
          <p class="text-sm">
            {{ t('escalations.matrix.preview.row') }} <strong>{{ rowLabel(preview.rowKey) }}</strong>:
            <template v-if="preview.level > 0">{{ t('escalations.matrix.preview.nowAt') }} <strong>L{{ preview.level }} {{ preview.levelName }}</strong></template>
            <template v-else>{{ t('escalations.matrix.preview.notEscalated') }}</template>
            <template v-if="preview.nextLevel"> · {{ t('escalations.matrix.preview.next') }} <strong>L{{ preview.nextLevel }}</strong> {{ t('escalations.matrix.preview.afterTo', { duration: formatMinutes(preview.ladder[preview.nextLevel - 1]?.thresholdMinutes ?? 0), target: localizedStoredTargetLabel(preview.nextTarget) }) }}</template>
            <template v-else-if="preview.level > 0"> · {{ t('escalations.matrix.preview.topOfRow') }}</template>
          </p>
          <EscalationLadder :steps="previewSteps" :created-at="previewCreatedAt" :now="previewNow" :label="t('escalations.matrix.preview.ladder')" />
          <ul class="grid gap-2 sm:grid-cols-2 lg:grid-cols-4">
            <li v-for="s in preview.ladder.filter(x => x.enabled)" :key="s.levelId" class="rounded-lg border border-border p-2 text-xs" :class="s.current ? 'outline-2 outline-foreground' : ''">
              <span class="flex items-center gap-1.5 font-semibold"><span class="rounded-full border px-1.5 text-xs" :class="levelTone(s.level)">L{{ s.level }}</span>{{ s.name }}</span>
              <span class="block text-muted-foreground">{{ t('escalations.matrix.preview.stepAfter', { duration: formatMinutes(s.thresholdMinutes), handover: handoverLabel(s.handover) }) }}</span>
              <span class="block truncate">{{ localizedTargetLabel(s.targetKind, s.targetValue, s.targetLabel) }}</span>
              <span v-if="s.recipients.length" class="block truncate text-muted-foreground">{{ s.recipients.map(r => r.name).join(', ') }}</span>
            </li>
          </ul>
        </template>
      </section>
    </template>

    <!-- save dialog -->
    <Dialog v-model:open="saveOpen">
      <DialogContent class="sm:max-w-lg">
        <DialogHeader>
          <DialogTitle>{{ t('escalations.matrix.save.title') }}</DialogTitle>
          <DialogDescription>{{ t('escalations.matrix.save.description', { version: (doc?.ownVersion ?? 0) + 1 }) }}</DialogDescription>
        </DialogHeader>
        <div class="space-y-3">
          <ul class="max-h-48 overflow-y-auto space-y-1 rounded-md border border-border p-2 text-xs" data-testid="save-changes">
            <li v-for="(c, i) in changes" :key="i">{{ c.text }}</li>
          </ul>
          <label class="block space-y-1 text-sm">
            <span class="font-medium">{{ t('escalations.matrix.save.changeNote') }} <span class="text-destructive">*</span></span>
            <textarea v-model="changeNote" rows="3" :maxlength="MAX_CHANGE_NOTE_LENGTH" class="w-full rounded-md border border-input bg-background p-2 text-sm" :placeholder="t('escalations.matrix.save.changeNotePlaceholder')" data-testid="change-note" />
          </label>
          <div v-if="saveError" class="text-xs text-destructive space-y-1" role="alert">
            <p>{{ saveError }}</p>
            <p v-for="e in serverIssues" :key="e.path">{{ e.message }}</p>
          </div>
        </div>
        <DialogFooter>
          <button type="button" class="h-9 px-3 rounded-md border border-border text-sm cursor-pointer" @click="saveOpen = false">{{ t('common.actions.cancel') }}</button>
          <button type="button" class="h-9 px-3 rounded-md bg-primary text-primary-foreground text-sm font-medium cursor-pointer disabled:opacity-40" :disabled="saving || !changeNote.trim()" data-testid="confirm-save" @click="save">
            {{ saving ? t('common.state.saving') : t('escalations.matrix.save.saveVersion') }}
          </button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <EscalationVersionHistory
      v-model:open="historyOpen"
      :current="saved"
      :current-version="doc?.version ?? 0"
      :can-edit="canEdit"
      :organization-query="organizationQuery"
      @restore="restore"
    />
    <ConfirmActionDialog v-bind="confirmDialog.props.value" @confirm="confirmDialog.confirm" @update:open="confirmDialog.setOpen" />
  </div>
</template>
