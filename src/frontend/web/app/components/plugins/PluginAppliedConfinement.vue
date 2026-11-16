<script setup lang="ts">
/**
 * What an agent applied when it started a plugin's process (`confinement` of the plugin status):
 * level, mechanism, applied or not, why it was refused, whether the agent's own policy let it run
 * unconfined, and the declared restrictions the host does not enforce.
 *
 * Props: confinement (null for plugins that are not separate processes), compact (one line: table cells).
 */
import { computed } from 'vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import { appliedConfinementState, confinementLevelInfo, mechanismLabel, type AppliedConfinement } from '~/utils/agentPlugins'

const props = withDefaults(defineProps<{ confinement: AppliedConfinement | null; compact?: boolean }>(), { compact: false })

const state = computed(() => appliedConfinementState(props.confinement))
const level = computed(() => confinementLevelInfo(props.confinement?.level))
</script>

<template>
  <span v-if="!confinement" class="text-muted-foreground" data-testid="plugin-applied-confinement" data-applied="none">Not a separate process</span>
  <div v-else class="space-y-1" data-testid="plugin-applied-confinement" :data-applied="state.label">
    <div class="flex flex-wrap items-center gap-x-2 gap-y-0.5">
      <StatusBadge plain :tone="state.tone" :label="state.label" />
      <span class="text-xs text-muted-foreground">{{ level.label }} · {{ mechanismLabel(confinement.mechanism) }}</span>
    </div>
    <p v-if="confinement.refusal" class="text-xs text-rose-800 dark:text-rose-300 [overflow-wrap:anywhere]" data-testid="plugin-confinement-refusal">{{ confinement.refusal }}</p>
    <p v-if="confinement.unconfinedByPolicy" class="text-xs text-amber-900 dark:text-amber-200" data-testid="plugin-unconfined-by-policy">
      The agent's own AllowUnconfinedPlugins setting lets this plugin run without the declared confinement.
    </p>
    <div v-if="confinement.notEnforced?.length" class="text-xs text-muted-foreground" data-testid="plugin-not-enforced">
      <span>Not enforced on this host:</span>
      <ul v-if="!compact || confinement.notEnforced.length <= 2" class="list-disc pl-4">
        <li v-for="(line, i) in confinement.notEnforced" :key="i" class="[overflow-wrap:anywhere]">{{ line }}</li>
      </ul>
      <span v-else> {{ confinement.notEnforced.length }} restrictions</span>
    </div>
  </div>
</template>
