<script setup lang="ts">
/**
 * Registering an agent plugin, in three steps:
 *  1. Choose the package file and the signature envelope the signing script wrote for it.
 *  2. Inspect (`POST /api/v1/plugin/inspect`): nothing is stored. Shows the manifest, its problems,
 *     the effective capabilities and the declared OS confinement (level, network, paths, implies).
 *  3. Register and countersign (`POST /api/v1/plugin/signed`): the server verifies the user's
 *     signature and adds its own. The response repeats the confinement.
 *
 * A package with manifest problems cannot be registered. Emits `registered` with the response.
 */
import { apiV1 } from '~/utils/apiV1'
import { computed, ref, watch } from 'vue'
import { Dialog, DialogDescription, DialogFooter, DialogHeader, DialogScrollContent, DialogTitle } from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import PropertyList, { type PropertyItem } from '~/components/common/PropertyList.vue'
import PluginConfinementSummary from '~/components/plugins/PluginConfinementSummary.vue'
import { fetchErrorMessage } from '~/utils/fetchError'
import { fileToBase64, parseSignatureEnvelope, type PluginInspection, type PluginRegistration, type PluginSignatureEnvelope } from '~/utils/agentPlugins'

const props = defineProps<{ open: boolean }>()
const emit = defineEmits<{ 'update:open': [value: boolean]; registered: [result: PluginRegistration] }>()

type Step = 'choose' | 'review' | 'done'
const step = ref<Step>('choose')
const packageFile = ref<File | null>(null)
const packageBase64 = ref('')
const signatureName = ref('')
const signature = ref<PluginSignatureEnvelope | null>(null)
const signatureError = ref('')
const inspection = ref<PluginInspection | null>(null)
const result = ref<PluginRegistration | null>(null)
const busy = ref(false)
const error = ref('')
const acknowledged = ref(false)

watch(() => props.open, (isOpen) => {
  if (!isOpen) return
  step.value = 'choose'
  packageFile.value = null
  packageBase64.value = ''
  signatureName.value = ''
  signature.value = null
  signatureError.value = ''
  inspection.value = null
  result.value = null
  error.value = ''
  acknowledged.value = false
})

function onPackage(event: Event) {
  packageFile.value = (event.target as HTMLInputElement).files?.[0] ?? null
  inspection.value = null
  error.value = ''
}
async function onSignature(event: Event) {
  const file = (event.target as HTMLInputElement).files?.[0]
  signature.value = null
  signatureError.value = ''
  signatureName.value = file?.name ?? ''
  if (!file) return
  try {
    signature.value = parseSignatureEnvelope(await file.text())
  } catch (caught) {
    signatureError.value = (caught as Error).message
  }
}

async function inspect() {
  if (!packageFile.value) return
  busy.value = true
  error.value = ''
  try {
    packageBase64.value = await fileToBase64(packageFile.value)
    inspection.value = await apiV1<PluginInspection>('Plugin/inspect', { method: 'POST', body: { packageBase64: packageBase64.value } })
    acknowledged.value = false
    step.value = 'review'
  } catch (caught) {
    error.value = fetchErrorMessage(caught, 'The package could not be inspected.')
  } finally {
    busy.value = false
  }
}

const problems = computed(() => inspection.value?.problems ?? [])
const unconfined = computed(() => inspection.value?.confinement.level === 'none')
const canRegister = computed(() => !!inspection.value && !!signature.value && problems.value.length === 0 && (!unconfined.value || acknowledged.value) && !busy.value)
const registerBlocked = computed(() => {
  if (problems.value.length) return 'The manifest has problems: fix the package and sign it again.'
  if (!signature.value) return 'Choose the signature envelope for this package.'
  if (unconfined.value && !acknowledged.value) return 'Confirm that the plugin may run unconfined.'
  return ''
})

async function register() {
  if (!canRegister.value) return
  busy.value = true
  error.value = ''
  try {
    result.value = await apiV1<PluginRegistration>('Plugin/signed', { method: 'POST', body: { packageBase64: packageBase64.value, signature: signature.value } })
    step.value = 'done'
    emit('registered', result.value)
  } catch (caught) {
    error.value = fetchErrorMessage(caught, 'The plugin could not be registered.')
  } finally {
    busy.value = false
  }
}

const manifestFacts = computed<PropertyItem[]>(() => {
  const m = inspection.value?.manifest
  if (!m) return []
  return [
    { key: 'id', label: 'Plugin id', value: m.pluginId, mono: true },
    { key: 'name', label: 'Name', value: m.name },
    { key: 'version', label: 'Version', value: m.version },
    { key: 'kind', label: 'Kind', value: m.kind || 'Command' },
    { key: 'runtime', label: 'Runtime', value: [m.runtimeType, m.targetOs && m.targetOs !== 'Any' ? `${m.targetOs} only` : 'any OS'].filter(Boolean).join(' · ') },
    { key: 'entry', label: 'Entrypoint', value: m.entrypoint, mono: true },
    { key: 'agent', label: 'Agent versions', value: m.minAgentVersion || m.maxAgentVersion ? `${m.minAgentVersion || 'any'} – ${m.maxAgentVersion || 'any'}` : '' },
    { key: 'description', label: 'Description', value: m.description }
  ]
})
const STEPS: Array<{ key: Step; label: string }> = [
  { key: 'choose', label: '1 Choose files' },
  { key: 'review', label: '2 Inspect' },
  { key: 'done', label: '3 Registered' }
]
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogScrollContent class="sm:max-w-2xl">
      <div class="contents" data-testid="plugin-register-dialog" :data-step="step">
        <DialogHeader>
          <DialogTitle>Register a plugin</DialogTitle>
          <DialogDescription>
            Look at what the package declares before the server countersigns it. Agents install only packages that carry your signature and the server's.
          </DialogDescription>
        </DialogHeader>

        <ol class="flex flex-wrap gap-x-4 gap-y-1 text-xs" aria-label="Steps">
          <li v-for="s in STEPS" :key="s.key" :class="s.key === step ? 'text-foreground font-medium' : 'text-muted-foreground'" :aria-current="s.key === step ? 'step' : undefined">{{ s.label }}</li>
        </ol>

        <!-- 1 Choose -->
        <div v-if="step === 'choose'" class="space-y-4">
          <div class="space-y-1.5">
            <label for="plugin-package" class="text-xs font-medium text-foreground">Package file</label>
            <input id="plugin-package" type="file" accept=".json,application/json" class="block w-full text-[13px] text-foreground file:mr-3 file:rounded-md file:border file:border-input file:bg-background file:px-3 file:py-1.5 file:text-xs file:text-foreground" data-testid="plugin-package-input" @change="onPackage">
            <p class="text-xs text-muted-foreground">The package JSON (manifest and files) exactly as it was signed.</p>
          </div>
          <div class="space-y-1.5">
            <label for="plugin-signature" class="text-xs font-medium text-foreground">Your signature envelope</label>
            <input id="plugin-signature" type="file" accept=".json,application/json" class="block w-full text-[13px] text-foreground file:mr-3 file:rounded-md file:border file:border-input file:bg-background file:px-3 file:py-1.5 file:text-xs file:text-foreground" data-testid="plugin-signature-input" @change="onSignature">
            <p v-if="signatureError" class="text-xs text-rose-700 dark:text-rose-300" data-testid="plugin-signature-error">{{ signatureError }}</p>
            <p v-else class="text-xs text-muted-foreground">Written by scripts/sign-plugin.sh or Sign-HeimdallPlugin.ps1 with your user certificate. Needed to register; inspecting works without it.</p>
          </div>
        </div>

        <!-- 2 Review -->
        <div v-else-if="step === 'review' && inspection" class="space-y-5" data-testid="plugin-inspection">
          <p class="text-xs text-muted-foreground">Nothing is stored yet. {{ packageFile?.name }}<template v-if="signatureName"> · signature {{ signatureName }}</template></p>

          <div v-if="problems.length" class="rounded-md border border-rose-600/40 bg-rose-500/10 px-3 py-2 text-[13px] text-rose-800 dark:text-rose-200" role="alert" data-testid="plugin-problems">
            <p class="font-medium">The manifest would be refused</p>
            <ul class="mt-1 list-disc pl-5 space-y-0.5">
              <li v-for="(p, i) in problems" :key="i" class="[overflow-wrap:anywhere]">{{ p }}</li>
            </ul>
          </div>

          <PluginConfinementSummary :confinement="inspection.confinement" />

          <div>
            <p class="text-[13px] font-medium text-foreground mb-1">Capabilities</p>
            <p v-if="!inspection.capabilities.length" class="text-xs text-muted-foreground">None.</p>
            <ul v-else class="flex flex-wrap gap-1.5" data-testid="plugin-capabilities">
              <li v-for="c in inspection.capabilities" :key="c" class="rounded-md border border-border bg-muted/40 px-2 py-0.5 font-mono text-xs text-foreground [overflow-wrap:anywhere]">{{ c }}</li>
            </ul>
          </div>

          <div>
            <p class="text-[13px] font-medium text-foreground mb-1">Manifest</p>
            <PropertyList :items="manifestFacts" hide-empty dense />
          </div>

          <div>
            <p class="text-[13px] font-medium text-foreground mb-1">Files ({{ inspection.files.length }})</p>
            <ul class="max-h-32 overflow-auto rounded-md border border-border px-3 py-2 font-mono text-xs text-muted-foreground" data-testid="plugin-files">
              <li v-for="f in inspection.files" :key="f" class="[overflow-wrap:anywhere]">{{ f }}</li>
              <li v-if="!inspection.files.length">No files.</li>
            </ul>
          </div>

          <label v-if="unconfined && !problems.length" class="flex items-start gap-2 text-[13px] text-foreground cursor-pointer" data-testid="plugin-unconfined-ack">
            <input v-model="acknowledged" type="checkbox" class="mt-0.5 rounded border-border">
            <span>I have reviewed this plugin and it may run without OS confinement on agents that allow it.</span>
          </label>
        </div>

        <!-- 3 Done -->
        <div v-else-if="step === 'done' && result" class="space-y-4" data-testid="plugin-registered">
          <p class="rounded-md border border-emerald-600/30 bg-emerald-500/10 px-3 py-2 text-[13px] text-emerald-900 dark:text-emerald-200">
            {{ result.manifest.name || result.manifest.pluginId }} {{ result.manifest.version }} is registered and countersigned by the server{{ result.userSigner ? '; your signature was verified' : '' }}.
            Push it to an agent to install it.
          </p>
          <PluginConfinementSummary :confinement="result.confinement" />
        </div>

        <p v-if="error" class="rounded-md border border-rose-600/40 bg-rose-500/10 px-3 py-2 text-xs text-rose-800 dark:text-rose-300 [overflow-wrap:anywhere]" role="alert" data-testid="plugin-register-error">{{ error }}</p>

        <DialogFooter class="gap-2">
          <template v-if="step === 'choose'">
            <Button type="button" variant="outline" size="sm" @click="emit('update:open', false)">Cancel</Button>
            <Button type="button" size="sm" :disabled="!packageFile || busy" data-testid="plugin-inspect" @click="inspect">{{ busy ? 'Reading…' : 'Inspect package' }}</Button>
          </template>
          <template v-else-if="step === 'review'">
            <span v-if="registerBlocked" class="mr-auto self-center text-xs text-muted-foreground" data-testid="plugin-register-blocked">{{ registerBlocked }}</span>
            <Button type="button" variant="outline" size="sm" :disabled="busy" @click="step = 'choose'">Back</Button>
            <Button type="button" size="sm" :disabled="!canRegister" data-testid="plugin-register" @click="register">{{ busy ? 'Registering…' : 'Register and countersign' }}</Button>
          </template>
          <Button v-else type="button" size="sm" @click="emit('update:open', false)">Close</Button>
        </DialogFooter>
      </div>
    </DialogScrollContent>
  </Dialog>
</template>
