<script setup lang="ts">
import { ref } from 'vue'
import { Button } from '@/components/ui/button'
import { Card, CardContent, CardHeader, CardTitle, CardDescription } from '@/components/ui/card'
import { Badge } from '@/components/ui/badge'
import { LayersIcon, PlayIcon } from 'lucide-vue-next'
import type { SecurityGroupMapping } from '~/types/securityGroups'

/**
 * Simulation sandbox of the security groups page: evaluates directory group claims against the
 * mappings (BFF `/api/security-groups/evaluate`, locally against `mappings` when that fails).
 */
const props = defineProps<{
  mappings: SecurityGroupMapping[]
}>()

// Interactive Evaluation Sandbox
const testInputGroups = ref('9a2f1c8e-3d4b-4f5a-8b1c-7e6d5a4f3b2c\nCN=OT-Controls-Engineers,OU=Groups,DC=factory,DC=corp')
const testResult = ref<any>(null)
const evaluating = ref(false)

const simulatedUserPresets = [
  {
    name: 'Sally Vance (Lead Controls)',
    groups: 'CN=OT-Controls-Engineers,OU=Groups,DC=factory,DC=corp'
  },
  {
    name: 'George Orwell (Senior Tech)',
    groups: 'CN=OT-Maintenance-Technicians,OU=Groups,DC=factory,DC=corp'
  },
  {
    name: 'Alex Novak (Vision Lead)',
    groups: 'b3f81e22-9c1a-4d72-b883-4a11f2c90e55'
  },
  {
    name: 'Elena Rostova (Shift Supervisor)',
    groups: 'CN=Facility-Shift-Leaders,OU=Groups,DC=factory,DC=corp'
  },
  {
    name: 'Root Admin (OT Systems Admin)',
    groups: '9a2f1c8e-3d4b-4f5a-8b1c-7e6d5a4f3b2c'
  },
  {
    name: 'Multi-Role Specialist (Controls + Shift)',
    groups: 'CN=OT-Controls-Engineers,OU=Groups,DC=factory,DC=corp\nCN=Facility-Shift-Leaders,OU=Groups,DC=factory,DC=corp'
  }
]


function applyPreset(presetName: string) {
  const p = simulatedUserPresets.find(x => x.name === presetName)
  if (p) {
    testInputGroups.value = p.groups
    runEvaluationTest()
  }
}

async function runEvaluationTest() {
  evaluating.value = true
  testResult.value = null
  const groupList = testInputGroups.value
    .split('\n')
    .map(g => g.trim())
    .filter(g => g.length > 0)

  try {
    const res = await $fetch<any>('/api/security-groups/evaluate', {
      method: 'POST',
      body: { groupIdentifiers: groupList }
    })
    testResult.value = {
      inputCount: groupList.length,
      matchedCount: res.matchedGroups?.length || 0,
      matchedMappings: res.matchedGroups || [],
      resolvedRoles: Array.from(new Set((res.matchedGroups || []).map((m: any) => m.mappedRole))),
      targetOrganizations: res.targetOrganizations || [],
      suggestedActiveOrganization: res.suggestedActiveOrganization || null,
      resolvedOrganizationId: res.targetOrganizations?.[0]?.name || null
    }
  } catch (err) {
    // Fallback evaluation
    const matched = props.mappings.filter(m => m.isEnabled && groupList.some(g => g.toLowerCase() === m.groupIdentifier.toLowerCase()))
    testResult.value = {
      inputCount: groupList.length,
      matchedCount: matched.length,
      matchedMappings: matched,
      resolvedRoles: Array.from(new Set(matched.map(m => m.mappedRole))),
      targetOrganizations: matched.filter(m => m.organizationId).map(m => ({
        name: m.organizationId!,
        slug: m.organizationId!.toLowerCase().trim().replace(/[^\w\s-]/g, '').replace(/[\s_-]+/g, '-').replace(/^-+|-+$/g, ''),
        role: m.mappedRole.includes('admin') ? 'admin' : 'member'
      })),
      suggestedActiveOrganization: matched.find(m => m.organizationId)?.organizationId || null,
      resolvedOrganizationId: matched.find(m => m.organizationId)?.organizationId || null
    }
  } finally {
    evaluating.value = false
  }
}

// The page's Entra ID banner runs a preset from outside.
defineExpose({ applyPreset })
</script>

<template>
    <Card class="border-border/80">
      <CardHeader>
        <CardTitle class="text-base flex items-center gap-2">
          <LayersIcon class="h-5 w-5 text-primary" />
          Interactive Claims Evaluation Sandbox
        </CardTitle>
        <CardDescription>
          Simulate incoming JWT directory claims (such as Entra ID groups or AD SIDs) to verify resolved roles and tenant assignments in real-time.
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <!-- Preset Selector -->
        <div class="flex flex-wrap items-center gap-2 p-3 bg-muted/40 rounded-lg border border-border/60">
          <span class="text-xs font-semibold text-muted-foreground uppercase mr-2">Quick Test Presets:</span>
          <Button 
            v-for="p in simulatedUserPresets" 
            :key="p.name"
            variant="outline" 
            size="sm"
            class="h-7 text-xs"
            @click="applyPreset(p.name)"
          >
            {{ p.name }}
          </Button>
        </div>

        <div class="grid grid-cols-1 md:grid-cols-2 gap-6">
          <div>
            <label class="text-xs font-semibold text-muted-foreground uppercase">Simulated Directory Group IDs (One per line)</label>
            <textarea 
              v-model="testInputGroups" 
              rows="5" 
              class="mt-1.5 w-full rounded-md border border-input bg-background p-2.5 font-mono text-xs focus:outline-none focus:ring-1 focus:ring-primary"
              placeholder="Paste Group Object IDs or Distinguished Names..."
            />
            <div class="flex gap-2 mt-2">
              <Button size="sm" @click="runEvaluationTest" :disabled="evaluating">
                <PlayIcon class="h-3.5 w-3.5 mr-2" />
                Evaluate Claims & Org Provisioning
              </Button>
            </div>
          </div>

          <div class="bg-muted/30 rounded-lg p-4 border border-border">
            <div class="text-xs font-semibold text-muted-foreground uppercase mb-2">Evaluation Outcome</div>
            <div v-if="testResult" class="space-y-3 font-mono text-xs">
              <div class="flex justify-between items-center py-1 border-b border-border/50">
                <span class="text-muted-foreground">Input Groups:</span>
                <span class="font-bold">{{ testResult.inputCount }}</span>
              </div>
              <div class="flex justify-between items-center py-1 border-b border-border/50">
                <span class="text-muted-foreground">Matched Rules:</span>
                <span class="font-bold text-primary">{{ testResult.matchedCount }}</span>
              </div>
              <!-- Which rules matched (not only how many): the point of a pre-flight check. -->
              <ul v-if="testResult.matchedMappings?.length" class="space-y-1" data-testid="sandbox-matched-rules">
                <li
                  v-for="m in testResult.matchedMappings"
                  :key="m.groupIdentifier"
                  class="flex items-center justify-between gap-2 p-1.5 rounded bg-background/60 border border-border/40"
                >
                  <div class="min-w-0">
                    <div class="font-semibold text-foreground text-xs truncate">{{ m.displayName || m.groupIdentifier }}</div>
                    <div class="text-[10px] text-muted-foreground truncate" :title="m.groupIdentifier">{{ m.groupIdentifier }}</div>
                  </div>
                  <Badge variant="outline" class="text-[10px] font-mono shrink-0">{{ m.mappedRole }}</Badge>
                </li>
              </ul>
              <div>
                <span class="text-muted-foreground block mb-1">Resolved Effective Roles:</span>
                <div class="flex flex-wrap gap-1.5 mt-1">
                  <Badge v-for="r in testResult.resolvedRoles" :key="r" variant="default" class="font-mono text-xs capitalize">
                    {{ r }}
                  </Badge>
                  <span v-if="testResult.resolvedRoles?.length === 0" class="text-muted-foreground italic">No roles resolved (Fallback to default user)</span>
                </div>
              </div>

              <!-- Auto-Provisioned Organizations -->
              <div class="pt-1 border-t border-border/50">
                <span class="text-muted-foreground block mb-1.5">Auto-Provisioned Organizations:</span>
                <div v-if="testResult.targetOrganizations?.length > 0" class="space-y-1.5">
                  <div 
                    v-for="org in testResult.targetOrganizations" 
                    :key="org.name"
                    class="flex items-center justify-between p-2 rounded bg-background/60 border border-border/40"
                  >
                    <div>
                      <div class="font-semibold text-foreground text-xs">{{ org.name }}</div>
                      <div class="text-[10px] text-muted-foreground font-sans">Slug: {{ org.slug }}</div>
                    </div>
                    <Badge variant="outline" class="text-[10px] uppercase font-bold text-primary border-primary/40">
                      {{ org.role }}
                    </Badge>
                  </div>
                </div>
                <div v-else class="text-muted-foreground italic text-xs">
                  {{ testResult.resolvedOrganizationId || 'Global / Unrestricted Tenant' }}
                </div>
              </div>

              <div v-if="testResult.suggestedActiveOrganization" class="pt-1 text-[11px] text-emerald-500">
                Active Organization: <span class="font-bold">{{ testResult.suggestedActiveOrganization }}</span>
              </div>
            </div>
            <div v-else class="text-xs text-muted-foreground text-center py-8">
              Click a Quick Test Preset or "Evaluate Claims & Org Provisioning" to simulate group resolution.
            </div>
          </div>
        </div>
      </CardContent>
    </Card>
</template>
