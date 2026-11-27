<script setup lang="ts" generic="Row extends Record<string, any>">
/**
 * Dense, sortable table for lists and related records.
 *
 *   <DataTable :columns="columns" :rows="stations" row-key="id" :row-to="r => machinePath(r.id)"
 *              :group-by="r => r.lineGroupName" v-model:sort="sort" caption="Stations">
 *     <template #cell-status="{ row }"><StatusBadge plain :tone="tone(row)" :label="row.status" /></template>
 *   </DataTable>
 *
 * Props
 *  - columns   `{ key, label, sortable?, sortValue?, align?, class?, headClass?, hideBelow?, primary? }[]`
 *              sortValue(row) gives the value to sort by (default `row[key]`); numbers sort numerically,
 *              text with a numeric-aware locale compare; empty values always sort last.
 *              hideBelow 'sm' | 'md' | 'lg' | 'xl' | '2xl' hides a secondary column on narrower screens.
 *              primary marks the column that names the row (default: the first): it carries the row
 *              link and, in the stacked layout, becomes the row's heading.
 *  - rows      the records
 *  - rowKey    key field name or function
 *  - rowTo     route of the row's own page; the primary cell becomes a link and the whole row is clickable
 *  - sort      `{ key, dir }` (v-model:sort); a third click on a header clears the sort
 *  - groupBy   function returning the group label of a row: rows are grouped under a heading row,
 *              sorted inside each group; `groupOrder` sorts the group labels (default: alphabetical, numeric-aware)
 *  - narrow    'stack' (default): below 640 px every row becomes a block (primary cell as heading, the
 *              other cells as label / value pairs); 'scroll': the table scrolls sideways in its own container
 *  - caption   accessible name of the table (visually hidden)
 *  - empty     text when there are no rows (or use the `empty` slot)
 *  - dense     32 px rows instead of 40 px
 *  - selectedKey  key of the row to mark as selected
 * Slots: `cell-<key>` ({ row, value }), `head-<key>`, `group` ({ label, rows }), `empty`.
 * Emits `row-click` (row, event) for rows without `rowTo`.
 */
import { computed } from 'vue'
import type { RouteLocationRaw } from 'vue-router'
import { useRouter } from 'vue-router'
import { ArrowDown, ArrowUp, ArrowUpDown } from 'lucide-vue-next'
import { compareValues, groupRows, sortRows, type TableSort } from '~/utils/dataTable'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

export interface DataTableColumn<R = any> {
  key: string
  label: string
  sortable?: boolean
  sortValue?: (row: R) => unknown
  align?: 'left' | 'right' | 'center'
  class?: string
  headClass?: string
  hideBelow?: 'sm' | 'md' | 'lg' | 'xl' | '2xl'
  primary?: boolean
}

const props = withDefaults(defineProps<{
  columns: readonly DataTableColumn<Row>[]
  rows: readonly Row[]
  rowKey?: string | ((row: Row) => string | number)
  rowTo?: ((row: Row) => RouteLocationRaw | null | undefined) | null
  sort?: TableSort | null
  groupBy?: ((row: Row) => string | null | undefined) | null
  groupOrder?: ((a: string, b: string) => number) | null
  narrow?: 'stack' | 'scroll'
  caption?: string
  empty?: string
  dense?: boolean
  selectedKey?: string | number | null
}>(), {
  rowKey: 'id', rowTo: null, sort: null, groupBy: null, groupOrder: null,
  narrow: 'stack', caption: '', empty: '', dense: false, selectedKey: null
})

const emit = defineEmits<{
  'update:sort': [sort: TableSort | null]
  'row-click': [row: Row, event: MouseEvent]
}>()

const router = useRouter()

const HIDE: Record<string, string> = {
  sm: 'max-sm:hidden', md: 'max-md:hidden', lg: 'max-lg:hidden', xl: 'max-xl:hidden', '2xl': 'max-2xl:hidden'
}
// Stacked rows show every cell below 640 px; secondary columns hide only between 640 px and their breakpoint.
const HIDE_STACKED: Record<string, string> = {
  sm: '', md: 'sm:max-md:hidden', lg: 'sm:max-lg:hidden', xl: 'sm:max-xl:hidden', '2xl': 'sm:max-2xl:hidden'
}
const hideClass = (column: { hideBelow?: string }) =>
  column.hideBelow ? ((props.narrow === 'stack' ? HIDE_STACKED : HIDE)[column.hideBelow] ?? '') : ''
const ALIGN = { left: 'text-left', right: 'text-right', center: 'text-center' }

const stacked = computed(() => props.narrow === 'stack')
const primaryKey = computed(() => (props.columns.find(c => c.primary) ?? props.columns[0])?.key)
const keyOf = (row: Row, index: number) =>
  typeof props.rowKey === 'function' ? props.rowKey(row) : (row[props.rowKey] ?? index)

const sortColumn = computed(() => props.sort ? props.columns.find(c => c.key === props.sort!.key) : undefined)
const sorted = computed(() => {
  const column = sortColumn.value
  if (!props.sort || !column) return [...props.rows]
  return sortRows(props.rows, props.sort, column.sortValue ?? ((row: Row) => row[column.key]))
})
const groups = computed(() => props.groupBy
  ? groupRows(sorted.value, props.groupBy, props.groupOrder ?? ((a, b) => compareValues(a, b)))
  : [{ label: '', rows: sorted.value }])

function toggleSort(column: DataTableColumn<Row>) {
  if (!column.sortable) return
  const current = props.sort?.key === column.key ? props.sort.dir : null
  emit('update:sort', current === null ? { key: column.key, dir: 'asc' } : current === 'asc' ? { key: column.key, dir: 'desc' } : null)
}
const ariaSort = (column: DataTableColumn<Row>) => !column.sortable ? undefined
  : props.sort?.key === column.key ? (props.sort.dir === 'asc' ? 'ascending' : 'descending') : 'none'

/** A click on the row follows the row link, unless it hit a control or link inside the row. */
function onRowClick(row: Row, event: MouseEvent) {
  const target = event.target as HTMLElement | null
  if (target?.closest('a, button, input, select, textarea, label, [role="button"], [role="menuitem"], [data-no-row-click]')) return
  if (typeof window !== 'undefined' && window.getSelection()?.toString()) return
  const to = props.rowTo?.(row)
  if (to) {
    if (event.metaKey || event.ctrlKey) {
      const href = router?.resolve?.(to)?.href
      if (href) window.open(href, '_blank', 'noopener')
    } else {
      router?.push?.(to)
    }
    return
  }
  emit('row-click', row, event)
}
</script>

<template>
  <div class="w-full" :class="stacked ? 'sm:overflow-x-auto' : 'overflow-x-auto'" data-data-table>
    <table class="w-full border-collapse text-[13px]" :class="stacked ? 'max-sm:block' : 'min-w-max sm:min-w-0'">
      <caption v-if="caption" class="sr-only">{{ caption }}</caption>
      <thead :class="stacked ? 'max-sm:hidden' : ''">
        <tr class="border-b border-border">
          <th
            v-for="column in columns"
            :key="column.key"
            scope="col"
            :aria-sort="ariaSort(column)"
            class="px-3 text-xs font-medium text-muted-foreground whitespace-nowrap bg-muted/40"
            :class="[dense ? 'h-8' : 'h-9', ALIGN[column.align ?? 'left'], hideClass(column), column.headClass]"
          >
            <button
              v-if="column.sortable"
              type="button"
              class="inline-flex items-center gap-1 rounded-sm cursor-pointer hover:text-foreground focus-visible:outline-2 focus-visible:outline-ring"
              :class="props.sort?.key === column.key ? 'text-foreground' : ''"
              :data-testid="`sort-${column.key}`"
              @click="toggleSort(column)"
            >
              <slot :name="`head-${column.key}`">{{ column.label }}</slot>
              <ArrowUp v-if="props.sort?.key === column.key && props.sort.dir === 'asc'" class="size-3" aria-hidden="true" />
              <ArrowDown v-else-if="props.sort?.key === column.key" class="size-3" aria-hidden="true" />
              <ArrowUpDown v-else class="size-3 opacity-40" aria-hidden="true" />
            </button>
            <slot v-else :name="`head-${column.key}`">{{ column.label }}</slot>
          </th>
        </tr>
      </thead>
      <tbody v-for="group in groups" :key="group.label" :class="stacked ? 'max-sm:block' : ''">
        <tr v-if="groupBy" :class="stacked ? 'max-sm:block' : ''" data-group-row>
          <th
            :colspan="columns.length"
            scope="colgroup"
            class="px-3 py-1.5 text-left text-xs font-semibold text-foreground bg-muted/60 border-b border-border"
            :class="stacked ? 'max-sm:block' : ''"
          >
            <slot name="group" :label="group.label" :rows="group.rows">
              {{ group.label }} <span class="font-normal text-muted-foreground tabular-nums">{{ group.rows.length }}</span>
            </slot>
          </th>
        </tr>
        <tr
          v-for="(row, index) in group.rows"
          :key="keyOf(row, index)"
          class="border-b border-border last:border-b-0 transition-colors"
          :class="[
            stacked ? 'max-sm:block max-sm:px-3 max-sm:py-2.5' : '',
            rowTo || $attrs.onRowClick ? 'cursor-pointer hover:bg-muted/50' : '',
            selectedKey !== null && keyOf(row, index) === selectedKey ? 'bg-primary/5' : ''
          ]"
          :data-row-key="keyOf(row, index)"
          @click="onRowClick(row, $event)"
        >
          <td
            v-for="column in columns"
            :key="column.key"
            :data-label="column.label"
            class="px-3 align-middle"
            :class="[
              dense ? 'py-1.5' : 'py-2',
              ALIGN[column.align ?? 'left'],
              hideClass(column),
              stacked ? (column.key === primaryKey ? 'max-sm:block max-sm:px-0 max-sm:py-0 max-sm:text-left max-sm:mb-1' : 'dt-stack-cell max-sm:flex max-sm:justify-between max-sm:gap-3 max-sm:px-0 max-sm:py-0.5 max-sm:text-right') : '',
              column.class
            ]"
          >
            <slot :name="`cell-${column.key}`" :row="row" :value="row[column.key]">
              <NuxtLink
                v-if="column.key === primaryKey && rowTo && rowTo(row)"
                :to="rowTo(row)!"
                class="font-medium text-foreground hover:underline rounded-sm focus-visible:outline-2 focus-visible:outline-ring"
              >{{ row[column.key] ?? '—' }}</NuxtLink>
              <template v-else>{{ row[column.key] ?? '—' }}</template>
            </slot>
          </td>
        </tr>
      </tbody>
      <tbody v-if="rows.length === 0" :class="stacked ? 'max-sm:block' : ''">
        <tr :class="stacked ? 'max-sm:block' : ''">
          <td :colspan="columns.length" class="px-3 py-8 text-center text-sm text-muted-foreground" :class="stacked ? 'max-sm:block' : ''">
            <slot name="empty">{{ empty || t('common.state.nothingToShow') }}</slot>
          </td>
        </tr>
      </tbody>
    </table>
  </div>
</template>

<style scoped>
/* Stacked rows (below 640 px): every secondary cell is prefixed by its column label. */
@media (max-width: 639.98px) {
  .dt-stack-cell::before {
    content: attr(data-label);
    flex: none;
    text-align: left;
    font-size: 0.75rem;
    font-family: var(--default-font-family, ui-sans-serif, system-ui, sans-serif);
    font-weight: 400;
    color: var(--muted-foreground);
  }
  .dt-stack-cell:empty { display: none; }
}
</style>
