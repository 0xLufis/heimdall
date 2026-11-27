<script setup lang="ts">
import {
  Boxes,
  MapPin,
  Building,
  ExternalLink,
  Edit3,
  Send,
  History
} from 'lucide-vue-next'
import { computed, ref } from 'vue'
import { useMediaQuery } from '@vueuse/core'
import { Card, CardHeader, CardTitle, CardContent } from '~/components/ui/card'
import { Badge } from '~/components/ui/badge'
import { Button } from '~/components/ui/button'
import { useVirtualRows } from '~/composables/useVirtualRows'
import { chunkRows } from '~/utils/virtualWindow'
import { stockBadgeOf } from '~/utils/stockLevel'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t, tEnum } = useAppI18n()

const props = defineProps<{
  items: any[]
  loading?: boolean
  activeCurrency?: string
  exchangeRate?: number
  selectedId?: string
}>()

const emit = defineEmits<{
  'selectItem': [item: any]
  'editItem': [item: any]
  'useItem': [item: any]
  'auditItem': [item: any]
}>()

const getConditionBadge = (condition: string) => {
  switch (condition?.toLowerCase()) {
    case 'new':
      return { label: t('inventory.conditionShort.new'), class: 'border-emerald-500/40 text-emerald-400 bg-emerald-500/10' }
    case 'used':
      return { label: t('inventory.conditionShort.used'), class: 'border-cyan-500/40 text-cyan-400 bg-cyan-500/10' }
    case 'donor':
      return { label: t('inventory.conditionShort.donor'), class: 'border-border text-muted-foreground bg-muted' }
    case 'obsolete':
      return { label: t('inventory.conditionShort.obsolete'), class: 'border-amber-500/40 text-amber-400 bg-amber-500/10' }
    case 'scrap':
      return { label: t('inventory.conditionShort.scrap'), class: 'border-rose-500/40 text-rose-500 bg-rose-500/10' }
    default:
      return { label: condition || t('common.words.unknown'), class: 'border-border text-muted-foreground' }
  }
}

// One formatter per currency, not one per card and render (Intl.NumberFormat construction is slow).
const HUF_FORMAT = new Intl.NumberFormat('hu-HU')
const USD_FORMAT = new Intl.NumberFormat('en-US', { minimumFractionDigits: 2 })
const EUR_FORMAT = new Intl.NumberFormat('de-DE', { minimumFractionDigits: 2 })

const formatPrice = (priceEur: number) => {
  if (!priceEur && priceEur !== 0) return '-'
  const currency = props.activeCurrency || 'EUR'
  const rate = props.exchangeRate || 1
  const converted = priceEur * rate

  if (currency === 'HUF') {
    return `${HUF_FORMAT.format(Math.round(converted))} Ft`
  }
  if (currency === 'USD') {
    return `$${USD_FORMAT.format(converted)}`
  }
  return `€${EUR_FORMAT.format(converted)}`
}

// Windowed by grid row: the column count follows the grid's own breakpoints
// (grid-cols-1 sm:2 lg:3 xl:4), and only the rows of cards near the viewport are rendered.
const isSm = useMediaQuery('(min-width: 640px)')
const isLg = useMediaQuery('(min-width: 1024px)')
const isXl = useMediaQuery('(min-width: 1280px)')
const columns = computed(() => (isXl.value ? 4 : isLg.value ? 3 : isSm.value ? 2 : 1))
const cardRows = computed(() => chunkRows(props.items, columns.value))

const gridRef = ref<HTMLElement | null>(null)
const { range } = useVirtualRows({
  container: gridRef,
  count: () => cardRows.value.length,
  // A card (~210 px) plus the 16 px row gap, which each row carries as bottom padding.
  estimateRowHeight: 226,
  overscan: 3,
  initialRows: 6
})
const visibleRows = computed(() => cardRows.value.slice(range.value.start, range.value.end))
</script>

<template>
  <div>
    <!-- Skeleton loader -->
    <div v-if="loading" class="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-4 gap-4">
      <div v-for="i in 8" :key="i" class="h-56 rounded-lg border border-border bg-card animate-pulse" />
    </div>

    <!-- Empty State -->
    <div v-else-if="items.length === 0" class="text-center py-16 border border-dashed border-border rounded-lg">
      <Boxes class="w-10 h-10 text-muted-foreground/40 mx-auto mb-3" />
      <h3 class="text-sm font-semibold text-foreground">{{ t('inventory.grid.emptyTitle') }}</h3>
      <p class="text-xs text-muted-foreground mt-1">{{ t('inventory.grid.emptyHint') }}</p>
    </div>

    <!-- Card Grid (windowed by row; the spacers keep the full scroll height) -->
    <div v-else ref="gridRef" class="[overflow-anchor:none]">
      <div v-if="range.padTop" aria-hidden="true" :style="{ height: `${range.padTop}px` }" />
      <div
        v-for="(row, rowIndex) in visibleRows"
        :key="range.start + rowIndex"
        data-virtual-row
        class="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-4 gap-4 pb-4"
      >
        <Card
          v-for="item in row"
          :key="item.id"
          v-ctx:inventory="item"
          @click="emit('selectItem', item)"
          class="border bg-card hover:border-primary/50 transition-colors flex flex-col justify-between group overflow-hidden cursor-pointer"
          :class="item.id === selectedId ? 'border-primary ring-1 ring-primary/40 bg-primary/5' : 'border-border'"
        >
          <CardHeader class="pb-2 pt-4 px-4">
            <div class="flex items-start justify-between gap-2">
              <div>
                <div class="flex items-center gap-1.5 flex-wrap">
                  <span class="text-xs font-mono text-cyan-400 font-bold">
                    {{ item.customIdentifier || item.id?.substring(0, 8) }}
                  </span>
                  <span class="text-2xs text-muted-foreground">•</span>
                  <span class="text-2xs font-mono text-muted-foreground">
                    {{ tEnum('inventory.category', item.category || item.itemType || 'Hardware') }}
                  </span>
                </div>
                <CardTitle class="text-sm font-bold text-foreground mt-1 group-hover:text-primary transition-colors line-clamp-1">
                  {{ item.displayName || item.name }}
                </CardTitle>
              </div>

              <Badge
                variant="outline"
                :class="getConditionBadge(item.condition || 'new').class"
                class="text-2xs px-1.5 py-0 font-mono shrink-0"
              >
                {{ getConditionBadge(item.condition || 'new').label }}
              </Badge>
            </div>
          </CardHeader>

          <CardContent class="pt-0 pb-4 px-4 space-y-3">
            <!-- Metadata details -->
            <div class="space-y-1.5 text-xs text-muted-foreground bg-muted/20 p-2.5 rounded-lg border border-border/50 font-mono">
              <div class="flex items-center justify-between">
                <span class="flex items-center gap-1 text-xs truncate max-w-[140px]">
                  <Building class="w-3 h-3 text-muted-foreground shrink-0" />
                  <span class="truncate">{{ item.manufacturer?.name || item.manufacturer || t('inventory.table.defaultManufacturer') }}</span>
                </span>
                <span class="text-foreground font-bold text-xs">
                  {{ formatPrice(item.priceEur ?? item.unitPrice ?? 0) }}
                </span>
              </div>

              <div class="flex items-center justify-between text-xs">
                <span class="flex items-center gap-1 truncate max-w-[140px]">
                  <MapPin class="w-3 h-3 text-muted-foreground shrink-0" />
                  <span class="truncate">{{ item.location || item.storageLocation || t('inventory.table.defaultLocation') }}</span>
                </span>
                <Badge
                  variant="outline"
                  :class="stockBadgeOf(item).class"
                  class="text-2xs px-1.5 py-0 font-mono"
                >
                  {{ t('inventory.grid.qty', { count: item.quantity ?? item.stockQuantity ?? 1 }) }}
                </Badge>
              </div>
            </div>

            <!-- Bottom Action Buttons -->
            <div class="flex items-center justify-between pt-1 border-t border-border/40 text-xs">
              <div class="flex items-center gap-1">
                <Button
                  variant="ghost"
                  size="sm"
                  @click="emit('useItem', item)"
                  class="h-7 px-2 text-2xs text-muted-foreground hover:text-emerald-400 gap-1 cursor-pointer"
                  :title="t('inventory.grid.dispatchTitle')"
                >
                  <Send class="w-3 h-3 text-emerald-400" />
                  <span>{{ t('inventory.grid.dispatch') }}</span>
                </Button>

                <Button
                  variant="ghost"
                  size="sm"
                  @click="emit('auditItem', item)"
                  class="h-7 px-2 text-2xs text-muted-foreground hover:text-cyan-400 gap-1 cursor-pointer"
                  :title="t('inventory.grid.historyTitle')"
                >
                  <History class="w-3 h-3 text-cyan-400" />
                  <span>{{ t('inventory.grid.history') }}</span>
                </Button>
              </div>

              <div class="flex items-center gap-1">
                <Button
                  variant="ghost"
                  size="sm"
                  @click="emit('editItem', item)"
                  class="h-7 px-2 text-2xs text-muted-foreground hover:text-foreground cursor-pointer"
                  :title="t('inventory.actions.editItem')"
                >
                  <Edit3 class="w-3 h-3" />
                </Button>

                <NuxtLink
                  :to="`/dashboard/inventory/${item.id}`"
                  class="inline-flex items-center justify-center h-7 px-2 text-2xs text-muted-foreground hover:text-primary transition-colors"
                  :title="t('inventory.actions.inspectItem')"
                >
                  <ExternalLink class="w-3 h-3" />
                </NuxtLink>
              </div>
            </div>
          </CardContent>
        </Card>
      </div>
      <div v-if="range.padBottom" aria-hidden="true" :style="{ height: `${range.padBottom}px` }" />
    </div>
  </div>
</template>
