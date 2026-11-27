<script setup lang="ts">
import { ref } from 'vue'
import { useIntervalFn } from '@vueuse/core'
import MachineCard from '~/components/machines/MachineCard.vue'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

defineProps<{
  machines: any[]
  loading?: boolean
}>()

const emit = defineEmits<{
  /** The card itself was activated (click / Enter / Space): open the station's detail view. */
  'open': [machine: any]
  'openTree': [stationId: string]
  'open3d': [machine: any]
  'openQuickView': [controller: any, machine: any]
  'openDecommission': [machine: any]
  'contextMenu': [machine: any, event: MouseEvent]
}>()

// Each card re-renders when its own station reports; this 15 s clock keeps "x min ago" moving for a
// station that went silent (which would otherwise keep saying "just now"). Not useNow(): its
// default scheduler is requestAnimationFrame, which re-rendered every card on every frame.
const now = ref(Date.now())
useIntervalFn(() => { now.value = Date.now() }, 15_000)
</script>

<template>
  <div>
    <!-- Loading skeleton -->
    <SkeletonCardGrid v-if="loading" :count="6" />

    <!-- Empty state -->
    <div v-else-if="machines.length === 0" class="text-center py-12 border border-dashed border-border rounded-lg">
      <p class="text-xs text-muted-foreground font-mono">{{ t('machines.card.empty') }}</p>
    </div>

    <!-- Card Grid -->
    <div v-else class="grid grid-cols-1 md:grid-cols-2 lg:grid-cols-3 gap-4">
      <MachineCard
        v-for="m in machines"
        :key="m.id"
        :m="m"
        :now="now"
        @open="emit('open', $event)"
        @open-tree="emit('openTree', $event)"
        @open3d="emit('open3d', $event)"
        @open-quick-view="(c, machine) => emit('openQuickView', c, machine)"
        @open-decommission="emit('openDecommission', $event)"
        @context-menu="(machine, event) => emit('contextMenu', machine, event)"
      />
    </div>
  </div>
</template>
