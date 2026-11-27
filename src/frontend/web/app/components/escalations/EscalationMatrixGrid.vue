<script setup lang="ts">
import { computed } from 'vue'
import { AlertCircle, AlertTriangle, ArrowLeft, ArrowRight, BellRing, Hand, Plus, Trash2, Users } from 'lucide-vue-next'
import { Popover, PopoverContent, PopoverTrigger } from '~/components/ui/popover'
import EscalationCellEditor from '~/components/escalations/EscalationCellEditor.vue'
import EscalationLadder from '~/components/escalations/EscalationLadder.vue'
import {
  MAX_LEVELS, MIN_LEVELS, ROW_KEYS,
  addLevel, cellIssues, cellOf, formatMinutes, handoverLabel, levelTone, moveLevel, removeLevel, renameLevel, rowHint, rowLabel, rowThresholds, setRowEnabled, targetLabel,
  updateCell,
  type EscalationCell, type EscalationDirectory, type EscalationMatrix, type MatrixValidation
} from '~/utils/escalationMatrix'
import { useAppI18n } from '~/composables/useAppI18n'

/**
 * The visual matrix editor: rows are ticket classes (line stop overrides the priorities), columns are levels.
 * Each cell shows when the level triggers, who it goes to and how (handover); clicking it opens the cell editor.
 * Level headers rename, reorder and remove levels; under each row its ladder shows the thresholds to scale.
 * From the `md` breakpoint down the grid becomes one card per row.
 */
// i18n: every user-visible text goes through t()
const { t } = useAppI18n()
const props = defineProps<{
  matrix: EscalationMatrix
  validation: MatrixValidation
  directory: EscalationDirectory | null
  readonly?: boolean
}>()

const emit = defineEmits<{ 'update:matrix': [matrix: EscalationMatrix] }>()

const rows = computed(() => ROW_KEYS.map(key => props.matrix.rows.find(r => r.key === key)).filter(r => !!r))
// Fills the card; scrolls sideways only when the levels' minimum widths do not fit (min-w-max sized the grid to its
// widest content and cut the last level off at 1400 px).
const gridStyle = computed(() => ({
  gridTemplateColumns: `minmax(11rem, 13rem) repeat(${props.matrix.levels.length}, minmax(9.5rem, 1fr))`,
  minWidth: `calc(11rem + ${props.matrix.levels.length} * 9.5rem)`
}))

function set(next: EscalationMatrix | null) {
  if (next) emit('update:matrix', next)
}

function patchCell(rowKey: string, levelId: string, patch: Partial<EscalationCell>) {
  set(updateCell(props.matrix, rowKey, levelId, patch))
}

function ladderSteps(rowKey: string) {
  return rowThresholds(props.matrix, rowKey).map(t => ({ ...t, name: props.matrix.levels.find(l => l.id === t.levelId)?.name ?? '' }))
}

function levelIssue(index: number) {
  return props.validation.errors.find(e => e.path.startsWith(`levels[${index}]`))
}

function rowWarning(rowKey: string) {
  return props.validation.warnings.find(w => w.path === `rows.${rowKey}`)
}

const HANDOVER_ICONS = { Notification: BellRing, HandOff: Hand, ParallelWork: Users } as Record<string, unknown>

function cellState(rowKey: string, levelId: string) {
  const issues = cellIssues(props.validation, rowKey, levelId)
  return { cell: cellOf(props.matrix, rowKey, levelId), ...issues }
}

/** The cell button's accessible name: "High, L2 Maintenance: after 30 min to Responsible engineer, has errors". */
function cellLabel(rowKey: string, levelId: string, index: number, levelName: string) {
  const state = cellState(rowKey, levelId)
  const what = state.cell?.enabled
    ? t('escalations.grid.cellAfter', { duration: formatMinutes(state.cell.thresholdMinutes), target: targetLabel(state.cell.target) })
    : t('escalations.common.off')
  return `${rowLabel(rowKey)}, L${index + 1} ${levelName}: ${what}${state.errors.length ? t('escalations.grid.hasErrorsSuffix') : ''}`
}
</script>

<template>
  <div class="space-y-3" data-testid="escalation-matrix-grid">
    <!-- ───────── Desktop / tablet: the grid ───────── -->
    <div class="hidden md:block overflow-x-auto rounded-lg border border-border bg-card">
      <div class="grid" :style="gridStyle" role="table" :aria-label="t('escalations.common.matrix')">
        <!-- header -->
        <div role="row" class="contents">
          <div role="columnheader" class="sticky left-0 z-10 bg-card border-b border-border p-3 text-xs font-medium text-muted-foreground flex items-end">
            {{ t('escalations.grid.header') }}
          </div>
          <div
            v-for="(level, i) in matrix.levels"
            :key="level.id"
            role="columnheader"
            class="border-b border-l border-border p-2 space-y-1.5"
            :data-level-header="level.id"
          >
            <div class="flex items-center gap-1.5">
              <span class="shrink-0 rounded-full border px-1.5 text-xs font-bold tabular-nums" :class="levelTone(i + 1)">L{{ i + 1 }}</span>
              <input
                :value="level.name"
                :readonly="readonly"
                maxlength="64"
                class="min-w-0 flex-1 rounded border border-transparent bg-transparent px-1 py-0.5 text-sm font-semibold hover:border-border focus-visible:border-input focus-visible:outline-2 focus-visible:outline-ring"
                :class="levelIssue(i) ? 'border-destructive' : ''"
                :aria-label="t('escalations.grid.levelNameLabel', { level: i + 1 })"
                :aria-invalid="!!levelIssue(i)"
                data-testid="level-name"
                @change="set(renameLevel(matrix, level.id, ($event.target as HTMLInputElement).value))"
              >
            </div>
            <p v-if="levelIssue(i)" class="text-xs text-destructive">{{ levelIssue(i)!.message }}</p>
            <div v-if="!readonly" class="flex items-center gap-0.5 text-muted-foreground">
              <button type="button" class="p-1 rounded hover:bg-muted hover:text-foreground disabled:opacity-30 cursor-pointer" :disabled="i === 0" :aria-label="t('escalations.grid.moveLeft', { name: level.name })" @click="set(moveLevel(matrix, level.id, -1))">
                <ArrowLeft class="size-3.5" />
              </button>
              <button type="button" class="p-1 rounded hover:bg-muted hover:text-foreground disabled:opacity-30 cursor-pointer" :disabled="i === matrix.levels.length - 1" :aria-label="t('escalations.grid.moveRight', { name: level.name })" @click="set(moveLevel(matrix, level.id, 1))">
                <ArrowRight class="size-3.5" />
              </button>
              <button type="button" class="ml-auto p-1 rounded hover:bg-destructive/10 hover:text-destructive disabled:opacity-30 cursor-pointer" :disabled="matrix.levels.length <= MIN_LEVELS" :aria-label="t('escalations.grid.remove', { name: level.name })" data-testid="remove-level" @click="set(removeLevel(matrix, level.id))">
                <Trash2 class="size-3.5" />
              </button>
            </div>
          </div>
        </div>

        <!-- rows -->
        <template v-for="row in rows" :key="row!.key">
          <div role="row" class="contents" :data-row="row!.key">
            <div role="rowheader" class="sticky left-0 z-10 bg-card border-t border-border p-3 space-y-1">
              <div class="flex items-center justify-between gap-2">
                <span class="font-semibold text-sm" :class="row!.key === 'LineStop' ? 'text-destructive' : ''">{{ rowLabel(row!.key) }}</span>
                <label class="inline-flex items-center gap-1 text-2xs text-muted-foreground cursor-pointer" :title="row!.enabled ? t('escalations.grid.rowEnabledTitle') : t('escalations.grid.rowDisabledTitle')">
                  <input type="checkbox" class="size-3.5 accent-orange-600" :checked="row!.enabled" :disabled="readonly" :aria-label="t('escalations.grid.rowEnabledLabel', { row: rowLabel(row!.key) })" data-testid="row-enabled" @change="set(setRowEnabled(matrix, row!.key, ($event.target as HTMLInputElement).checked))">
                  {{ t('escalations.grid.on') }}
                </label>
              </div>
              <p class="text-2xs text-muted-foreground leading-snug">{{ rowHint(row!.key) }}</p>
              <p v-if="rowWarning(row!.key)" class="text-xs text-amber-700 dark:text-amber-400 flex gap-1"><AlertTriangle class="size-3 shrink-0 mt-0.5" />{{ rowWarning(row!.key)!.message }}</p>
            </div>
            <div
              v-for="(level, i) in matrix.levels"
              :key="level.id"
              role="cell"
              class="border-t border-l border-border p-1.5"
              :class="row!.enabled ? '' : 'bg-muted/30'"
            >
              <Popover>
                <PopoverTrigger as-child>
                  <button
                    type="button"
                    class="group w-full h-full min-h-[4.75rem] rounded-lg border p-2 text-left transition-colors cursor-pointer focus-visible:outline-2 focus-visible:outline-ring"
                    :class="[
                      cellState(row!.key, level.id).errors.length ? 'border-destructive bg-destructive/5' : cellState(row!.key, level.id).warnings.length ? 'border-amber-500/70' : 'border-transparent hover:border-border hover:bg-muted/50',
                      cellState(row!.key, level.id).cell?.enabled && row!.enabled ? '' : 'opacity-55'
                    ]"
                    :data-cell="`${row!.key}:${level.id}`"
                    :aria-label="cellLabel(row!.key, level.id, i, level.name)"
                  >
                    <template v-if="cellState(row!.key, level.id).cell?.enabled">
                      <span class="flex items-center gap-1 text-base font-bold tabular-nums leading-tight">
                        {{ formatMinutes(cellState(row!.key, level.id).cell!.thresholdMinutes) }}
                        <AlertCircle v-if="cellState(row!.key, level.id).errors.length" class="size-3.5 text-destructive" aria-hidden="true" />
                      </span>
                      <span class="block truncate text-xs text-foreground/80">{{ targetLabel(cellState(row!.key, level.id).cell!.target) }}</span>
                      <span class="mt-0.5 flex items-center gap-1 text-2xs text-muted-foreground">
                        <component :is="HANDOVER_ICONS[cellState(row!.key, level.id).cell!.handover]" class="size-3" aria-hidden="true" />
                        {{ handoverLabel(cellState(row!.key, level.id).cell!.handover) }}
                      </span>
                    </template>
                    <span v-else class="flex h-full items-center justify-center text-xs text-muted-foreground">{{ t('escalations.grid.offCell') }}</span>
                  </button>
                </PopoverTrigger>
                <PopoverContent class="w-80" align="start">
                  <EscalationCellEditor
                    v-if="cellState(row!.key, level.id).cell"
                    :cell="cellState(row!.key, level.id).cell!"
                    :row-label="rowLabel(row!.key)"
                    :level-label="`L${i + 1} · ${level.name}`"
                    :directory="directory"
                    :errors="cellState(row!.key, level.id).errors"
                    :warnings="cellState(row!.key, level.id).warnings"
                    :readonly="readonly"
                    @update="patchCell(row!.key, level.id, $event)"
                  />
                </PopoverContent>
              </Popover>
            </div>
          </div>
          <div role="row" class="contents">
            <div role="cell" class="sticky left-0 z-10 bg-card px-3 pb-2 text-2xs text-muted-foreground self-center">
              {{ t('escalations.grid.timeline') }}
            </div>
            <div role="cell" class="border-l border-border pb-1" :style="{ gridColumn: `2 / span ${matrix.levels.length}` }" :class="row!.enabled ? '' : 'bg-muted/30'">
              <EscalationLadder :steps="ladderSteps(row!.key)" :label="t('escalations.grid.ladder', { row: rowLabel(row!.key) })" />
            </div>
          </div>
        </template>
      </div>
    </div>

    <!-- ───────── Mobile: one card per row ───────── -->
    <div class="md:hidden space-y-3">
      <div class="rounded-lg border border-border bg-card p-3 space-y-2">
        <p class="text-2xs font-semibold text-muted-foreground">{{ t('escalations.grid.levels') }}</p>
        <div v-for="(level, i) in matrix.levels" :key="level.id" class="flex items-center gap-2">
          <span class="shrink-0 rounded-full border px-1.5 text-xs font-bold" :class="levelTone(i + 1)">L{{ i + 1 }}</span>
          <input :value="level.name" :readonly="readonly" maxlength="64" class="min-w-0 flex-1 h-8 rounded-md border border-input bg-background px-2 text-sm" :aria-label="t('escalations.grid.levelNameLabel', { level: i + 1 })" @change="set(renameLevel(matrix, level.id, ($event.target as HTMLInputElement).value))">
          <template v-if="!readonly">
            <button type="button" class="p-1.5 rounded hover:bg-muted disabled:opacity-30" :disabled="i === 0" :aria-label="t('escalations.grid.moveUp', { name: level.name })" @click="set(moveLevel(matrix, level.id, -1))"><ArrowLeft class="size-4 rotate-90" /></button>
            <button type="button" class="p-1.5 rounded hover:bg-destructive/10 disabled:opacity-30" :disabled="matrix.levels.length <= MIN_LEVELS" :aria-label="t('escalations.grid.remove', { name: level.name })" @click="set(removeLevel(matrix, level.id))"><Trash2 class="size-4" /></button>
          </template>
        </div>
        <button v-if="!readonly" type="button" class="inline-flex items-center gap-1 text-xs text-primary disabled:opacity-40" :disabled="matrix.levels.length >= MAX_LEVELS" @click="set(addLevel(matrix))">
          <Plus class="size-3.5" /> {{ t('escalations.matrix.addLevel') }}
        </button>
      </div>

      <div v-for="row in rows" :key="row!.key" class="rounded-lg border border-border bg-card" :data-row-card="row!.key">
        <div class="flex items-center justify-between gap-2 p-3 pb-1">
          <div>
            <p class="font-semibold text-sm" :class="row!.key === 'LineStop' ? 'text-destructive' : ''">{{ rowLabel(row!.key) }}</p>
            <p class="text-2xs text-muted-foreground">{{ rowHint(row!.key) }}</p>
          </div>
          <label class="inline-flex items-center gap-1 text-xs text-muted-foreground">
            <input type="checkbox" class="size-4 accent-orange-600" :checked="row!.enabled" :disabled="readonly" :aria-label="t('escalations.grid.rowEnabledLabel', { row: rowLabel(row!.key) })" @change="set(setRowEnabled(matrix, row!.key, ($event.target as HTMLInputElement).checked))">
            {{ t('escalations.grid.on') }}
          </label>
        </div>
        <EscalationLadder :steps="ladderSteps(row!.key)" compact :label="t('escalations.grid.ladder', { row: rowLabel(row!.key) })" />
        <ul class="divide-y divide-border border-t border-border">
          <li v-for="(level, i) in matrix.levels" :key="level.id">
            <Popover>
              <PopoverTrigger as-child>
                <button type="button" class="w-full flex items-center gap-3 px-3 py-2 text-left" :class="[cellState(row!.key, level.id).errors.length ? 'bg-destructive/5' : '', cellState(row!.key, level.id).cell?.enabled ? '' : 'opacity-55']">
                  <span class="shrink-0 rounded-full border px-1.5 text-xs font-bold" :class="levelTone(i + 1)">L{{ i + 1 }}</span>
                  <span class="min-w-0 flex-1">
                    <span class="block text-xs font-medium truncate">{{ level.name }}</span>
                    <span class="block text-2xs text-muted-foreground truncate">
                      {{ cellState(row!.key, level.id).cell?.enabled ? `${targetLabel(cellState(row!.key, level.id).cell!.target)} · ${handoverLabel(cellState(row!.key, level.id).cell!.handover)}` : t('escalations.common.off') }}
                    </span>
                  </span>
                  <span class="shrink-0 text-sm font-bold tabular-nums">{{ cellState(row!.key, level.id).cell?.enabled ? formatMinutes(cellState(row!.key, level.id).cell!.thresholdMinutes) : '' }}</span>
                  <AlertCircle v-if="cellState(row!.key, level.id).errors.length" class="size-4 text-destructive" :aria-label="t('escalations.grid.hasErrors')" />
                </button>
              </PopoverTrigger>
              <PopoverContent class="w-[min(20rem,calc(100vw-2rem))]" align="center">
                <EscalationCellEditor
                  v-if="cellState(row!.key, level.id).cell"
                  :cell="cellState(row!.key, level.id).cell!"
                  :row-label="rowLabel(row!.key)"
                  :level-label="`L${i + 1} · ${level.name}`"
                  :directory="directory"
                  :errors="cellState(row!.key, level.id).errors"
                  :warnings="cellState(row!.key, level.id).warnings"
                  :readonly="readonly"
                  @update="patchCell(row!.key, level.id, $event)"
                />
              </PopoverContent>
            </Popover>
          </li>
        </ul>
      </div>
    </div>
  </div>
</template>
