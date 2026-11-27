<script setup lang="ts">
import { computed } from 'vue'
import type { StationHealth } from '~/utils/groupRollup'
import { useAppI18n } from '~/composables/useAppI18n'

/** Stacked bar of a group's station health (running / maintenance / alarm / other). */
const props = defineProps<{ health: StationHealth }>()
// i18n: every user-visible text goes through t()
const { t } = useAppI18n()
const total = computed(() => props.health.running + props.health.maintenance + props.health.alarm + props.health.other)
const parts = computed(() => [
  { key: 'running', label: t('groups.health.running'), value: props.health.running, cls: 'bg-emerald-500' },
  { key: 'maintenance', label: t('groups.health.maintenance'), value: props.health.maintenance, cls: 'bg-amber-500' },
  { key: 'alarm', label: t('groups.health.alarm'), value: props.health.alarm, cls: 'bg-rose-500' },
  { key: 'other', label: t('groups.health.idleOffline'), value: props.health.other, cls: 'bg-slate-400' }
].filter(p => p.value > 0))
const title = computed(() => parts.value.map(p => `${p.label}: ${p.value}`).join(', ') || t('groups.health.noStations'))
</script>

<template>
  <div class="flex h-1.5 w-full overflow-hidden rounded-full bg-muted" role="img" :aria-label="title" :title="title">
    <div v-for="p in parts" :key="p.key" :class="p.cls" :style="{ width: `${(p.value / total) * 100}%` }" />
  </div>
</template>
