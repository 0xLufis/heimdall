<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { Button } from '@/components/ui/button'
import RbacButton from '@/components/common/RbacButton.vue'
import { Card, CardContent, CardHeader, CardTitle, CardDescription } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { Badge } from '@/components/ui/badge'
import RootCertImportModal from '@/components/admin/RootCertImportModal.vue'
import OuCertificateRuleModal from '@/components/admin/OuCertificateRuleModal.vue'
import { isGlobalRowReadOnly } from '~/utils/tenantRows'
import { isPlatformAdminRole } from '~/utils/roles'
import { useAuthSession } from '~/composables/useAuthSession'
import { fetchErrorMessage } from '~/utils/fetchError'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import {
  KeyIcon,
  ShieldAlertIcon,
  RefreshCwIcon,
  PlusIcon,
  BanIcon,
  ShieldCheckIcon,
  DownloadIcon,
  Trash2Icon,
} from 'lucide-vue-next'

/**
 * "Certificates" tab of System Settings: the project root CA, AD OU certificate assignment rules and
 * issued client certificates. Loads its data when the tab opens; status lines go to `message`.
 */
const message = defineModel<string>('message', { required: true })
const error = defineModel<string>('error', { required: true })
/** Shared with the AD tab's "Auto-Enroll Profiles" count, which the page loads up front. */
const ouRules = defineModel<any[]>('ouRules', { required: true })

// Global OU certificate rules (no organisation) are maintained by platform administrators; tenants see them read-only.
const { userRole: sessionRole } = useAuthSession()
const ouRuleReadOnly = (rule: { organizationId?: string | null }) => isGlobalRowReadOnly(rule, isPlatformAdminRole(sessionRole.value))

// PKI, Root CA & Certificates
const rootCa = ref<any>(null)
const rootCertModalOpen = ref(false)
const ouRuleModalOpen = ref(false)
const ruleToEdit = ref<any>(null)
const certificates = ref<any[]>([])
const newCertCN = ref('')
const issuingCert = ref(false)
const syncingCerts = ref(false)

/** Root CA, OU certificate rules and issued certificates (backend proxy first, BFF fallback). */
async function loadCertificateData() {
  // 4. PKI Root CA
  try {
    let rootRes: any = null
    try {
      rootRes = await $fetch('/api/proxy/v1/certificatemanagement/root-ca')
    } catch {
      rootRes = await $fetch('/api/pki/root-ca')
    }
    if (rootRes) rootCa.value = rootRes
  } catch (err) {
    console.warn('[system-settings] root CA unavailable:', err)
  }

  // 5. OU Certificate Rules
  try {
    let rulesRes: any = null
    try {
      rulesRes = await $fetch('/api/proxy/v1/certificatemanagement/ou-rules')
    } catch {
      rulesRes = await $fetch('/api/pki/ou-rules')
    }
    if (rulesRes) ouRules.value = rulesRes
  } catch (err) {
    console.warn('[system-settings] OU certificate rules unavailable:', err)
  }

  // 6. Issued Client Certificates
  try {
    let certsRes: any = null
    try {
      certsRes = await $fetch('/api/proxy/v1/certificatemanagement')
    } catch {
      certsRes = await $fetch('/api/pki/root-ca') // or list
    }
    if (certsRes && Array.isArray(certsRes)) certificates.value = certsRes
  } catch (err) {
    console.warn('[system-settings] issued certificates unavailable:', err)
  }
}

async function triggerOuCertificateSync() {
  syncingCerts.value = true
  message.value = ''
  try {
    let res: any = null
    try {
      res = await $fetch('/api/proxy/v1/certificatemanagement/sync-ou-certificates', { method: 'POST' })
    } catch {
      res = await $fetch('/api/pki/sync-ou-certificates', { method: 'POST' })
    }
    message.value = res?.message || 'Synchronized certificates across all matching OU rules.'
    await loadCertificateData()
  } catch (err) {
    error.value = fetchErrorMessage(err, 'OU certificate synchronization failed.')
  } finally {
    syncingCerts.value = false
  }
}

async function deleteOuRule(id: string) {
  try {
    try {
      await $fetch(`/api/proxy/v1/certificatemanagement/ou-rules/${id}`, { method: 'DELETE' })
    } catch {
      await $fetch(`/api/pki/ou-rules/${id}`, { method: 'DELETE' })
    }
    ouRules.value = ouRules.value.filter(r => r.id !== id)
  } catch (err) {
    console.warn('[system-settings] OU certificate rule not deleted:', err)
  }
}

function openEditOuRule(rule: any) {
  ruleToEdit.value = rule
  ouRuleModalOpen.value = true
}

function openNewOuRule() {
  ruleToEdit.value = null
  ouRuleModalOpen.value = true
}

async function revokeCertificate(id: string) {
  try {
    await $fetch(`/api/proxy/v1/certificatemanagement/${id}/revoke`, { method: 'POST' })
    const c = certificates.value.find(cert => cert.id === id)
    if (c) c.status = 'Revoked'
  } catch (err) {
    error.value = fetchErrorMessage(err, 'The certificate could not be revoked.')
  }
}

function downloadRootCert() {
  if (typeof window !== 'undefined' && rootCa.value?.rawPem) {
    const blob = new Blob([rootCa.value.rawPem], { type: 'application/x-x509-ca-cert' })
    const url = URL.createObjectURL(blob)
    const a = document.createElement('a')
    a.href = url
    a.download = 'heimdall-project-root-ca.crt'
    a.click()
    URL.revokeObjectURL(url)
  }
}

async function issueCertificate() {
  if (!newCertCN.value) return
  issuingCert.value = true
  try {
    const res = await $fetch<any>('/api/proxy/v1/certificatemanagement/generate', {
      method: 'POST',
      body: { commonName: newCertCN.value, validityYears: 1 },
    })
    if (res) certificates.value.unshift(res)
    newCertCN.value = ''
  } catch (err) {
    error.value = fetchErrorMessage(err, 'The certificate could not be issued.')
  } finally {
    issuingCert.value = false
  }
}

// The tab opens on a click, so its first load shows card skeletons (no server render involved); reloads
// after an import or a rule change keep the cards on screen.
const { showSkeleton, track: trackInitialLoad } = useInitialLoad()

onMounted(() => {
  trackInitialLoad(loadCertificateData())
})
</script>

<template>
  <div class="space-y-6">
      <p class="text-xs text-muted-foreground">
        Trust store, subordinate CA (CSR) and certificate issuance:
        <NuxtLink to="/dashboard/admin/pki" class="text-primary hover:underline">Certificates &amp; Trust</NuxtLink>.
      </p>
      <SkeletonCardGrid v-if="showSkeleton" :count="3" grid-class="grid-cols-1 gap-6" card-class="h-56" data-testid="certificates-tab-skeleton" />
      <template v-else>
      <!-- Project Root CA Card -->
      <Card class="bg-card border-border">
        <CardHeader>
          <div class="flex flex-col md:flex-row md:items-center justify-between gap-4">
            <div>
              <CardTitle class="text-base text-foreground flex items-center gap-2">
                <ShieldCheckIcon class="h-5 w-5 text-emerald-600 dark:text-emerald-400" />
                Project Root Certificate Authority (Root CA)
              </CardTitle>
              <CardDescription class="text-xs text-muted-foreground">
                Trust anchor for the certificates Heimdall issues: kiosk workstations, users and the server's plugin countersignature. Generate a self-signed root, or import an enterprise / AD CA.
              </CardDescription>
            </div>
            <div class="flex items-center gap-2">
              <Button size="sm" variant="outline" class="border-border text-foreground hover:bg-muted/50 text-xs" @click="downloadRootCert">
                <DownloadIcon class="h-3.5 w-3.5 mr-1.5" />
                Export Root Certificate (.crt)
              </Button>
              <RbacButton
                size="sm"
                capability="canManageActiveDirectory"
                class="bg-emerald-600 hover:bg-emerald-500 text-white text-xs font-medium"
                @click="rootCertModalOpen = true"
              >
                <ShieldAlertIcon class="h-3.5 w-3.5 mr-1.5" />
                Install External Root CA
              </RbacButton>
            </div>
          </div>
        </CardHeader>
        <CardContent>
          <div v-if="rootCa" class="p-4 rounded-xl border border-emerald-500/30 bg-emerald-500/10 space-y-3">
            <div class="flex flex-col md:flex-row md:items-center justify-between gap-2 border-b border-border/80 pb-3">
              <div>
                <div class="text-sm font-bold text-emerald-700 dark:text-emerald-300">{{ rootCa.commonName }}</div>
                <div class="text-xs text-muted-foreground mt-0.5">Issuer: {{ rootCa.issuer || rootCa.commonName }}</div>
              </div>
              <Badge class="bg-emerald-500/15 text-emerald-700 dark:text-emerald-300 border-emerald-500/30 text-xs">
                Active Project Root CA
              </Badge>
            </div>

            <div class="grid grid-cols-1 md:grid-cols-3 gap-3 text-xs">
              <div>
                <span class="text-muted-foreground">SHA-1 Thumbprint:</span>
                <div class="font-mono text-emerald-600 dark:text-emerald-400 text-[11px] mt-0.5 truncate">{{ rootCa.thumbprint }}</div>
              </div>
              <div>
                <span class="text-muted-foreground">Algorithm & Serial:</span>
                <div class="font-mono text-foreground text-[11px] mt-0.5">
                  {{ rootCa.keyAlgorithm || 'RSA-4096' }} • {{ rootCa.serialNumber || 'Primary' }}
                </div>
              </div>
              <div>
                <span class="text-muted-foreground">Validity Window:</span>
                <div class="text-foreground text-[11px] mt-0.5">
                  Until {{ new Date(rootCa.validTo).toLocaleDateString() }}
                </div>
              </div>
            </div>
          </div>
        </CardContent>
      </Card>

      <!-- AD OU Certificate Assignment Rules Card -->
      <Card class="bg-card border-border">
        <CardHeader>
          <div class="flex flex-col md:flex-row md:items-center justify-between gap-4">
            <div>
              <CardTitle class="text-base text-foreground flex items-center gap-2">
                <KeyIcon class="h-5 w-5 text-indigo-600 dark:text-indigo-400" />
                Active Directory OU Certificate Assignment Rules
              </CardTitle>
              <CardDescription class="text-xs text-muted-foreground">
                Map Active Directory OUs to specific mTLS certificate profiles. Edge nodes imported from these OUs are automatically enrolled.
              </CardDescription>
            </div>
            <div class="flex items-center gap-2">
              <RbacButton
                size="sm"
                capability="canManageActiveDirectory"
                variant="outline"
                class="border-indigo-500/40 text-indigo-600 dark:text-indigo-400 hover:bg-indigo-500/10 text-xs"
                @click="triggerOuCertificateSync"
                :disabled="syncingCerts"
              >
                <RefreshCwIcon class="h-3.5 w-3.5 mr-1.5" :class="{ 'animate-spin': syncingCerts }" />
                {{ syncingCerts ? 'Enrolling...' : 'Synchronize Fleet Certificates' }}
              </RbacButton>
              <RbacButton
                size="sm"
                capability="canManageActiveDirectory"
                class="bg-indigo-600 hover:bg-indigo-500 text-white text-xs"
                @click="openNewOuRule"
              >
                <PlusIcon class="h-3.5 w-3.5 mr-1.5" />
                Define OU Enrollment Rule
              </RbacButton>
            </div>
          </div>
        </CardHeader>
        <CardContent class="space-y-4">
          <div class="overflow-x-auto rounded-lg border border-border">
            <table class="w-full text-left text-sm">
              <thead class="bg-muted/50 text-muted-foreground text-xs uppercase tracking-wider border-b border-border">
                <tr>
                  <th class="px-4 py-3">AD OU Distinguished Name</th>
                  <th class="px-4 py-3">Certificate Profile</th>
                  <th class="px-4 py-3">Algorithm</th>
                  <th class="px-4 py-3">Validity</th>
                  <th class="px-4 py-3 text-center">Auto-Enroll</th>
                  <th class="px-4 py-3 text-right">Actions</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-border font-sans">
                <tr v-for="rule in ouRules" :key="rule.id" class="hover:bg-muted/40 transition-colors">
                  <td class="px-4 py-3 font-mono text-xs text-foreground">
                    {{ rule.ouPath }}
                    <Badge v-if="!rule.organizationId" variant="outline" class="ml-1 text-[9px] uppercase" data-testid="ou-rule-global" title="Applies to every organisation without its own rule for this OU; platform administrators maintain it">Global</Badge>
                  </td>
                  <td class="px-4 py-3 font-medium text-indigo-700 dark:text-indigo-300">{{ rule.profileName }}</td>
                  <td class="px-4 py-3 font-mono text-xs text-muted-foreground">{{ rule.keyAlgorithm || 'RSA-2048' }}</td>
                  <td class="px-4 py-3 text-xs text-foreground">{{ rule.validityYears }} Years</td>
                  <td class="px-4 py-3 text-center">
                    <Badge :class="rule.autoEnroll ? 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-300 border-emerald-500/30' : 'bg-muted text-muted-foreground'">
                      {{ rule.autoEnroll ? 'Enabled' : 'Disabled' }}
                    </Badge>
                  </td>
                  <td v-if="ouRuleReadOnly(rule)" class="px-4 py-3 text-right text-[11px] text-muted-foreground" data-testid="ou-rule-readonly">Read-only (global)</td>
                  <td v-else class="px-4 py-3 text-right space-x-1">
                    <RbacButton capability="canManageActiveDirectory" variant="ghost" size="sm" class="h-8 px-2 text-indigo-600 dark:text-indigo-400 hover:text-indigo-700 dark:hover:text-indigo-300 hover:bg-indigo-500/10" @click="openEditOuRule(rule)">
                      Edit
                    </RbacButton>
                    <RbacButton capability="canManageActiveDirectory" variant="ghost" size="sm" class="h-8 px-2 text-rose-600 dark:text-rose-400 hover:text-rose-700 dark:hover:text-rose-300 hover:bg-rose-500/10" @click="deleteOuRule(rule.id)">
                      <Trash2Icon class="h-4 w-4" />
                    </RbacButton>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>
        </CardContent>
      </Card>

      <!-- Issued Client Certificates Table -->
      <Card class="bg-card border-border">
        <CardHeader>
          <div class="flex items-center justify-between">
            <div>
              <CardTitle class="text-base text-foreground">Issued Client Certificates</CardTitle>
              <CardDescription class="text-xs text-muted-foreground">Certificates issued by the Heimdall CA to kiosk workstations, users and the server's plugin-signing identity.</CardDescription>
            </div>
          </div>
        </CardHeader>
        <CardContent class="space-y-4">
          <div class="flex gap-2 p-3 bg-muted/30 rounded-lg border border-border">
            <Input v-model="newCertCN" placeholder="Enter Common Name (e.g. CPC-010-Heimdall-Node)..." class="text-sm bg-background border-border text-foreground" />
            <RbacButton size="sm" capability="canManageActiveDirectory" class="bg-indigo-600 hover:bg-indigo-500 text-white text-xs" @click="issueCertificate" :disabled="issuingCert || !newCertCN">
              <PlusIcon class="h-4 w-4 mr-1.5" />
              Generate Client Certificate
            </RbacButton>
          </div>

          <div class="overflow-x-auto rounded-lg border border-border">
            <table class="w-full text-sm text-left">
              <thead class="bg-muted/50 text-muted-foreground text-xs uppercase border-b border-border">
                <tr>
                  <th class="px-4 py-3">Common Name</th>
                  <th class="px-4 py-3">Profile / AD OU</th>
                  <th class="px-4 py-3">SHA-1 Thumbprint</th>
                  <th class="px-4 py-3">Validity</th>
                  <th class="px-4 py-3">Status</th>
                  <th class="px-4 py-3 text-right">Actions</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-border">
                <tr v-for="c in certificates" :key="c.id" class="hover:bg-muted/40 transition-colors">
                  <td class="px-4 py-3 font-medium text-foreground">{{ c.commonName }}</td>
                  <td class="px-4 py-3 text-xs text-muted-foreground">
                    <div>{{ c.profileName || 'Standard Client' }}</div>
                    <div v-if="c.adOuPath" class="text-[10px] font-mono text-muted-foreground/80 truncate max-w-[200px]">{{ c.adOuPath }}</div>
                  </td>
                  <td class="px-4 py-3 font-mono text-xs text-muted-foreground">{{ c.thumbprint }}</td>
                  <td class="px-4 py-3 text-xs text-muted-foreground">Until {{ new Date(c.validTo).toLocaleDateString() }}</td>
                  <td class="px-4 py-3">
                    <Badge :class="c.status === 'Active' ? 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-300 border-emerald-500/30' : 'bg-muted text-muted-foreground'">
                      {{ c.status }}
                    </Badge>
                  </td>
                  <td class="px-4 py-3 text-right">
                    <RbacButton 
                      v-if="c.status === 'Active'"
                      capability="canManageActiveDirectory"
                      variant="ghost" 
                      size="sm" 
                      class="text-rose-600 dark:text-rose-400 hover:text-rose-700 dark:hover:text-rose-300 hover:bg-rose-500/10 text-xs h-8 px-2" 
                      @click="revokeCertificate(c.id)"
                    >
                      <BanIcon class="h-3.5 w-3.5 mr-1" />
                      Revoke
                    </RbacButton>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>
        </CardContent>
      </Card>
      </template>

    <RootCertImportModal
      :open="rootCertModalOpen"
      @close="rootCertModalOpen = false"
      @imported="(cert) => { rootCa = cert; loadCertificateData() }"
    />

    <OuCertificateRuleModal
      :open="ouRuleModalOpen"
      :rule-to-edit="ruleToEdit"
      @close="ouRuleModalOpen = false"
      @saved="() => loadCertificateData()"
    />
  </div>
</template>
