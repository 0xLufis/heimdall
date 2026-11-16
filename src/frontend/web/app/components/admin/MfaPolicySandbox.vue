<script setup lang="ts">
import { NativeSelect } from '~/components/ui/native-select'
import { ref, onMounted } from 'vue'
import { Button } from '@/components/ui/button'
import { Card, CardContent, CardHeader, CardTitle, CardDescription } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { Badge } from '@/components/ui/badge'
import { PlayIcon, SparklesIcon } from 'lucide-vue-next'

/** Live MFA policy evaluation sandbox (System Settings, MFA tab): evaluates a role / groups / last-MFA preset against the saved policy. */
// MFA Sandbox Simulator
const sandboxRole = ref('Engineer')
const sandboxGroups = ref('Maintenance Leads, Automation Engineers')
const sandboxPreset = ref<'now' | '2d' | '8d' | '35d' | 'none'>('2d')
const sandboxResult = ref<any>(null)
const sandboxEvaluating = ref(false)

async function runSandboxEvaluation() {
  sandboxEvaluating.value = true
  try {
    let lastMfaAt: string | undefined
    const now = Date.now()

    if (sandboxPreset.value === 'now') {
      lastMfaAt = new Date(now - 10 * 60 * 1000).toISOString() // 10 mins ago
    } else if (sandboxPreset.value === '2d') {
      lastMfaAt = new Date(now - 2 * 24 * 3600 * 1000).toISOString() // 2 days ago
    } else if (sandboxPreset.value === '8d') {
      lastMfaAt = new Date(now - 8 * 24 * 3600 * 1000).toISOString() // 8 days ago
    } else if (sandboxPreset.value === '35d') {
      lastMfaAt = new Date(now - 35 * 24 * 3600 * 1000).toISOString() // 35 days ago
    } else {
      lastMfaAt = undefined
    }

    const payload = {
      role: sandboxRole.value,
      groups: sandboxGroups.value.split(',').map(s => s.trim()).filter(Boolean),
      lastMfaAt,
    }

    let result: any = null
    try {
      result = await $fetch('/api/proxy/v1/systemsettings/mfa-policy/evaluate', {
        method: 'POST',
        body: payload,
      })
    } catch {
      result = await $fetch('/api/system/mfa-policy/evaluate', {
        method: 'POST',
        body: payload,
      })
    }

    sandboxResult.value = result
  } catch {
    sandboxResult.value = {
      mfaRequired: true,
      reason: 'Sandbox offline evaluation error',
      appliedThreshold: 'error',
    }
  } finally {
    sandboxEvaluating.value = false
  }
}

onMounted(() => {
  runSandboxEvaluation()
})
</script>

<template>
      <!-- Interactive Live Evaluation Sandbox -->
      <Card class="bg-card border-border">
        <CardHeader>
          <div class="flex items-center justify-between">
            <div>
              <CardTitle class="text-base text-foreground flex items-center gap-2">
                <SparklesIcon class="h-5 w-5 text-amber-600 dark:text-amber-400" />
                Live MFA Policy Evaluation Sandbox
              </CardTitle>
              <CardDescription class="text-xs text-muted-foreground">
                Simulate a user authentication session with arbitrary roles, security groups, and previous sign-in timestamps.
              </CardDescription>
            </div>
            <Button size="sm" variant="outline" class="border-border text-foreground hover:bg-muted/50" @click="runSandboxEvaluation" :disabled="sandboxEvaluating">
              <PlayIcon class="h-3.5 w-3.5 mr-1.5 text-amber-600 dark:text-amber-400" />
              Run Policy Simulation
            </Button>
          </div>
        </CardHeader>
        <CardContent class="space-y-4">
          <div class="grid grid-cols-1 md:grid-cols-3 gap-4">
            <div>
              <label class="text-xs font-medium text-muted-foreground">Simulated User Role</label>
              <NativeSelect
                v-model="sandboxRole"
                @change="runSandboxEvaluation"
                aria-label="Simulated User Role"
                size="md"
                block
                wrapper-class="mt-1"
              >
                <option value="SystemAdministrator">SystemAdministrator (Configured: Always)</option>
                <option value="Engineer">Engineer (Configured: Weekly / 7d)</option>
                <option value="Technician">Technician (Configured: Monthly / 30d)</option>
                <option value="Viewer">Viewer (Default policy)</option>
              </NativeSelect>
            </div>

            <div>
              <label class="text-xs font-medium text-muted-foreground">User Security Groups</label>
              <Input
                v-model="sandboxGroups"
                @blur="runSandboxEvaluation"
                placeholder="Comma separated groups..."
                class="mt-1 bg-background border-border text-foreground text-sm"
              />
            </div>

            <div>
              <label class="text-xs font-medium text-muted-foreground">Last MFA Timestamp</label>
              <div class="mt-1 flex flex-wrap gap-1.5">
                <button
                  v-for="p in [
                    { id: 'now', label: '10m ago' },
                    { id: '2d', label: '2 days ago' },
                    { id: '8d', label: '8 days ago' },
                    { id: '35d', label: '35 days ago' },
                    { id: 'none', label: 'Never' }
                  ]"
                  :key="p.id"
                  type="button"
                  @click="sandboxPreset = p.id as any; runSandboxEvaluation()"
                  class="text-xs px-2.5 py-1 rounded-md border transition-all"
                  :class="sandboxPreset === p.id ? 'border-amber-500 bg-amber-500/20 text-amber-700 dark:text-amber-300 font-semibold' : 'border-border bg-background text-muted-foreground hover:text-foreground hover:bg-muted/50'"
                >
                  {{ p.label }}
                </button>
              </div>
            </div>
          </div>

          <!-- Sandbox Live Output -->
          <div v-if="sandboxResult" class="p-4 rounded-xl border" :class="sandboxResult.mfaRequired ? 'border-rose-500/40 bg-rose-500/10' : 'border-emerald-500/40 bg-emerald-500/10'">
            <div class="flex flex-col md:flex-row md:items-center justify-between gap-3">
              <div class="flex items-center gap-3">
                <div class="h-9 w-9 rounded-lg flex items-center justify-center font-bold" :class="sandboxResult.mfaRequired ? 'bg-rose-500/20 text-rose-600 dark:text-rose-400' : 'bg-emerald-500/20 text-emerald-600 dark:text-emerald-400'">
                  <span v-if="sandboxResult.mfaRequired">!</span>
                  <CheckIcon v-else class="h-5 w-5" />
                </div>
                <div>
                  <div class="font-bold text-sm" :class="sandboxResult.mfaRequired ? 'text-rose-700 dark:text-rose-300' : 'text-emerald-700 dark:text-emerald-300'">
                    {{ sandboxResult.mfaRequired ? 'MFA CHALLENGE REQUIRED' : 'MFA SESSION VALID (ACTIVE)' }}
                  </div>
                  <div class="text-xs text-muted-foreground mt-0.5">{{ sandboxResult.reason }}</div>
                </div>
              </div>

              <div class="flex items-center gap-2">
                <Badge variant="outline" class="text-xs font-mono" :class="sandboxResult.mfaRequired ? 'border-rose-500/40 text-rose-700 dark:text-rose-300' : 'border-emerald-500/40 text-emerald-700 dark:text-emerald-300'">
                  Threshold: {{ sandboxResult.appliedThreshold }}
                </Badge>
                <Badge v-if="sandboxResult.matchedRuleTarget" class="bg-muted text-foreground text-xs">
                  Target: {{ sandboxResult.matchedRuleTarget }}
                </Badge>
              </div>
            </div>
          </div>
        </CardContent>
      </Card>
</template>
