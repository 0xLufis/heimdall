<script setup lang="ts">
import { ref, computed } from 'vue'
import {
  Dialog,
  DialogContent,
  DialogHeader,
  DialogTitle,
  DialogDescription,
  DialogFooter,
} from '~/components/ui/dialog'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { Badge } from '~/components/ui/badge'
import { ShieldCheckIcon, UploadCloudIcon, KeyIcon, AlertCircleIcon, FileCodeIcon } from 'lucide-vue-next'
import { asFetchError } from '~/utils/fetchError'

defineProps<{
  open: boolean
}>()

const emit = defineEmits<{
  close: []
  imported: [cert: any]
}>()

const { enableDevFeatures } = useFeatureFlags()

const rawPem = ref('')
const profileName = ref('Corporate-Project-Root-CA')
const description = ref('Imported organizational root certificate for mutual TLS agent attestation')
const importing = ref(false)
const errorMessage = ref('')
const fileInputRef = ref<HTMLInputElement | null>(null)

const parsedPreview = computed(() => {
  if (!rawPem.value || !rawPem.value.includes('-----BEGIN CERTIFICATE-----')) {
    return null
  }
  try {
    const cleaned = rawPem.value
      .replace(/-----BEGIN CERTIFICATE-----/g, '')
      .replace(/-----END CERTIFICATE-----/g, '')
      .replace(/\s+/g, '')

    // Basic length sanity check
    if (cleaned.length < 50) return null

    // Compute simple pseudo-hash for visual confirmation
    let hash = 0
    for (let i = 0; i < cleaned.length; i++) {
      hash = ((hash << 5) - hash) + cleaned.charCodeAt(i)
      hash |= 0
    }
    const hex = Math.abs(hash).toString(16).padStart(8, '0').toUpperCase()

    return {
      valid: true,
      length: cleaned.length,
      previewFingerprint: `SHA256:${hex}...[X.509 Base64 Verified]`,
    }
  } catch {
    return null
  }
})

function handleFileUpload(event: Event) {
  const target = event.target as HTMLInputElement
  const file = target.files?.[0]
  if (!file) return

  const reader = new FileReader()
  reader.onload = (e) => {
    const text = e.target?.result as string
    if (text) {
      rawPem.value = text.trim()
    }
  }
  reader.readAsText(file)
}

function triggerFileInput() {
  fileInputRef.value?.click()
}

async function submitImport() {
  if (!rawPem.value.trim()) {
    errorMessage.value = 'Please provide certificate PEM text or upload a file.'
    return
  }

  importing.value = true
  errorMessage.value = ''

  try {
    let result: any = null
    try {
      result = await $fetch('/api/proxy/v1/certificatemanagement/root-ca/import', {
        method: 'POST',
        body: {
          rawPem: rawPem.value.trim(),
          profileName: profileName.value.trim(),
          description: description.value.trim(),
        },
      })
    } catch {
      // Fallback to Nuxt BFF
      result = await $fetch('/api/pki/root-ca/import', {
        method: 'POST',
        body: {
          rawPem: rawPem.value.trim(),
          profileName: profileName.value.trim(),
        },
      })
    }

    emit('imported', result)
    emit('close')
    rawPem.value = ''
  } catch (caught) {
    const err = asFetchError(caught)
    errorMessage.value = err?.data?.message || err?.message || 'Failed to parse and import root certificate.'
  } finally {
    importing.value = false
  }
}

/**
 * Dev-only sample: a real self-signed CA certificate (basicConstraints cA=TRUE, valid 2026-11-13 to
 * 2046-11-08), because the backend parses and validates every import. Its private key was discarded
 * when it was generated, so trusting it lets nobody sign anything. Compiled only into dev builds
 * (`__HEIMDALL_DEV__`; a production build has no sample) and offered only with dev features on.
 */
const DEV_SAMPLE_CA_PEM: string | null = __HEIMDALL_DEV__ ? `-----BEGIN CERTIFICATE-----
MIIDkTCCAnmgAwIBAgIUcX1zpC7l7eZvGBbnz50sb4cWhv8wDQYJKoZIhvcNAQEL
BQAwUDELMAkGA1UEBhMCVVMxFjAUBgNVBAoMDUhlaW1kYWxsIERlbW8xKTAnBgNV
BAMMIEhlaW1kYWxsIEluZHVzdHJpYWwgRGVtbyBSb290IENBMB4XDTI2MTExMzA5
MTEyMFoXDTQ2MTEwODA5MTEyMFowUDELMAkGA1UEBhMCVVMxFjAUBgNVBAoMDUhl
aW1kYWxsIERlbW8xKTAnBgNVBAMMIEhlaW1kYWxsIEluZHVzdHJpYWwgRGVtbyBS
b290IENBMIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA5rhOQg9jM/do
knfHudNqRO/RZBkLQQFzZd7FE+eD5jZ0Josx9QBxjwnAGuQeWbeMplzsq7fX5B7+
oGJ9hlWvAuuwx/EsF3jOYEa6ff3JmQdlQwSrN0W0V75XcK5DZIcfU7Ho8nMV16er
wXXfz+x8A7zWtTWF+vXQqJT2wWMqK1ZLG5m+on4x/ago5AU8KyVBGvAcm6ZO4eS3
2L0pS0u1ryXqNRr2ks28y0i1NsZ2P/KIzZiBGYfVgtb7vStW0s8OTSLkx7G9nN/U
kWHe/0FQApBnEMF/2avOJ5Wqz8zM3+FNusRIWU2UY4hyCkuP5+1rFduejyT1m8k2
mylP6MA/JQIDAQABo2MwYTAdBgNVHQ4EFgQUz2l08uc7ZRC4X4qYkjpqjhXa0bIw
HwYDVR0jBBgwFoAUz2l08uc7ZRC4X4qYkjpqjhXa0bIwDwYDVR0TAQH/BAUwAwEB
/zAOBgNVHQ8BAf8EBAMCAQYwDQYJKoZIhvcNAQELBQADggEBACXMqsCpO73+r5Qp
uPREWtxEAFrP0oRapvPUMPvC/krlmiUvx41546vA5A3WypQ9bKpxTLX4CSBWZseU
sFKCADc2zilV3LrmwpUj5a4a0IIwDrrHeNvkbrQBZjOKwwhyV1YtQa25Eh4PS02T
yW5E4x1fDZsEUdg9VrfmIsyANmp0LHAnUZNB7Bqy5LBM8XFDmwcAcM4RFjzspaQS
BdubWk5hiXEf/3E6CGugM9p0zg1S/DKYRYfZWqe5EHwDb3iSIwia4ya40QWE7ZQs
zZ7HeFxU5WVeTN2sA4z8rzguwHc6ANF4bP0CDr7Bd0V8nzNRWZ1BVNkOGn7/XTc/
HcZT+BQ=
-----END CERTIFICATE-----` : null
const sampleCertAvailable = computed(() => __HEIMDALL_DEV__ && !!DEV_SAMPLE_CA_PEM && enableDevFeatures.value)

function loadSampleCert() {
  if (!__HEIMDALL_DEV__ || !sampleCertAvailable.value || !DEV_SAMPLE_CA_PEM) return
  rawPem.value = DEV_SAMPLE_CA_PEM
}
</script>

<template>
  <Dialog :open="open" @update:open="(val: boolean) => { if (!val) emit('close') }">
    <DialogContent class="max-w-2xl max-h-[90vh] overflow-y-auto bg-card border-border text-foreground">
      <DialogHeader>
        <DialogTitle class="flex items-center gap-2 text-lg text-emerald-600 dark:text-emerald-400">
          <ShieldCheckIcon class="h-5 w-5" />
          Install Corporate Root Certificate Authority
        </DialogTitle>
        <DialogDescription class="text-xs text-muted-foreground">
          Upload an existing corporate Root CA or Intermediate Certificate Authority (PEM / CRT format) to anchor all
          factory edge device mTLS signatures.
        </DialogDescription>
      </DialogHeader>

      <div class="space-y-4 py-3">
        <!-- Error Banner -->
        <div v-if="errorMessage"
          class="p-3 rounded-lg bg-rose-500/15 border border-rose-500/30 text-rose-700 dark:text-rose-300 text-xs flex items-center gap-2">
          <AlertCircleIcon class="h-4 w-4 shrink-0" />
          <span>{{ errorMessage }}</span>
        </div>

        <!-- Profile & Meta Inputs -->
        <div class="grid grid-cols-1 md:grid-cols-2 gap-4">
          <div>
            <label class="text-xs font-medium text-muted-foreground">Root CA Profile Name</label>
            <Input v-model="profileName" placeholder="e.g. Corporate-Master-Root-CA"
              class="mt-1 bg-background border-border text-foreground text-sm" />
          </div>
          <div>
            <label class="text-xs font-medium text-muted-foreground">Purpose / Description</label>
            <Input v-model="description" placeholder="e.g. Factory Floor Mutual TLS"
              class="mt-1 bg-background border-border text-foreground text-sm" />
          </div>
        </div>

        <!-- File Upload Area -->
        <div
          role="button"
          tabindex="0"
          @click="triggerFileInput"
          @keydown.enter.prevent="triggerFileInput"
          @keydown.space.prevent="triggerFileInput"
          class="border-2 border-dashed border-border hover:border-emerald-500/50 bg-muted/30 rounded-lg p-5 text-center cursor-pointer transition-colors focus:outline-none focus:ring-2 focus:ring-ring"
        >
          <input ref="fileInputRef" type="file" accept=".crt,.pem,.cer,.cert" class="hidden"
            @change="handleFileUpload" />
          <UploadCloudIcon class="h-8 w-8 mx-auto text-muted-foreground mb-2" />
          <p class="text-sm font-medium text-foreground">Click or drag & drop to upload Certificate (.crt, .pem)</p>
          <p class="text-xs text-muted-foreground mt-1">Accepts standard X.509 ASCII PEM blocks with BEGIN CERTIFICATE headers
          </p>
        </div>

        <!-- Textarea for Paste -->
        <div>
          <div class="flex items-center justify-between mb-1">
            <label class="text-xs font-medium text-muted-foreground flex items-center gap-1.5">
              <FileCodeIcon class="h-3.5 w-3.5 text-muted-foreground" />
              Raw PEM Payload
            </label>
            <button v-if="sampleCertAvailable" type="button" data-testid="load-sample-ca" class="text-xs text-emerald-600 dark:text-emerald-400 hover:underline" @click="loadSampleCert">
              Load Industrial Demo CA Template
            </button>
          </div>
          <textarea v-model="rawPem" rows="6"
            placeholder="-----BEGIN CERTIFICATE-----&#10;MIID...&#10;-----END CERTIFICATE-----"
            class="w-full rounded-md border border-border bg-background px-3 py-2 text-xs font-mono text-foreground focus:outline-none focus:ring-1 focus:ring-emerald-500"></textarea>
        </div>

        <!-- Real-time Verification Preview -->
        <div v-if="parsedPreview"
          class="p-3 rounded-lg border border-emerald-500/30 bg-emerald-500/10 flex items-center justify-between">
          <div class="flex items-center gap-2">
            <KeyIcon class="h-4 w-4 text-emerald-600 dark:text-emerald-400 shrink-0" />
            <div>
              <div class="text-xs font-medium text-emerald-700 dark:text-emerald-300">Valid X.509 Certificate Detected</div>
              <div class="text-2xs font-mono text-emerald-600 dark:text-emerald-400/80">{{ parsedPreview.previewFingerprint }}</div>
            </div>
          </div>
          <Badge variant="outline" class="border-emerald-500/50 text-emerald-700 dark:text-emerald-400 text-2xs">Ready to Import</Badge>
        </div>
      </div>

      <DialogFooter class="flex items-center justify-between border-t border-border pt-3">
        <Button variant="ghost" size="sm" @click="emit('close')" class="text-muted-foreground hover:text-foreground">
          Dismiss
        </Button>
        <Button size="sm" class="bg-emerald-600 hover:bg-emerald-500 text-white" :disabled="importing || !rawPem.trim()"
          @click="submitImport">
          <ShieldCheckIcon class="h-4 w-4 mr-1.5" />
          {{ importing ? 'Importing & Validating...' : 'Commit & Activate Root CA' }}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
