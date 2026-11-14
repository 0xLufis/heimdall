<script setup lang="ts">
import { computed } from 'vue'
import type { StationHealth } from '~/utils/groupRollup'

/** Stacked bar of a group's station health (running / maintenance / alarm / other). */
const props = defineProps<{ health: StationHealth }>()
const total = computed(() => props.health.running + props.health.maintenance + props.health.alarm + props.health.other)
const parts = computed(() => [
  { key: 'running', label: 'Running', value: props.health.running, cls: 'bg-emerald-500' },
  { key: 'maintenance', label: 'Maintenance', value: props.health.maintenance, cls: 'bg-amber-500' },
  { key: 'alarm', label: 'Line stop / critical ticket', value: props.health.alarm, cls: 'bg-rose-500' },
  { key: 'other', label: 'Idle / offline', value: props.health.other, cls: 'bg-slate-400' }
].filter(p => p.value > 0))
const title = computed(() => parts.value.map(p => `${p.label}: ${p.value}`).join(', ') || 'No stations')
</script>

<template>
  <div class="flex h-1.5 w-full overflow-hidden rounded-full bg-muted" role="img" :aria-label="title" :title="title">
    <div v-for="p in parts" :key="p.key" :class="p.cls" :style="{ width: `${(p.value / total) * 100}%` }" />
  </div>
</template>
