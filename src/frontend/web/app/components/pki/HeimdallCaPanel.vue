<script setup lang="ts">
import { formatDate } from '~/utils/dateFormat'
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import { Download, FileKey2, RefreshCcw, ShieldCheck, Upload } from 'lucide-vue-next'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '~/components/ui/card'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { Input } from '~/components/ui/input'
import RbacButton from '~/components/common/RbacButton.vue'
import { certificatePemProblem, daysUntil, expiryState, subjectProblem, trustSourceLabel, type IssuedCertificateRecord, type TrustedCa } from '~/utils/pki'
import { downloadText, safeFileName } from '~/utils/fileDownload'
import { fetchErrorMessage } from '~/utils/fetchError'

/**
 * The active Heimdall issuing CA: status, download, a new self-signed root, and the subordinate CA
 * flow (generate a CSR for an AD / enterprise CA, then import the signed certificate and its chain).
 * Replacing the CA is global trust: platform administrators only (SystemAdministration).
 */
const props = defineProps<{
  ca: IssuedCertificateRecord | null
  pending: TrustedCa | undefined
  createSelfSignedRoot: (subject: string) => Promise<void>
  createSubordinateCsr: (subject: string) => Promise<{ csrPem: string; subject: string }>
  completeSubordinate: (certificatePem: string, chainPem: string) => Promise<void>
  fetchTrustBundle: () => Promise<string>
}>()

const rootSubject = ref('')
const subordinateSubject = ref('')
const signedPem = ref('')
const chainPem = ref('')
const busy = ref<'' | 'root' | 'csr' | 'complete' | 'bundle'>('')
const confirmRoot = ref(false)

const csrPem = computed(() => props.pending?.csrPem ?? '')
const isSubordinate = computed(() => props.ca?.profileName === 'heimdall-subordinate')
const expiry = computed(() => expiryState(props.ca?.validTo))
const daysLeft = computed(() => daysUntil(props.ca?.validTo))
const rootSubjectError = computed(() => subjectProblem(rootSubject.value))
const subordinateSubjectError = computed(() => subjectProblem(subordinateSubject.value))
const signedError = computed(() => (signedPem.value ? certificatePemProblem(signedPem.value, 'The signed certificate') : null))

const expiryClass = computed(() => ({
  expired: 'bg-destructive/10 text-destructive border-destructive/30',
  expiring: 'bg-amber-500/10 text-amber-700 dark:text-amber-400 border-amber-500/30',
  ok: 'bg-emerald-500/10 text-emerald-700 dark:text-emerald-400 border-emerald-500/30',
  unknown: 'bg-muted text-muted-foreground border-border'
}[expiry.value]))

function fmt(date: string | null | undefined) {
  return date ? formatDate(date) : '-'
}

function downloadCa() {
  if (!props.ca?.rawPem) return
  downloadText(props.ca.rawPem, `${safeFileName(props.ca.commonName, 'heimdall-ca')}.crt`, 'application/x-x509-ca-cert')
}

async function downloadBundle() {
  busy.value = 'bundle'
  try {
    downloadText(await props.fetchTrustBundle(), 'heimdall-trust-bundle.pem', 'application/x-pem-file')
  } catch (e) {
    toast.error(fetchErrorMessage(e, 'The trust bundle could not be downloaded.'))
  } finally {
    busy.value = ''
  }
}

async function run(kind: typeof busy.value, action: () => Promise<unknown>, success: string, failure: string) {
  busy.value = kind
  try {
    await action()
    toast.success(success)
    return true
  } catch (e) {
    toast.error(fetchErrorMessage(e, failure))
    return false
  } finally {
    busy.value = ''
  }
}

async function handleRoot() {
  if (rootSubjectError.value) return
  const ok = await run('root', () => props.createSelfSignedRoot(rootSubject.value.trim()),
    'New self-signed Heimdall root CA created; the previous CA stays trusted as Superseded.', 'The root CA could not be created.')
  if (ok) { confirmRoot.value = false; rootSubject.value = '' }
}

async function handleCsr() {
  if (subordinateSubjectError.value) return
  await run('csr', () => props.createSubordinateCsr(subordinateSubject.value.trim()),
    'Certificate request created. Have it signed by your enterprise CA (SubCA template).', 'The certificate request could not be created.')
}

async function handleComplete() {
  if (!signedPem.value || signedError.value) return
  const ok = await run('complete', () => props.completeSubordinate(signedPem.value, chainPem.value),
    'Subordinate Heimdall CA activated.', 'The signed certificate was refused.')
  if (ok) { signedPem.value = ''; chainPem.value = '' }
}

function copyCsr() {
  navigator.clipboard?.writeText(csrPem.value).then(() => toast.success('CSR copied.'), () => toast.error('Copy failed.'))
}
</script>

<template>
  <Card class="bg-card border-border">
    <CardHeader class="flex flex-row items-start justify-between gap-4">
      <div>
        <CardTitle class="text-base flex items-center gap-2">
          <ShieldCheck class="w-4 h-4 text-emerald-600 dark:text-emerald-400" />
          Heimdall issuing CA
        </CardTitle>
        <CardDescription class="text-xs">
          Signs kiosk workstation, user and plugin countersigning certificates. Kept with its key in the trust store.
        </CardDescription>
      </div>
      <div class="flex gap-2 shrink-0">
        <Button variant="outline" size="sm" class="text-xs" :disabled="!ca?.rawPem" data-testid="pki-download-ca" @click="downloadCa">
          <Download class="w-3.5 h-3.5 mr-1.5" /> CA certificate
        </Button>
        <Button variant="outline" size="sm" class="text-xs" :disabled="busy === 'bundle'" data-testid="pki-download-bundle" @click="downloadBundle">
          <Download class="w-3.5 h-3.5 mr-1.5" /> Trust bundle
        </Button>
      </div>
    </CardHeader>
    <CardContent class="space-y-6">
      <dl v-if="ca" class="grid grid-cols-1 md:grid-cols-2 gap-x-6 gap-y-2 text-xs" data-testid="pki-ca-status">
        <div><dt class="text-muted-foreground">Subject</dt><dd class="font-mono break-all">{{ ca.commonName }}</dd></div>
        <div><dt class="text-muted-foreground">Issuer</dt><dd class="font-mono break-all">{{ ca.issuer || '-' }}</dd></div>
        <div><dt class="text-muted-foreground">Type</dt><dd>{{ trustSourceLabel(ca.profileName || '') }}</dd></div>
        <div><dt class="text-muted-foreground">Thumbprint (SHA-1)</dt><dd class="font-mono break-all">{{ ca.thumbprint }}</dd></div>
        <div>
          <dt class="text-muted-foreground">Validity</dt>
          <dd class="flex items-center gap-2">
            {{ fmt(ca.validFrom) }} - {{ fmt(ca.validTo) }}
            <Badge variant="outline" :class="expiryClass">
              {{ expiry === 'expired' ? 'Expired' : daysLeft !== null ? `${daysLeft} days left` : 'Unknown' }}
            </Badge>
          </dd>
        </div>
        <div><dt class="text-muted-foreground">Status</dt><dd>{{ ca.status }}</dd></div>
      </dl>
      <p v-else class="text-xs text-muted-foreground">The CA status is not available.</p>

      <div class="grid grid-cols-1 lg:grid-cols-2 gap-6">
        <!-- New self-signed root -->
        <section class="space-y-3 rounded-lg border border-border p-4">
          <h3 class="text-sm font-semibold flex items-center gap-2"><RefreshCcw class="w-4 h-4" /> New self-signed root</h3>
          <p class="text-xs text-muted-foreground">
            Replaces the active Heimdall CA. The current CA stays trusted (Superseded), so certificates it issued keep validating;
            agents need the new trust bundle to verify plugins countersigned by the new CA.
          </p>
          <Input v-model="rootSubject" placeholder="CN=Heimdall Root CA, O=Factory (optional)" class="text-xs font-mono" />
          <p v-if="rootSubjectError" class="text-xs text-destructive">{{ rootSubjectError }}</p>
          <div v-if="!confirmRoot">
            <RbacButton size="sm" variant="outline" capability="canAdministerSystem" class="text-xs" @click="confirmRoot = true">Create new root</RbacButton>
          </div>
          <div v-else class="flex items-center gap-2">
            <RbacButton size="sm" capability="canAdministerSystem" class="text-xs" :disabled="busy === 'root' || !!rootSubjectError" data-testid="pki-confirm-root" @click="handleRoot">
              Confirm: replace the active CA
            </RbacButton>
            <Button size="sm" variant="ghost" class="text-xs" @click="confirmRoot = false">Cancel</Button>
          </div>
        </section>

        <!-- Subordinate CA -->
        <section class="space-y-3 rounded-lg border border-border p-4">
          <h3 class="text-sm font-semibold flex items-center gap-2"><FileKey2 class="w-4 h-4" /> Subordinate to an enterprise CA</h3>
          <p class="text-xs text-muted-foreground">
            1. Generate a certificate request (the key stays on the Heimdall server). 2. Have it signed by your AD CS / enterprise CA
            (e.g. <code>certreq -submit -attrib "CertificateTemplate:SubCA"</code>). 3. Import the signed certificate with its chain.
            <span v-if="isSubordinate"> The active CA is already a subordinate CA.</span>
          </p>
          <div class="flex gap-2">
            <Input v-model="subordinateSubject" placeholder="CN=Heimdall Issuing CA, O=Factory (optional)" class="text-xs font-mono" />
            <RbacButton size="sm" capability="canAdministerSystem" class="text-xs shrink-0" :disabled="busy === 'csr' || !!subordinateSubjectError" data-testid="pki-generate-csr" @click="handleCsr">
              Generate CSR
            </RbacButton>
          </div>
          <p v-if="subordinateSubjectError" class="text-xs text-destructive">{{ subordinateSubjectError }}</p>

          <div v-if="pending" class="space-y-3" data-testid="pki-pending-csr">
            <div class="flex items-center justify-between">
              <span class="text-xs">Pending request: <span class="font-mono">{{ pending.subject }}</span></span>
              <div class="flex gap-2">
                <Button size="sm" variant="outline" class="text-xs" :disabled="!csrPem" @click="copyCsr">Copy</Button>
                <Button size="sm" variant="outline" class="text-xs" :disabled="!csrPem" @click="downloadText(csrPem, 'heimdall-subordinate-ca.csr', 'application/pkcs10')">
                  <Download class="w-3.5 h-3.5 mr-1" /> .csr
                </Button>
              </div>
            </div>
            <textarea :value="csrPem" readonly rows="4" class="w-full rounded-md border border-border bg-muted/40 px-3 py-2 text-2xs font-mono" />
            <label class="text-xs font-medium block">Signed certificate (PEM)</label>
            <textarea v-model="signedPem" rows="4" placeholder="-----BEGIN CERTIFICATE-----" class="w-full rounded-md border border-border bg-background px-3 py-2 text-2xs font-mono" />
            <p v-if="signedError" class="text-xs text-destructive">{{ signedError }}</p>
            <label class="text-xs font-medium block">Issuing CA chain up to the root (PEM, optional when already trusted)</label>
            <textarea v-model="chainPem" rows="3" placeholder="-----BEGIN CERTIFICATE-----" class="w-full rounded-md border border-border bg-background px-3 py-2 text-2xs font-mono" />
            <RbacButton size="sm" capability="canAdministerSystem" class="text-xs" :disabled="busy === 'complete' || !signedPem || !!signedError" data-testid="pki-complete-subordinate" @click="handleComplete">
              <Upload class="w-3.5 h-3.5 mr-1.5" /> Import signed certificate
            </RbacButton>
          </div>
        </section>
      </div>
    </CardContent>
  </Card>
</template>
