<script setup lang="ts">
import { formatDate } from '~/utils/dateFormat'
import { NativeSelect } from '~/components/ui/native-select'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { Download, KeyRound, Plus } from 'lucide-vue-next'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '~/components/ui/card'
import { Button } from '~/components/ui/button'
import { Badge } from '~/components/ui/badge'
import { Input } from '~/components/ui/input'
import RbacButton from '~/components/common/RbacButton.vue'
import { REVOCATION_REASONS, buildIssueRequest, crlDownloadPath, expiryState, revocationReasonLabel, userCertificateNameProblem, type IssuedCertificateRecord, type IssuedCertificateResult, type IssueKind } from '~/utils/pki'
import { apiV1 } from '~/utils/apiV1'
import { hasPlantWideAccess } from '~/utils/roles'
import { useAuthSession } from '~/composables/useAuthSession'
import { downloadBase64, downloadText, safeFileName } from '~/utils/fileDownload'
import { fetchErrorMessage } from '~/utils/fetchError'

/**
 * Certificates issued by the Heimdall CA: issue a user (UPN / e-mail SAN) or computer (hostname +
 * urn:heimdall:machine SAN) certificate, optionally from a CSR, and revoke one. A generated key is
 * shown once (PKCS#12 + password) and never stored by Heimdall.
 *
 * Outside the platform scope (no plant-wide access) a user certificate names members of the caller's organisation
 * only: the e-mail field suggests them (`Technician/candidates`, the caller's own members) and the form refuses any
 * other name before the request, as the backend does. No form offers a client PC binding for a user certificate.
 */
const props = defineProps<{
  certificates: IssuedCertificateRecord[]
  issue: (request: Record<string, unknown>) => Promise<IssuedCertificateResult>
  revoke: (id: string, reason?: string) => Promise<void>
}>()

const revokeReason = ref<string>('Unspecified')

const showIssue = ref(false)
const kind = ref<IssueKind>('computer')
const commonName = ref('')
const userPrincipalName = ref('')
const email = ref('')
const hostname = ref('')
const machineIdentifier = ref('')
const validityDays = ref<number | ''>(365)
const csrPem = ref('')
const issuing = ref(false)
const issued = ref<IssuedCertificateResult | null>(null)
const confirmRevokeId = ref('')
const filter = ref('')
const issueError = ref<string | null>(null)

const { userRole } = useAuthSession()
/** The backend's unscoped caller (TenantScopeMiddleware): names any user. Everyone else names own members. */
const platformScope = computed(() => hasPlantWideAccess(userRole.value))
/** E-mails of the caller's organisation's members; null until loaded or when the load failed (fail closed). */
const memberEmails = ref<string[] | null>(null)
const membersLoading = ref(false)

async function loadMembers() {
  if (platformScope.value || memberEmails.value || membersLoading.value) return
  membersLoading.value = true
  try {
    const list = await apiV1<Array<{ email?: string | null }>>('Technician/candidates')
    memberEmails.value = (list ?? []).map(c => (typeof c.email === 'string' ? c.email.trim() : '')).filter(Boolean)
  } catch {
    memberEmails.value = null
  } finally {
    membersLoading.value = false
  }
}
watch(kind, (k) => { if (k === 'user') void loadMembers() })

const form = computed(() => ({
  kind: kind.value,
  commonName: commonName.value,
  userPrincipalName: kind.value === 'user' ? userPrincipalName.value : undefined,
  email: kind.value === 'user' ? email.value : undefined,
  hostname: kind.value === 'computer' ? hostname.value : undefined,
  machineIdentifier: kind.value === 'computer' ? machineIdentifier.value : undefined,
  validityDays: validityDays.value,
  csrPem: csrPem.value.trim() || undefined
}))
const formProblem = computed(() => {
  const built = buildIssueRequest(form.value)
  if ('problem' in built) return built.problem
  if (built.request.kind !== 'user') return null
  if (membersLoading.value) return 'Loading the members of your organisation…'
  return userCertificateNameProblem(built.request, memberEmails.value, platformScope.value)
})

const shown = computed(() => {
  const q = filter.value.trim().toLowerCase()
  const certs = props.certificates.filter(c => !c.isRootCa)
  if (!q) return certs
  return certs.filter(c => c.commonName.toLowerCase().includes(q) || c.thumbprint.toLowerCase().includes(q) || (c.status || '').toLowerCase().includes(q))
})

function statusClass(c: IssuedCertificateRecord) {
  if (c.status === 'Revoked') return 'bg-destructive/10 text-destructive border-destructive/30'
  if (expiryState(c.validTo) === 'expired') return 'bg-muted text-muted-foreground border-border'
  return 'bg-emerald-500/10 text-emerald-700 dark:text-emerald-400 border-emerald-500/30'
}

function fmt(date: string | null) {
  return date ? formatDate(date) : '-'
}

async function handleIssue() {
  const built = buildIssueRequest(form.value)
  if ('problem' in built) return
  issuing.value = true
  issueError.value = null
  try {
    issued.value = await props.issue(built.request as unknown as Record<string, unknown>)
    toast.success(`Certificate issued for ${issued.value.record.commonName}.`)
    csrPem.value = ''
  } catch (e) {
    issueError.value = fetchErrorMessage(e, 'The certificate could not be issued.')
    toast.error(issueError.value)
  } finally {
    issuing.value = false
  }
}

function downloadIssued() {
  const result = issued.value
  if (!result) return
  const base = safeFileName(result.record.commonName)
  if (result.pkcs12Base64) downloadBase64(result.pkcs12Base64, `${base}.p12`, 'application/x-pkcs12')
  else downloadText(`${result.certificatePem}\n${result.issuerPem}`, `${base}.pem`, 'application/x-pem-file')
}

async function handleRevoke(c: IssuedCertificateRecord) {
  if (confirmRevokeId.value !== c.id) { confirmRevokeId.value = c.id; revokeReason.value = 'Unspecified'; return }
  try {
    await props.revoke(c.id, revokeReason.value)
    toast.success(`Revoked ${c.commonName} (${revocationReasonLabel(revokeReason.value)}).`)
  } catch (e) {
    toast.error(fetchErrorMessage(e, 'The certificate could not be revoked.'))
  } finally {
    confirmRevokeId.value = ''
  }
}
</script>

<template>
  <Card class="bg-card border-border">
    <CardHeader class="flex flex-row flex-wrap items-start justify-between gap-4">
      <div>
        <CardTitle class="text-base">Issued certificates</CardTitle>
        <CardDescription class="text-xs">
          User and computer certificates signed by the Heimdall CA. Revoked certificates are refused at validation and
          published in the CA's CRL and by its OCSP responder (certificates issued while <code>HEIMDALL_PKI_PUBLIC_URL</code>
          is set carry both addresses).
        </CardDescription>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <Button as="a" :href="crlDownloadPath('der')" download="heimdall-ca.crl" size="sm" variant="outline" class="text-xs" data-testid="pki-crl-download" title="Certificate revocation list of the active Heimdall CA (DER)">
          <Download class="w-3.5 h-3.5 mr-1" /> CRL
        </Button>
        <Button as="a" :href="crlDownloadPath('pem')" download="heimdall-ca.crl.pem" size="sm" variant="ghost" class="text-xs" title="The same CRL, PEM encoded">
          PEM
        </Button>
        <RbacButton size="sm" capability="canManageActiveDirectory" class="text-xs shrink-0" data-testid="pki-issue-toggle" @click="showIssue = !showIssue">
          <Plus class="w-3.5 h-3.5 mr-1.5" /> Issue certificate
        </RbacButton>
      </div>
    </CardHeader>
    <CardContent class="space-y-4">
      <div v-if="showIssue" class="space-y-3 rounded-lg border border-border p-4" data-testid="pki-issue-form">
        <div class="flex gap-2">
          <Button size="sm" :variant="kind === 'computer' ? 'default' : 'outline'" class="text-xs" @click="kind = 'computer'">Computer</Button>
          <Button size="sm" :variant="kind === 'user' ? 'default' : 'outline'" class="text-xs" @click="kind = 'user'">User</Button>
        </div>
        <div class="grid grid-cols-1 md:grid-cols-2 gap-2">
          <template v-if="kind === 'computer'">
            <div class="space-y-1">
              <label for="pki-issue-hostname" class="text-xs font-medium block">Hostname or FQDN</label>
              <Input id="pki-issue-hostname" v-model="hostname" placeholder="e.g. ipc-l1-main.plant.local" class="text-xs" />
            </div>
            <div class="space-y-1">
              <label for="pki-issue-machine" class="text-xs font-medium block">Machine identifier (optional)</label>
              <Input id="pki-issue-machine" v-model="machineIdentifier" placeholder="urn:heimdall:machine SAN" class="text-xs" />
            </div>
          </template>
          <template v-else>
            <div class="space-y-1">
              <label for="pki-issue-upn" class="text-xs font-medium block">User principal name</label>
              <Input id="pki-issue-upn" v-model="userPrincipalName" placeholder="UPN SAN, e.g. name@plant.example" class="text-xs" :list="platformScope ? undefined : 'pki-member-emails'" />
            </div>
            <div class="space-y-1">
              <label for="pki-issue-email" class="text-xs font-medium block">E-mail</label>
              <Input id="pki-issue-email" v-model="email" placeholder="rfc822Name SAN" class="text-xs" :list="platformScope ? undefined : 'pki-member-emails'" />
            </div>
            <datalist id="pki-member-emails">
              <option v-for="address in memberEmails ?? []" :key="address" :value="address" />
            </datalist>
            <p v-if="!platformScope" class="md:col-span-2 text-2xs text-muted-foreground" data-testid="pki-issue-members-hint">
              A user certificate of your organisation names its members only: the UPN and e-mail are a member's e-mail address.
            </p>
          </template>
          <div class="space-y-1">
            <label for="pki-issue-cn" class="text-xs font-medium block">Common name (optional)</label>
            <Input id="pki-issue-cn" v-model="commonName" class="text-xs" />
          </div>
          <div class="space-y-1">
            <label for="pki-issue-validity" class="text-xs font-medium block">Validity (days)</label>
            <Input id="pki-issue-validity" v-model.number="validityDays" type="number" min="1" max="3650" class="text-xs" />
          </div>
        </div>
        <label for="pki-issue-csr" class="text-xs font-medium block">Certificate request (PEM, optional: without one a key is generated and shown once)</label>
        <textarea id="pki-issue-csr" v-model="csrPem" rows="3" placeholder="-----BEGIN CERTIFICATE REQUEST-----" class="w-full rounded-md border border-border bg-background px-3 py-2 text-2xs font-mono" />
        <p v-if="formProblem" class="text-xs text-destructive">{{ formProblem }}</p>
        <p v-if="issueError" class="text-xs text-destructive" role="alert" data-testid="pki-issue-error">{{ issueError }}</p>
        <RbacButton size="sm" capability="canManageActiveDirectory" class="text-xs" :disabled="issuing || !!formProblem" data-testid="pki-issue-submit" @click="handleIssue">
          Issue
        </RbacButton>

        <div v-if="issued" class="rounded-lg border border-amber-500/40 bg-amber-500/10 p-3 space-y-2 text-xs" data-testid="pki-issued-once">
          <p class="font-semibold flex items-center gap-1.5"><KeyRound class="w-3.5 h-3.5" /> {{ issued.record.commonName }} ({{ issued.record.thumbprint }})</p>
          <p v-if="issued.pkcs12Password">
            PKCS#12 password (shown once, not stored): <code class="font-mono select-all">{{ issued.pkcs12Password }}</code>
          </p>
          <div class="flex gap-2">
            <Button size="sm" variant="outline" class="text-xs" @click="downloadIssued">
              <Download class="w-3.5 h-3.5 mr-1" /> {{ issued.pkcs12Base64 ? 'Download .p12' : 'Download certificate + issuer (.pem)' }}
            </Button>
            <Button size="sm" variant="ghost" class="text-xs" @click="issued = null">Done</Button>
          </div>
        </div>
      </div>

      <Input v-model="filter" placeholder="Filter by name, thumbprint or status" class="text-xs max-w-sm" />
      <div class="overflow-x-auto">
        <table class="w-full text-xs">
          <thead class="text-left text-muted-foreground border-b border-border">
            <tr>
              <th class="py-2 pr-3">Common name</th>
              <th class="py-2 pr-3">Profile</th>
              <th class="py-2 pr-3">Valid to</th>
              <th class="py-2 pr-3">Status</th>
              <th class="py-2 pr-3 text-right">Actions</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="c in shown" :key="c.id" class="border-b border-border/60" data-testid="pki-cert-row">
              <td class="py-2 pr-3">
                <NuxtLink :to="`/dashboard/admin/pki/certificates/${encodeURIComponent(c.id)}`" class="font-mono break-all text-foreground hover:underline rounded-sm focus-visible:outline-2 focus-visible:outline-ring" data-testid="pki-cert-open">{{ c.commonName }}</NuxtLink>
                <div class="text-muted-foreground font-mono text-2xs break-all">{{ c.thumbprint }}</div>
              </td>
              <td class="py-2 pr-3">
                {{ c.profileName || '-' }}
                <div class="text-2xs text-muted-foreground" data-testid="pki-cert-org">{{ c.organizationId ? `Org ${c.organizationId}` : 'No organisation' }}</div>
              </td>
              <td class="py-2 pr-3">{{ fmt(c.validTo) }}</td>
              <td class="py-2 pr-3">
                <Badge variant="outline" :class="statusClass(c)">{{ expiryState(c.validTo) === 'expired' && c.status === 'Active' ? 'Expired' : c.status }}</Badge>
                <div v-if="c.status === 'Revoked'" class="text-2xs text-muted-foreground mt-0.5" data-testid="pki-revocation-reason">
                  {{ revocationReasonLabel(c.revocationReason) }}<template v-if="c.revokedAt"> · {{ fmt(c.revokedAt) }}</template><template v-if="c.revokedBy"> · by {{ c.revokedBy }}</template>
                </div>
              </td>
              <td class="py-2 pr-3 text-right whitespace-nowrap">
                <Button v-if="c.rawPem" size="sm" variant="ghost" class="text-xs h-7" title="Download PEM" @click="downloadText(c.rawPem!, `${safeFileName(c.commonName)}.crt`, 'application/x-x509-user-cert')">
                  <Download class="w-3.5 h-3.5" />
                </Button>
                <NativeSelect
                  v-if="confirmRevokeId === c.id"
                  v-model="revokeReason"
                  aria-label="Revocation reason"
                  data-testid="pki-revoke-reason"
                  size="sm"
                  block
                  wrapper-class="mr-1"
                >
                  <option v-for="r in REVOCATION_REASONS" :key="r.value" :value="r.value">{{ r.label }}</option>
                </NativeSelect>
                <RbacButton
                  v-if="c.status !== 'Revoked'"
                  size="sm" variant="outline" capability="canManageActiveDirectory"
                  class="text-xs h-7" :class="confirmRevokeId === c.id ? 'border-destructive text-destructive' : ''"
                  @click="handleRevoke(c)"
                >
                  {{ confirmRevokeId === c.id ? 'Confirm revoke' : 'Revoke' }}
                </RbacButton>
              </td>
            </tr>
            <tr v-if="shown.length === 0">
              <td colspan="5" class="py-6 text-center text-muted-foreground">No issued certificates.</td>
            </tr>
          </tbody>
        </table>
      </div>
    </CardContent>
  </Card>
</template>
