<script setup lang="ts">
import { countLabel } from '~/utils/plural'
import { apiV1 } from '~/utils/apiV1'
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import type { IndustrialController } from '~/types/domain'
import { Dialog, DialogContent, DialogHeader, DialogTitle, DialogDescription } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import RbacButton from '~/components/common/RbacButton.vue'
import { Input } from '~/components/ui/input'
import { Terminal, ShieldCheck, Loader2, X } from 'lucide-vue-next'
import { describeAgentCommandError, describeAgentConfigError } from '~/utils/agentCommandErrors'
import { trustBundleConfigPatch, trustBundleProblem } from '~/utils/agentTrustBundle'
import { countPemCertificates } from '~/utils/pki'
import { COMMAND_DIALOG_SETTINGS, agentNumberSettingProblem } from '~/utils/agentConfigUpdatePolicy'
import { ORGANIZATIONLESS_CONTROL_HINT, mayControlClientPc } from '~/utils/organizationlessControl'
import { useRbacPermission } from '~/composables/useRbacPermission'

const props = defineProps<{
  controller: IndustrialController | null
  open: boolean
}>()

const emit = defineEmits<{
  (e: 'update:open', val: boolean): void
  (e: 'submitted'): void
}>()

const { checkCapability } = useRbacPermission()
// A client PC without an organisation takes commands from system administrators only (the backend answers 403).
const organizationlessBlocked = computed(() => !mayControlClientPc(props.controller?.organizationId, checkCapability('canAdministerSystem')))

const commandType = ref<'UPDATE_CONFIG' | 'FILE_CHECK'>('UPDATE_CONFIG')
// UPDATE_CONFIG sends only the settings ticked here (none by default); the agent merges them onto its
// configuration and keeps everything else. Only real agent settings are offered (AgentConfigUpdatePolicy).
const settingChosen = ref<Record<string, boolean>>(Object.fromEntries(COMMAND_DIALOG_SETTINGS.map(s => [s.key, false])))
const settingValues = ref<Record<string, number | string>>(Object.fromEntries(COMMAND_DIALOG_SETTINGS.map(s => [s.key, ''])))
const settingProblems = computed<Record<string, string | null>>(() => Object.fromEntries(COMMAND_DIALOG_SETTINGS.map(s =>
  [s.key, settingChosen.value[s.key] ? agentNumberSettingProblem(s, settingValues.value[s.key]) : null])))
const setTrustBundle = ref(false)
const trustBundlePem = ref('')
const loadingBundle = ref(false)
const trustBundleError = computed(() => (setTrustBundle.value ? trustBundleProblem(trustBundlePem.value) : null))
const configPatch = computed<Record<string, unknown>>(() => ({
  ...Object.fromEntries(COMMAND_DIALOG_SETTINGS
    .filter(s => settingChosen.value[s.key] && !settingProblems.value[s.key])
    .map(s => [s.key, settingValues.value[s.key]])),
  ...(setTrustBundle.value && !trustBundleError.value ? trustBundleConfigPatch(trustBundlePem.value) : {})
}))
const hasSettingProblem = computed(() => Object.values(settingProblems.value).some(Boolean))
const nothingChosen = computed(() => !setTrustBundle.value && !COMMAND_DIALOG_SETTINGS.some(s => settingChosen.value[s.key]))
const canSubmit = computed(() => commandType.value === 'FILE_CHECK'
  || (!trustBundleError.value && !hasSettingProblem.value && Object.keys(configPatch.value).length > 0))
// UPDATE_CONFIG needs EndpointConfigManagement, FILE_CHECK RemoteExecution (backend AgentCommandController).
const requiredCapability = computed(() => commandType.value === 'UPDATE_CONFIG' ? 'canManageEndpoints' : 'canExecuteRemote')

/** Loads the Heimdall trust bundle (every trusted CA) into the editor. */
const loadTrustBundle = async () => {
  loadingBundle.value = true
  errorMessage.value = ''
  try {
    trustBundlePem.value = await apiV1<string>('certificatemanagement/trust-bundle', { responseType: 'text' })
    setTrustBundle.value = true
  } catch (err) {
    errorMessage.value = describeAgentCommandError(err, 'The trust bundle could not be loaded.')
  } finally {
    loadingBundle.value = false
  }
}
const filePath = ref('C:\\TwinCAT\\3.1\\Boot\\CurrentConfig.xml')
const isSubmitting = ref(false)
const successMessage = ref('')
const errorMessage = ref('')

// One instance serves every opening (the pages keep it mounted and pass another controller): each opening and
// each client PC starts without the last command's banner, and the auto-close of a queued command belongs to the
// opening that queued it - it must not close the dialog opened next.
let session = 0
let closeTimer: ReturnType<typeof setTimeout> | null = null
function cancelAutoClose() {
  if (closeTimer !== null) {
    clearTimeout(closeTimer)
    closeTimer = null
  }
}
watch(() => [props.open, props.controller?.id] as const, ([open, id], [wasOpen, previousId]) => {
  if (open === wasOpen && id === previousId) return
  session++
  cancelAutoClose()
  successMessage.value = ''
  errorMessage.value = ''
  isSubmitting.value = false
})
onBeforeUnmount(cancelAutoClose)

const handleQueueCommand = async () => {
  if (!props.controller || !canSubmit.value || organizationlessBlocked.value) return
  const mine = session
  isSubmitting.value = true
  successMessage.value = ''
  errorMessage.value = ''

  const config = configPatch.value
  try {
    // The backend signs every queued command; the client sends only the command itself.
    const base = `/api/v1/AgentCommand/${encodeURIComponent(props.controller.id)}`
    if (commandType.value === 'UPDATE_CONFIG') {
      await apiV1(`${base}/update-config`, {
        method: 'POST',
        body: { config }
      })
    } else {
      // file-check takes the path as a bare JSON string.
      await apiV1(`${base}/file-check`, {
        method: 'POST',
        body: JSON.stringify(filePath.value),
        headers: { 'Content-Type': 'application/json' }
      })
    }

    // Queued: the page refreshes its command list even when the dialog was closed or reopened meanwhile.
    emit('submitted')
    if (mine !== session) return
    successMessage.value = 'Command queued; the backend signs it for agent dispatch.'
    cancelAutoClose()
    closeTimer = setTimeout(() => {
      closeTimer = null
      if (mine === session) emit('update:open', false)
    }, 1500)
  } catch (err) {
    if (mine !== session) return
    const fallback = 'Failed to queue command. Please verify network connectivity and permissions.'
    // A 403 for UPDATE_CONFIG names the settings only system administrators may send (e.g. another trust bundle).
    errorMessage.value = commandType.value === 'UPDATE_CONFIG' ? describeAgentConfigError(err, config, fallback) : describeAgentCommandError(err, fallback)
  } finally {
    if (mine === session) isSubmitting.value = false
  }
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent v-if="controller" :show-close="false" class="max-w-lg bg-card border-border text-card-foreground p-0 overflow-hidden rounded-lg shadow-2xl">
      <DialogHeader class="bg-muted/40 p-8 border-b border-border flex flex-row items-center justify-between">
        <div class="flex items-center gap-3">
          <Terminal class="w-6 h-6 shrink-0 text-muted-foreground" />
          <div>
            <DialogTitle class="text-xl font-semibold text-foreground">Queue Edge Command</DialogTitle>
            <DialogDescription class="text-xs text-muted-foreground font-bold mt-0.5">
              Target Node: {{ controller.hostname || controller.name }}
            </DialogDescription>
          </div>
        </div>
        <button
          type="button"
          @click="emit('update:open', false)"
          class="p-2 rounded-lg text-muted-foreground hover:text-foreground hover:bg-muted/80 transition-colors cursor-pointer"
          title="Close modal"
        >
          <X class="w-5 h-5" />
        </button>
      </DialogHeader>

      <form @submit.prevent="handleQueueCommand" class="p-8 space-y-6">
        <div class="space-y-2">
          <label class="text-xs font-medium text-muted-foreground">Command Type</label>
          <div class="grid grid-cols-2 gap-2">
            <Button
              type="button"
              variant="outline"
              @click="commandType = 'UPDATE_CONFIG'"
              :class="commandType === 'UPDATE_CONFIG' ? 'bg-primary text-primary-foreground border-primary' : 'bg-card border-border text-muted-foreground hover:text-foreground'"
              class="rounded-lg h-11 text-xs font-bold"
            >
              Update Config
            </Button>
            <Button
              type="button"
              variant="outline"
              @click="commandType = 'FILE_CHECK'"
              :class="commandType === 'FILE_CHECK' ? 'bg-primary text-primary-foreground border-primary' : 'bg-card border-border text-muted-foreground hover:text-foreground'"
              class="rounded-lg h-11 text-xs font-bold"
            >
              File Check
            </Button>
          </div>
        </div>

        <div v-if="commandType === 'UPDATE_CONFIG'" class="space-y-4">
          <p class="text-2xs text-muted-foreground">
            Sends only the settings ticked here; the agent applies them and keeps the rest of its configuration.
          </p>
          <div v-for="setting in COMMAND_DIALOG_SETTINGS" :key="setting.key" class="space-y-1.5">
            <label class="flex items-center gap-2 text-xs font-medium text-muted-foreground">
              <input v-model="settingChosen[setting.key]" type="checkbox" class="accent-primary" :data-testid="`config-set-${setting.key}`" />
              {{ setting.label }}
            </label>
            <Input
              v-model.number="settingValues[setting.key]"
              type="number"
              step="1"
              :min="setting.min"
              :max="setting.max"
              :placeholder="`Agent default: ${setting.agentDefault}`"
              :disabled="!settingChosen[setting.key]"
              :aria-invalid="settingProblems[setting.key] ? 'true' : undefined"
              :data-testid="`config-value-${setting.key}`"
              class="h-10 bg-background border-border rounded-lg text-foreground font-mono font-bold"
            />
            <p v-if="settingProblems[setting.key]" class="text-2xs text-destructive" :data-testid="`config-problem-${setting.key}`">{{ settingProblems[setting.key] }}</p>
            <p v-else class="text-2xs text-muted-foreground">{{ setting.description }}</p>
          </div>
          <div class="space-y-2">
            <div class="flex items-center justify-between gap-2">
              <label class="flex items-center gap-2 text-xs font-medium text-muted-foreground">
                <input v-model="setTrustBundle" type="checkbox" class="accent-primary" data-testid="config-set-trust-bundle" />
                Trust Bundle (TrustedCaCertificatesPem)
              </label>
              <Button type="button" variant="outline" size="sm" class="text-2xs h-7" :disabled="loadingBundle" data-testid="config-load-trust-bundle" @click="loadTrustBundle">
                <Loader2 v-if="loadingBundle" class="w-3 h-3 mr-1 animate-spin" />
                Load Heimdall bundle
              </Button>
            </div>
            <textarea
              v-model="trustBundlePem"
              rows="5"
              :disabled="!setTrustBundle"
              placeholder="-----BEGIN CERTIFICATE-----"
              class="w-full rounded-lg border border-border bg-background px-3 py-2 text-2xs font-mono text-foreground disabled:opacity-50"
              data-testid="config-trust-bundle"
            />
            <p v-if="trustBundleError" class="text-2xs text-destructive">{{ trustBundleError }}</p>
            <p v-else-if="setTrustBundle" class="text-2xs text-muted-foreground">
              {{ countLabel(countPemCertificates(trustBundlePem), 'CA certificate') }}. Replaces the agent's trust bundle; plugins must chain to these CAs.
            </p>
          </div>
          <p v-if="nothingChosen" class="text-2xs text-muted-foreground" data-testid="config-nothing-chosen">
            Tick at least one setting to queue a configuration update.
          </p>
        </div>

        <div v-else class="space-y-2">
          <label class="text-xs font-medium text-muted-foreground">Target Path on IPC</label>
          <Input
            v-model="filePath"
            type="text"
            class="h-12 bg-background border-border rounded-lg text-foreground font-mono text-xs"
          />
        </div>

        <p class="text-2xs text-muted-foreground flex items-center gap-1.5">
          <ShieldCheck class="w-3 h-3 text-emerald-600 dark:text-emerald-400" />
          Signed by the Heimdall backend when queued (TISAX ISA 2.1); agents reject unsigned commands.
        </p>

        <div v-if="successMessage" class="p-3 rounded-lg bg-emerald-500/10 border border-emerald-500/30 text-emerald-600 dark:text-emerald-400 text-xs font-bold text-center">
          {{ successMessage }}
        </div>

        <div v-if="organizationlessBlocked" class="p-3 rounded-lg bg-amber-500/10 border border-amber-500/30 text-amber-900 dark:text-amber-200 text-xs text-center" data-testid="command-organizationless-note">
          {{ ORGANIZATIONLESS_CONTROL_HINT }}
        </div>

        <div v-if="errorMessage" class="p-3 rounded-lg bg-destructive/10 border border-destructive/30 text-destructive text-xs font-bold text-center">
          {{ errorMessage }}
        </div>

        <div class="flex justify-end gap-3 pt-4 border-t border-border">
          <Button type="button" variant="ghost" @click="emit('update:open', false)" class="text-muted-foreground hover:text-foreground text-xs font-bold">
            Cancel
          </Button>
          <RbacButton
            type="submit"
            :capability="requiredCapability"
            :disabled="isSubmitting || !canSubmit || organizationlessBlocked"
            class="bg-primary hover:bg-primary/90 text-primary-foreground rounded-lg text-xs font-bold px-6 h-11"
          >
            <Loader2 v-if="isSubmitting" class="w-4 h-4 mr-2 animate-spin" />
            <span>{{ isSubmitting ? 'Signing...' : 'Queue Command' }}</span>
          </RbacButton>
        </div>
      </form>
    </DialogContent>
  </Dialog>
</template>
