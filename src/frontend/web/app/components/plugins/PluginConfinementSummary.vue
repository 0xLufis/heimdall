<script setup lang="ts">
/**
 * The OS confinement a plugin declares in its signed manifest, as the server reads it
 * (`PluginConfinementSummary` of `POST plugin/inspect` and the registration response): level,
 * network, file-system paths, and the `implies` list of what that means on an agent.
 */
import { computed } from 'vue'
import PropertyList, { type PropertyItem } from '~/components/common/PropertyList.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import { confinementLevelInfo, networkLabel, pathsLabel, type PluginConfinementSummary } from '~/utils/agentPlugins'

const props = defineProps<{ confinement: PluginConfinementSummary }>()

const level = computed(() => confinementLevelInfo(props.confinement.level))
const facts = computed<PropertyItem[]>(() => [
  { key: 'network', label: 'Network', value: networkLabel(props.confinement.network) },
  { key: 'read', label: 'Declared read paths', value: pathsLabel(props.confinement.readOnlyPaths, 'Anywhere the account may read') },
  { key: 'write', label: 'Declared write paths', value: pathsLabel(props.confinement.writablePaths, 'Anywhere the account may write') },
  { key: 'process', label: 'Further processes', value: props.confinement.mayStartProcesses ? 'May start them' : 'May not start them' },
  { key: 'display', label: 'Interactive desktop', value: props.confinement.mayShowWindows ? 'May show windows' : 'No access' }
])
</script>

<template>
  <div class="space-y-3" data-testid="plugin-confinement" :data-level="confinement.level">
    <div class="flex flex-wrap items-center gap-x-3 gap-y-1">
      <span class="text-[13px] font-medium text-foreground">Confinement</span>
      <StatusBadge :tone="level.tone" :label="level.label" data-testid="plugin-confinement-level" />
      <span class="text-xs text-muted-foreground">{{ confinement.declared ? 'declared in the manifest' : 'not declared: the default applies' }}</span>
    </div>
    <p v-if="level.meaning" class="text-xs text-muted-foreground max-w-prose">{{ level.meaning }}</p>
    <p
      v-if="confinement.level === 'none'"
      class="rounded-md border border-rose-600/40 bg-rose-500/10 px-3 py-2 text-xs text-rose-800 dark:text-rose-200"
      role="note" data-testid="plugin-confinement-none"
    >This plugin asks to run without OS confinement. Countersign it only if you have read its code.</p>
    <PropertyList :items="facts" dense />
    <div>
      <p class="text-xs text-muted-foreground mb-1">What this implies on an agent</p>
      <ul class="space-y-1 text-[13px] text-foreground list-disc pl-5" data-testid="plugin-confinement-implies">
        <li v-for="(line, i) in confinement.implies" :key="i" class="[overflow-wrap:anywhere]">{{ line }}</li>
      </ul>
    </div>
  </div>
</template>
