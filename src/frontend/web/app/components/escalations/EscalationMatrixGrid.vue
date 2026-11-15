<script setup lang="ts">
import { computed } from 'vue'
import { AlertCircle, AlertTriangle, ArrowLeft, ArrowRight, BellRing, Hand, Plus, Trash2, Users } from 'lucide-vue-next'
import { Popover, PopoverContent, PopoverTrigger } from '~/components/ui/popover'
import EscalationCellEditor from '~/components/escalations/EscalationCellEditor.vue'
import EscalationLadder from '~/components/escalations/EscalationLadder.vue'
import {
  HANDOVER_LABELS, MAX_LEVELS, MIN_LEVELS, ROW_HINTS, ROW_KEYS, ROW_LABELS,
  addLevel, cellIssues, cellOf, formatMinutes, levelTone, moveLevel, removeLevel, renameLevel, rowThresholds, setRowEnabled, targetLabel, updateCell,
  type EscalationCell, type EscalationDirectory, type EscalationMatrix, type HandoverMode, type MatrixValidation, type RowKey
} from '~/utils/escalationMatrix'

/**
 * The visual matrix editor: rows are ticket classes (line stop overrides the priorities), columns are levels.
 * Each cell shows when the level triggers, who it goes to and how (handover); clicking it opens the cell editor.
 * Level headers rename, reorder and remove levels; under each row its ladder shows the thresholds to scale.
 * From the `md` breakpoint down the grid becomes one card per row.
 */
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
</script>

<template>
  <div class="space-y-3" data-testid="escalation-matrix-grid">
    <!-- ───────── Desktop / tablet: the grid ───────── -->
    <div class="hidden md:block overflow-x-auto rounded-xl border border-border bg-card">
      <div class="grid" :style="gridStyle" role="table" aria-label="Escalation matrix">
        <!-- header -->
        <div role="row" class="contents">
          <div role="columnheader" class="sticky left-0 z-10 bg-card border-b border-border p-3 text-[11px] font-semibold uppercase tracking-wider text-muted-foreground flex items-end">
            Ticket class · level
          </div>
          <div
            v-for="(level, i) in matrix.levels"
            :key="level.id"
            role="columnheader"
            class="border-b border-l border-border p-2 space-y-1.5"
            :data-level-header="level.id"
          >
            <div class="flex items-center gap-1.5">
              <span class="shrink-0 rounded-full border px-1.5 text-[11px] font-bold tabular-nums" :class="levelTone(i + 1)">L{{ i + 1 }}</span>
              <input
                :value="level.name"
                :readonly="readonly"
                maxlength="64"
                class="min-w-0 flex-1 rounded border border-transparent bg-transparent px-1 py-0.5 text-sm font-semibold hover:border-border focus-visible:border-input focus-visible:outline-2 focus-visible:outline-ring"
                :class="levelIssue(i) ? 'border-destructive' : ''"
                :aria-label="`Name of level ${i + 1}`"
                :aria-invalid="!!levelIssue(i)"
                data-testid="level-name"
                @change="set(renameLevel(matrix, level.id, ($event.target as HTMLInputElement).value))"
              >
            </div>
            <p v-if="levelIssue(i)" class="text-[11px] text-destructive">{{ levelIssue(i)!.message }}</p>
            <div v-if="!readonly" class="flex items-center gap-0.5 text-muted-foreground">
              <button type="button" class="p-1 rounded hover:bg-muted hover:text-foreground disabled:opacity-30 cursor-pointer" :disabled="i === 0" :aria-label="`Move ${level.name} left`" @click="set(moveLevel(matrix, level.id, -1))">
                <ArrowLeft class="size-3.5" />
              </button>
              <button type="button" class="p-1 rounded hover:bg-muted hover:text-foreground disabled:opacity-30 cursor-pointer" :disabled="i === matrix.levels.length - 1" :aria-label="`Move ${level.name} right`" @click="set(moveLevel(matrix, level.id, 1))">
                <ArrowRight class="size-3.5" />
              </button>
              <button type="button" class="ml-auto p-1 rounded hover:bg-destructive/10 hover:text-destructive disabled:opacity-30 cursor-pointer" :disabled="matrix.levels.length <= MIN_LEVELS" :aria-label="`Remove ${level.name}`" data-testid="remove-level" @click="set(removeLevel(matrix, level.id))">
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
                <span class="font-semibold text-sm" :class="row!.key === 'LineStop' ? 'text-destructive' : ''">{{ ROW_LABELS[row!.key as RowKey] }}</span>
                <label class="inline-flex items-center gap-1 text-[11px] text-muted-foreground cursor-pointer" :title="row!.enabled ? 'Row escalates automatically' : 'Row disabled'">
                  <input type="checkbox" class="size-3.5 accent-orange-600" :checked="row!.enabled" :disabled="readonly" :aria-label="`${ROW_LABELS[row!.key as RowKey]} row enabled`" data-testid="row-enabled" @change="set(setRowEnabled(matrix, row!.key, ($event.target as HTMLInputElement).checked))">
                  on
                </label>
              </div>
              <p class="text-[11px] text-muted-foreground leading-snug">{{ ROW_HINTS[row!.key as RowKey] }}</p>
              <p v-if="rowWarning(row!.key)" class="text-[11px] text-amber-700 dark:text-amber-400 flex gap-1"><AlertTriangle class="size-3 shrink-0 mt-0.5" />{{ rowWarning(row!.key)!.message }}</p>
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
                    :aria-label="`${ROW_LABELS[row!.key as RowKey]}, L${i + 1} ${level.name}: ${cellState(row!.key, level.id).cell?.enabled ? `after ${formatMinutes(cellState(row!.key, level.id).cell!.thresholdMinutes)} to ${targetLabel(cellState(row!.key, level.id).cell!.target)}` : 'off'}${cellState(row!.key, level.id).errors.length ? ', has errors' : ''}`"
                  >
                    <template v-if="cellState(row!.key, level.id).cell?.enabled">
                      <span class="flex items-center gap-1 text-base font-bold tabular-nums leading-tight">
                        {{ formatMinutes(cellState(row!.key, level.id).cell!.thresholdMinutes) }}
                        <AlertCircle v-if="cellState(row!.key, level.id).errors.length" class="size-3.5 text-destructive" aria-hidden="true" />
                      </span>
                      <span class="block truncate text-xs text-foreground/80">{{ targetLabel(cellState(row!.key, level.id).cell!.target) }}</span>
                      <span class="mt-0.5 flex items-center gap-1 text-[11px] text-muted-foreground">
                        <component :is="HANDOVER_ICONS[cellState(row!.key, level.id).cell!.handover]" class="size-3" aria-hidden="true" />
                        {{ HANDOVER_LABELS[cellState(row!.key, level.id).cell!.handover as HandoverMode] ?? cellState(row!.key, level.id).cell!.handover }}
                      </span>
                    </template>
                    <span v-else class="flex h-full items-center justify-center text-xs text-muted-foreground">— off —</span>
                  </button>
                </PopoverTrigger>
                <PopoverContent class="w-80" align="start">
                  <EscalationCellEditor
                    v-if="cellState(row!.key, level.id).cell"
                    :cell="cellState(row!.key, level.id).cell!"
                    :row-label="ROW_LABELS[row!.key as RowKey]"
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
            <div role="cell" class="sticky left-0 z-10 bg-card px-3 pb-2 text-[11px] text-muted-foreground self-center">
              Timeline
            </div>
            <div role="cell" class="border-l border-border pb-1" :style="{ gridColumn: `2 / span ${matrix.levels.length}` }" :class="row!.enabled ? '' : 'bg-muted/30'">
              <EscalationLadder :steps="ladderSteps(row!.key)" :label="`${ROW_LABELS[row!.key as RowKey]} ladder`" />
            </div>
          </div>
        </template>
      </div>
    </div>

    <!-- ───────── Mobile: one card per row ───────── -->
    <div class="md:hidden space-y-3">
      <div class="rounded-xl border border-border bg-card p-3 space-y-2">
        <p class="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground">Levels</p>
        <div v-for="(level, i) in matrix.levels" :key="level.id" class="flex items-center gap-2">
          <span class="shrink-0 rounded-full border px-1.5 text-[11px] font-bold" :class="levelTone(i + 1)">L{{ i + 1 }}</span>
          <input :value="level.name" :readonly="readonly" maxlength="64" class="min-w-0 flex-1 h-8 rounded-md border border-input bg-background px-2 text-sm" :aria-label="`Name of level ${i + 1}`" @change="set(renameLevel(matrix, level.id, ($event.target as HTMLInputElement).value))">
          <template v-if="!readonly">
            <button type="button" class="p-1.5 rounded hover:bg-muted disabled:opacity-30" :disabled="i === 0" :aria-label="`Move ${level.name} up`" @click="set(moveLevel(matrix, level.id, -1))"><ArrowLeft class="size-4 rotate-90" /></button>
            <button type="button" class="p-1.5 rounded hover:bg-destructive/10 disabled:opacity-30" :disabled="matrix.levels.length <= MIN_LEVELS" :aria-label="`Remove ${level.name}`" @click="set(removeLevel(matrix, level.id))"><Trash2 class="size-4" /></button>
          </template>
        </div>
        <button v-if="!readonly" type="button" class="inline-flex items-center gap-1 text-xs text-primary disabled:opacity-40" :disabled="matrix.levels.length >= MAX_LEVELS" @click="set(addLevel(matrix))">
          <Plus class="size-3.5" /> Add level
        </button>
      </div>

      <div v-for="row in rows" :key="row!.key" class="rounded-xl border border-border bg-card" :data-row-card="row!.key">
        <div class="flex items-center justify-between gap-2 p-3 pb-1">
          <div>
            <p class="font-semibold text-sm" :class="row!.key === 'LineStop' ? 'text-destructive' : ''">{{ ROW_LABELS[row!.key as RowKey] }}</p>
            <p class="text-[11px] text-muted-foreground">{{ ROW_HINTS[row!.key as RowKey] }}</p>
          </div>
          <label class="inline-flex items-center gap-1 text-xs text-muted-foreground">
            <input type="checkbox" class="size-4 accent-orange-600" :checked="row!.enabled" :disabled="readonly" :aria-label="`${ROW_LABELS[row!.key as RowKey]} row enabled`" @change="set(setRowEnabled(matrix, row!.key, ($event.target as HTMLInputElement).checked))">
            on
          </label>
        </div>
        <EscalationLadder :steps="ladderSteps(row!.key)" compact :label="`${ROW_LABELS[row!.key as RowKey]} ladder`" />
        <ul class="divide-y divide-border border-t border-border">
          <li v-for="(level, i) in matrix.levels" :key="level.id">
            <Popover>
              <PopoverTrigger as-child>
                <button type="button" class="w-full flex items-center gap-3 px-3 py-2 text-left" :class="[cellState(row!.key, level.id).errors.length ? 'bg-destructive/5' : '', cellState(row!.key, level.id).cell?.enabled ? '' : 'opacity-55']">
                  <span class="shrink-0 rounded-full border px-1.5 text-[11px] font-bold" :class="levelTone(i + 1)">L{{ i + 1 }}</span>
                  <span class="min-w-0 flex-1">
                    <span class="block text-xs font-medium truncate">{{ level.name }}</span>
                    <span class="block text-[11px] text-muted-foreground truncate">
                      {{ cellState(row!.key, level.id).cell?.enabled ? `${targetLabel(cellState(row!.key, level.id).cell!.target)} · ${HANDOVER_LABELS[cellState(row!.key, level.id).cell!.handover as HandoverMode] ?? ''}` : 'off' }}
                    </span>
                  </span>
                  <span class="shrink-0 text-sm font-bold tabular-nums">{{ cellState(row!.key, level.id).cell?.enabled ? formatMinutes(cellState(row!.key, level.id).cell!.thresholdMinutes) : '' }}</span>
                  <AlertCircle v-if="cellState(row!.key, level.id).errors.length" class="size-4 text-destructive" aria-label="has errors" />
                </button>
              </PopoverTrigger>
              <PopoverContent class="w-[min(20rem,calc(100vw-2rem))]" align="center">
                <EscalationCellEditor
                  v-if="cellState(row!.key, level.id).cell"
                  :cell="cellState(row!.key, level.id).cell!"
                  :row-label="ROW_LABELS[row!.key as RowKey]"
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
