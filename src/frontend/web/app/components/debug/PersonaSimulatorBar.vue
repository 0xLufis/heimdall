<script setup lang="ts">
/**
 * Role simulator bar of the delegations manager (switch the test persona live to check the governance tiers):
 * a dev / debug feature, compiled only into dev builds (`__HEIMDALL_DEV__`; DelegationsManager loads it lazily
 * and a production build drops it).
 */
import { Badge } from '~/components/ui/badge'
import { useAuthSession, DEMO_PERSONAS } from '~/composables/useAuthSession'
import { roleLabel } from '~/utils/roles'

const { user, dedicationTier, setSimulatedPersona } = useAuthSession()
</script>

<template>
  <div class="mt-4 p-2.5 bg-muted/40 rounded-lg border border-border flex flex-wrap items-center justify-between gap-2">
    <div class="flex items-center gap-2">
      <span class="text-2xs font-semibold uppercase tracking-wide text-muted-foreground flex items-center gap-1.5">
        <span>Simulate Role Persona:</span>
      </span>
      <div class="flex flex-wrap gap-1">
        <button
          v-for="p in DEMO_PERSONAS"
          :key="p.id"
          type="button"
          @click="setSimulatedPersona(p)"
          class="px-2 py-1 rounded-lg text-2xs font-bold transition-colors flex items-center gap-1"
          :class="[
            user?.name === p.name
              ? 'bg-indigo-600 text-white ring-1 ring-indigo-400'
              : 'bg-card border border-border text-muted-foreground hover:text-foreground hover:bg-muted'
          ]"
        >
          <span>{{ p.name.replace(' (Plant Manager)', '') }}</span>
          <span class="text-2xs opacity-70">({{ roleLabel(p.role) }})</span>
        </button>
      </div>
    </div>

    <!-- Active Tier Badge -->
    <div class="flex items-center gap-1.5">
      <span class="text-2xs font-mono text-muted-foreground">Tier:</span>
      <Badge variant="outline" class="text-2xs font-semibold"
             :class="[
               dedicationTier === 'self' ? 'border-amber-500/40 text-amber-800 dark:text-amber-300 bg-amber-500/10'
               : dedicationTier === 'shift' ? 'border-cyan-500/40 text-cyan-800 dark:text-cyan-300 bg-cyan-500/10'
                 : dedicationTier === 'group' ? 'border-border text-muted-foreground bg-muted'
                   : 'border-emerald-500/40 text-emerald-800 dark:text-emerald-300 bg-emerald-500/10'
             ]"
      >
        {{ dedicationTier === 'self' ? 'Self-Dedication Only' : dedicationTier === 'shift' ? 'Shift Leader Authority' : dedicationTier === 'group' ? 'Group Leader Authority' : 'Manager / Full Governance' }}
      </Badge>
    </div>
  </div>
</template>
