<script setup lang="ts">
import {
  Cpu,
  HardDrive,
  Edit3,
  ArrowUpRight,
  Send,
  History,
  Building,
  MapPin,
} from 'lucide-vue-next'
import { computed, ref, watch } from 'vue'
import { Card, CardContent } from '~/components/ui/card'
import { useVirtualRows } from '~/composables/useVirtualRows'

const props = defineProps<{
  items: any[]
  type?: string
  classification?: string
  tracking?: string
  loading?: boolean
  columns?: Record<string, boolean>
  isChild?: boolean
  activeCurrency?: string
  exchangeRate?: number
  selectedId?: string
  /**
   * Rows of the whole list when `items` holds only the pages loaded so far (server-side paging): the
   * table scrolls over all of them, shows placeholders for rows not loaded yet and asks for them
   * with `need-rows`. Without it the table shows `items` as before.
   */
  totalCount?: number
}>()

const emit = defineEmits<{
  (e: 'select', item: any): void
  (e: 'edit', item: any): void
  (e: 'use', item: any): void
  (e: 'audit', item: any): void
  /** Rows up to this index are in the window but not loaded (only with `totalCount`). */
  (e: 'need-rows', end: number): void
}>()

// One formatter per currency, not one per cell and render (Intl.NumberFormat construction is slow).
const HUF_FORMAT = new Intl.NumberFormat('hu-HU')
const USD_FORMAT = new Intl.NumberFormat('en-US', { minimumFractionDigits: 2 })
const EUR_FORMAT = new Intl.NumberFormat('de-DE', { minimumFractionDigits: 2 })

const formatCurrency = (val: any) => {
  if (!val && val !== 0) return '-'
  const currency = props.activeCurrency || 'EUR'
  const rate = props.exchangeRate || 1
  const converted = Number(val) * rate

  if (currency === 'HUF') {
    return `${HUF_FORMAT.format(Math.round(converted))} Ft`
  }
  if (currency === 'USD') {
    return `$${USD_FORMAT.format(converted)}`
  }
  return `€${EUR_FORMAT.format(converted)}`
}

const getStockBadge = (quantity: number = 0, minQuantity: number = 1) => {
  if (quantity <= 0) {
    return { label: 'Depleted (0)', class: 'border-rose-500/40 text-rose-500 bg-rose-500/10' }
  }
  if (quantity <= minQuantity) {
    return { label: `Low (${quantity})`, class: 'border-amber-500/40 text-amber-500 bg-amber-500/10' }
  }
  return { label: `In Stock (${quantity})`, class: 'border-emerald-500/40 text-emerald-500 bg-emerald-500/10' }
}

// Only the rows near the viewport are rendered (an 800-part registry was ~87,000 DOM nodes and
// took seconds to mount); spacer rows keep the table's full scroll height.
const tbodyRef = ref<HTMLElement | null>(null)
const rowCount = computed(() => Math.max(props.items.length, props.totalCount ?? 0))
const { range } = useVirtualRows({
  container: tbodyRef,
  count: () => rowCount.value,
  estimateRowHeight: 57,
  overscan: 10,
  initialRows: 30,
})
const visibleItems = computed(() => props.items.slice(range.value.start, range.value.end))
// Window rows past the loaded pages: placeholders of the row height until their page arrives.
const placeholderRows = computed(() => Math.max(0, range.value.end - Math.max(range.value.start, props.items.length)))
watch(() => range.value.end, (end) => {
  if (props.totalCount !== undefined && end > props.items.length) emit('need-rows', end)
}, { immediate: true })

// Plain elements with the classes the ui/ Table, Badge and Button components would render: the
// components cost an instance each, seven to twelve per row.
const BADGE = 'inline-flex items-center justify-center rounded-full border tracking-wider max-w-full truncate whitespace-nowrap leading-none font-mono'
const ICON_BUTTON = 'inline-flex items-center justify-center rounded-md transition-all cursor-pointer outline-none focus-visible:ring-ring/50 focus-visible:ring-[3px] hover:bg-accent dark:hover:bg-accent/50 h-7 w-7 p-0 text-muted-foreground'
const HEAD = 'h-12 px-4 py-3 text-left align-middle uppercase tracking-wider font-semibold text-muted-foreground text-xs'
</script>

<template>
  <Card class="border-border shadow-xs overflow-hidden bg-card" :class="{'!bg-transparent !shadow-none !border-none': isChild}">
    <CardContent class="p-0">
      <!-- Loading Skeleton -->
      <div v-if="loading" class="p-4 space-y-3">
        <div v-for="i in 5" :key="i" class="h-10 rounded-lg bg-muted/40 animate-pulse" />
      </div>

      <!-- Empty State -->
      <div v-else-if="rowCount === 0" class="text-center py-12 text-xs font-mono text-muted-foreground">
        No inventory items match the current criteria.
      </div>

      <!-- Responsive Data Table (windowed: only the rows near the viewport are in the DOM) -->
      <div v-else class="overflow-x-auto">
        <table class="w-full caption-bottom text-sm [overflow-anchor:none]">
          <thead class="bg-muted/40">
            <tr class="border-b border-border">
              <th :class="HEAD" class="min-w-[220px]">Asset Identity & Class</th>
              <th :class="HEAD" class="min-w-[140px]">Manufacturer</th>
              <th :class="HEAD" class="min-w-[130px]">Location / Storage</th>
              <th :class="HEAD" class="min-w-[110px]">Stock Level</th>
              <th :class="HEAD" class="min-w-[100px] !text-right">Unit Value</th>
              <th :class="HEAD" class="min-w-[130px] !text-right">Actions</th>
            </tr>
          </thead>

          <tbody ref="tbodyRef">
            <tr v-if="range.padTop > 0" aria-hidden="true" :style="{ height: `${range.padTop}px` }">
              <td colspan="6" class="p-0 border-0" />
            </tr>
            <tr
              v-for="item in visibleItems"
              :key="item.id"
              v-ctx:inventory="item"
              data-virtual-row
              @click="emit('select', item)"
              class="border-b border-border/50 hover:bg-muted/40 transition-colors group text-xs cursor-pointer"
              :class="item.id === selectedId ? 'bg-primary/10 border-l-2 border-l-primary' : ''"
            >
              <!-- Asset Identity -->
              <td class="px-4 py-3 align-middle">
                <div class="flex items-center gap-2.5">
                  <div class="p-1.5 rounded-lg bg-primary/10 text-primary border border-primary/20 shrink-0">
                    <component :is="(item.category || item.itemType || '').toLowerCase().includes('soft') ? HardDrive : Cpu" class="w-4 h-4" />
                  </div>
                  <div>
                    <div class="flex items-center gap-1.5">
                      <span class="font-mono text-[10px] text-cyan-400 font-bold uppercase">
                        {{ item.customIdentifier || item.id?.substring(0, 8) }}
                      </span>
                      <span :class="BADGE" class="text-[9px] px-1 py-0 font-bold text-muted-foreground">
                        {{ item.category || item.itemType || 'Hardware' }}
                      </span>
                    </div>
                    <div class="font-semibold text-foreground mt-0.5 line-clamp-1 group-hover:text-primary transition-colors">
                      {{ item.displayName || item.name }}
                    </div>
                  </div>
                </div>
              </td>

              <!-- Manufacturer -->
              <td class="px-4 py-3 align-middle font-mono text-muted-foreground">
                <div class="flex items-center gap-1.5 truncate max-w-[160px]">
                  <Building class="w-3.5 h-3.5 text-muted-foreground shrink-0" />
                  <span class="truncate">{{ item.manufacturer?.name || item.manufacturer || 'OEM Standard' }}</span>
                </div>
              </td>

              <!-- Storage Location -->
              <td class="px-4 py-3 align-middle font-mono text-muted-foreground">
                <div class="flex items-center gap-1.5 truncate max-w-[150px]">
                  <MapPin class="w-3.5 h-3.5 text-muted-foreground shrink-0" />
                  <span class="truncate">{{ item.location || item.storageLocation || 'Warehouse Central' }}</span>
                </div>
              </td>

              <!-- Stock Level -->
              <td class="px-4 py-3 align-middle">
                <span
                  :class="[BADGE, getStockBadge(item.quantity ?? item.stockQuantity ?? 1, item.minQuantity || 1).class]"
                  class="text-[10px] px-2 py-0.5 font-bold"
                >
                  {{ getStockBadge(item.quantity ?? item.stockQuantity ?? 1, item.minQuantity || 1).label }}
                </span>
              </td>

              <!-- Valuation -->
              <td class="px-4 py-3 align-middle font-mono text-foreground font-semibold text-right">
                {{ formatCurrency(item.priceEur ?? item.unitPrice ?? 0) }}
              </td>

              <!-- Actions (stop: the row's own click would otherwise reset the inspector to Overview) -->
              <td class="px-4 py-3 align-middle text-right">
                <div class="flex items-center justify-end gap-1">
                  <button
                    type="button"
                    :class="ICON_BUTTON"
                    class="hover:text-emerald-400"
                    title="Dispatch part"
                    @click.stop="emit('use', item)"
                  >
                    <Send class="w-3.5 h-3.5" />
                  </button>

                  <button
                    type="button"
                    :class="ICON_BUTTON"
                    class="hover:text-cyan-400"
                    title="Audit history"
                    @click.stop="emit('audit', item)"
                  >
                    <History class="w-3.5 h-3.5" />
                  </button>

                  <button
                    type="button"
                    :class="ICON_BUTTON"
                    class="hover:text-foreground"
                    title="Edit item"
                    @click.stop="emit('edit', item)"
                  >
                    <Edit3 class="w-3.5 h-3.5" />
                  </button>

                  <NuxtLink
                    :to="`/dashboard/inventory/${item.id}`"
                    class="inline-flex items-center justify-center h-7 w-7 text-muted-foreground hover:text-primary transition-colors"
                    title="Inspect item"
                    @click.stop
                  >
                    <ArrowUpRight class="w-3.5 h-3.5" />
                  </NuxtLink>
                </div>
              </td>
            </tr>
            <tr
              v-for="n in placeholderRows"
              :key="`placeholder-${n}`"
              data-virtual-row
              aria-hidden="true"
              class="border-b border-border/50"
            >
              <td colspan="6" class="px-4 py-3">
                <div class="h-[33px] rounded-md bg-muted/40 animate-pulse" />
              </td>
            </tr>
            <tr v-if="range.padBottom > 0" aria-hidden="true" :style="{ height: `${range.padBottom}px` }">
              <td colspan="6" class="p-0 border-0" />
            </tr>
          </tbody>
        </table>
      </div>
    </CardContent>
  </Card>
</template>
