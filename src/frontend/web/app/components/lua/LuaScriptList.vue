<script setup lang="ts">
import { formatTime } from '~/utils/dateFormat'
import { enumLabel } from '~/utils/enumLabels'
import { computed, ref } from 'vue'
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { Badge } from '@/components/ui/badge'
import type { LuaScriptRecord } from '~/types/lua'
import { isGlobalRow } from '~/utils/tenantRows'

/** The scripts sidebar: trigger filter and the script cards. */
const props = defineProps<{ scripts: LuaScriptRecord[]; selectedId: string | null }>()
const emit = defineEmits<{ (e: 'select', script: LuaScriptRecord): void }>()

const FILTERS = [
  { value: 'all', label: 'All' },
  { value: 'TelemetryChange', label: 'Telemetry' },
  { value: 'SlaPreventiveCheck', label: 'SLA / Tickets' },
  { value: 'Scheduled', label: 'Scheduled' },
  { value: 'UiExtension', label: 'UI Ext' }
] as const

const filter = ref<string>('all')
const filtered = computed(() => (filter.value === 'all' ? props.scripts : props.scripts.filter(s => s.triggerType === filter.value)))
</script>

<template>
  <Card>
    <CardHeader class="pb-3">
      <div class="flex items-center justify-between">
        <CardTitle class="text-base font-semibold">Automation Scripts</CardTitle>
        <Badge variant="secondary">{{ filtered.length }}</Badge>
      </div>
      <div class="flex flex-wrap gap-1 pt-2">
        <button
          v-for="f in FILTERS"
          :key="f.value"
          class="rounded px-2 py-1 text-xs transition-colors"
          :class="filter === f.value ? 'bg-primary font-medium text-primary-foreground' : 'bg-muted text-muted-foreground hover:bg-muted/80'"
          :data-testid="`script-filter-${f.value}`"
          @click="filter = f.value"
        >
          {{ f.label }}
        </button>
      </div>
    </CardHeader>

    <CardContent class="max-h-[620px] space-y-1 overflow-y-auto p-2">
      <div
        v-for="s in filtered"
        :key="s.id"
        class="cursor-pointer rounded-lg border p-3 text-left transition-colors"
        :class="selectedId === s.id ? 'border-primary bg-primary/5' : 'border-border/60 hover:border-border hover:bg-muted/40'"
        data-testid="script-list-item"
        @click="emit('select', s)"
      >
        <div class="flex items-start justify-between gap-2">
          <span class="line-clamp-1 text-sm font-medium text-foreground">{{ s.name }}</span>
          <Badge v-if="isGlobalRow(s)" variant="outline" class="h-4 shrink-0 px-1.5 py-0 text-2xs text-muted-foreground" title="Global script (platform-owned)">
            Global
          </Badge>
          <Badge v-if="s.runAsIsSystem" variant="outline" class="h-4 shrink-0 px-1.5 py-0 text-2xs text-muted-foreground" title="Runs as the built-in system identity: it shipped with Heimdall and nobody has saved it since" data-testid="script-list-system">
            System
          </Badge>
          <Badge :variant="s.isActive ? 'default' : 'secondary'" class="h-4 shrink-0 px-1.5 py-0 text-2xs">
            {{ enumLabel(s.triggerType) }}
          </Badge>
        </div>
        <p class="mt-1 line-clamp-2 text-xs text-muted-foreground">
          {{ s.description || 'No description provided' }}
        </p>
        <div class="mt-2 flex items-center justify-between text-2xs text-muted-foreground/70">
          <span>{{ s.isActive ? 'Active' : 'Disabled' }}</span>
          <span v-if="s.lastExecutedAt">Ran {{ formatTime(s.lastExecutedAt, true) }}</span>
        </div>
      </div>
    </CardContent>
  </Card>
</template>
