<script setup lang="ts">
/**
 * One issued certificate on its own page: /dashboard/admin/pki/certificates/<id | thumbprint>.
 * Subject and identifiers, validity, the chain up to a trust anchor as this installation knows it,
 * revocation (state, reason, who and when, the CRL) and what the certificate is bound to (client
 * PC, organisation, directory OU, profile).
 *
 * Data: `/api/pki/certificates`, `/api/pki/ca`, `/api/pki/trust-store` (ItAdministration).
 */
import { computed, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { Download, KeyRound, RefreshCw } from 'lucide-vue-next'
import { toast } from 'vue-sonner'
import { Button } from '~/components/ui/button'
import { NativeSelect } from '~/components/ui/native-select'
import PageHeader from '~/components/common/PageHeader.vue'
import PageSection from '~/components/common/PageSection.vue'
import PageState from '~/components/common/PageState.vue'
import DetailLayout from '~/components/common/DetailLayout.vue'
import PropertyList, { type PropertyItem } from '~/components/common/PropertyList.vue'
import StatusBadge from '~/components/common/StatusBadge.vue'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import SkeletonPage from '~/components/skeletons/SkeletonPage.vue'
import { useInitialLoad } from '~/composables/useInitialLoad'
import { usePageAccess } from '~/composables/usePageAccess'
import { usePageBreadcrumb } from '~/composables/usePageBreadcrumb'
import { usePki, pkiErrorMessage } from '~/composables/usePki'
import { useRbacPermission, RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { buildEntityLink } from '~/utils/entityLinks'
import { formatDateTime } from '~/utils/dateFormat'
import { downloadText, safeFileName } from '~/utils/fileDownload'
import { REVOCATION_REASONS, certificateChain, certificateState, crlDownloadPath, revocationReasonLabel, validityRemaining } from '~/utils/pki'

definePageMeta({ layout: 'shadcn-dashboard' })

const route = useRoute()
const certRef = computed(() => {
  const raw = route.params?.id
  return String(Array.isArray(raw) ? raw[0] : raw ?? '')
})

const { isItAdmin } = useRbacPermission()
const pki = usePki()
const { ca, trustStore, certificates, error } = pki
/** By id, then by thumbprint (the client PC page links by thumbprint). */
const certificate = computed(() => {
  const wanted = certRef.value.toLowerCase()
  return certificates.value.find(c => c.id.toLowerCase() === wanted)
    ?? certificates.value.find(c => !!c.thumbprint && c.thumbprint.toLowerCase() === wanted) ?? null
})
const { showSkeleton, track, markSettled } = useInitialLoad(() => !!certificate.value)
const { denied, accessKnown } = usePageAccess(isItAdmin, () => { void track(pki.refresh()) })
// Without the right nothing loads: settle so the notice shows instead of the skeleton.
const stopDenied = watch(denied, (isDenied) => { if (isDenied) { markSettled(); queueMicrotask(() => stopDenied()) } }, { immediate: true })

usePageBreadcrumb(() => certificate.value?.commonName ?? '', { title: () => (certificate.value ? `${certificate.value.commonName} · Certificates` : 'Certificates') })
usePageBreadcrumb('Certificates & Trust', { path: '/dashboard/admin/pki' })
usePageBreadcrumb('Issued certificates', { path: '/dashboard/admin/pki/certificates' })

const state = computed(() => (certificate.value ? certificateState(certificate.value) : { label: '', tone: 'neutral' as const }))
const chain = computed(() => (certificate.value ? certificateChain(certificate.value, ca.value, trustStore.value) : []))
const ROLE_LABEL = { certificate: 'Certificate', 'issuing-ca': 'Issuing CA', anchor: 'Trust anchor' } as const
const TRUST_TONE = { trusted: 'ok', untrusted: 'bad', unknown: 'warn' } as const
const TRUST_LABEL = { trusted: 'Trusted', untrusted: 'Not trusted', unknown: 'Unknown' } as const

const subject = computed<PropertyItem[]>(() => {
  const c = certificate.value
  if (!c) return []
  return [
    { key: 'cn', label: 'Common name', value: c.commonName, mono: true },
    { key: 'issuer', label: 'Issuer', value: c.issuer, mono: true },
    { key: 'serial', label: 'Serial number', value: c.serialNumber, mono: true },
    { key: 'thumbprint', label: 'Thumbprint (SHA-1)', value: c.thumbprint, mono: true },
    { key: 'profile', label: 'Profile', value: c.profileName }
  ]
})
const validity = computed<PropertyItem[]>(() => {
  const c = certificate.value
  if (!c) return []
  return [
    { key: 'from', label: 'Valid from', value: c.validFrom ? formatDateTime(c.validFrom) : '' },
    { key: 'to', label: 'Valid to', value: c.validTo ? formatDateTime(c.validTo) : '', hint: validityRemaining(c.validTo) },
    { key: 'issued', label: 'Recorded', value: c.createdAt ? formatDateTime(c.createdAt) : '' }
  ]
})
const revocation = computed<PropertyItem[]>(() => {
  const c = certificate.value
  if (!c || c.status !== 'Revoked') return []
  return [
    { key: 'reason', label: 'Reason', value: revocationReasonLabel(c.revocationReason) },
    { key: 'at', label: 'Revoked', value: c.revokedAt ? formatDateTime(c.revokedAt) : '' },
    { key: 'by', label: 'By', value: c.revokedBy }
  ]
})
const binding = computed<PropertyItem[]>(() => {
  const c = certificate.value
  if (!c) return []
  return [
    { key: 'pc', label: 'Client PC', value: c.clientPcId ? 'Open the client PC' : 'Not bound to a client PC', to: c.clientPcId ? buildEntityLink('controller', c.clientPcId) : null },
    { key: 'organisation', label: 'Organisation', value: c.organizationId || 'None (issued by a platform administrator)', to: c.organizationId ? `/dashboard/organizations/${encodeURIComponent(c.organizationId)}` : null },
    { key: 'ou', label: 'Directory OU', value: c.adOuPath, mono: true },
    { key: 'id', label: 'Record id', value: c.id, mono: true }
  ]
})

// ── Revoke ──────────────────────────────────────────────────────────────────
const revoking = ref(false)
const reason = ref<string>('Unspecified')
const busy = ref(false)
async function revoke() {
  const c = certificate.value
  if (!c) return
  busy.value = true
  try {
    await pki.revoke(c.id, reason.value)
    toast.success(`Revoked ${c.commonName} (${revocationReasonLabel(reason.value)}).`)
    revoking.value = false
  } catch (caught) {
    toast.error(pkiErrorMessage(caught, 'The certificate could not be revoked.'))
  } finally {
    busy.value = false
  }
}
function download() {
  const c = certificate.value
  if (c?.rawPem) downloadText(c.rawPem, `${safeFileName(c.commonName)}.crt`, 'application/x-x509-user-cert')
}
const refreshing = ref(false)
async function refresh() {
  refreshing.value = true
  try { await pki.refresh() } finally { refreshing.value = false }
}
</script>

<template>
  <div class="pb-12" data-testid="certificate-page">
    <PageState
      v-if="denied"
      kind="forbidden" entity="certificate" :message="RBAC_TOOLTIPS.IT_ADMIN"
      back-to="/dashboard" back-label="Back to the dashboard" data-testid="certificate-forbidden"
    />
    <SkeletonPage v-else-if="showSkeleton || !accessKnown" variant="detail" label="Loading the certificate…" />
    <PageState
      v-else-if="error && !certificate"
      :kind="/401|403|forbidden|unauthor/i.test(error) ? 'forbidden' : 'error'"
      entity="certificate" :message="error" back-to="/dashboard/admin/pki" back-label="Certificates &amp; Trust" @retry="refresh"
    />
    <PageState v-else-if="!certificate" kind="not-found" entity="certificate" :reference="certRef" back-to="/dashboard/admin/pki" back-label="Certificates &amp; Trust" />

    <div v-else class="space-y-6">
      <PageHeader :title="certificate.commonName" :icon="KeyRound" back-to="/dashboard/admin/pki" back-label="Certificates &amp; Trust" test-id="certificate-title">
        <template #status><StatusBadge :tone="state.tone" :label="state.label" data-testid="certificate-state" /></template>
        <template #meta>
          <span v-if="certificate.profileName">{{ certificate.profileName }}</span>
          <span v-if="certificate.validTo">valid to {{ formatDateTime(certificate.validTo) }} ({{ validityRemaining(certificate.validTo) }})</span>
        </template>
        <template #actions>
          <Button v-if="certificate.rawPem" size="sm" variant="outline" class="h-8 gap-1.5" data-testid="certificate-download" @click="download"><Download class="size-3.5" />Download PEM</Button>
          <Button v-if="certificate.status !== 'Revoked'" size="sm" variant="outline" class="h-8 gap-1.5 text-rose-700 dark:text-rose-300" data-testid="certificate-revoke" @click="revoking = true">Revoke</Button>
          <Button size="sm" variant="ghost" class="h-8 gap-1.5 cursor-pointer" :disabled="refreshing" aria-label="Refresh" @click="refresh">
            <RefreshCw class="size-3.5" :class="{ 'animate-spin': refreshing }" />
          </Button>
        </template>
      </PageHeader>

      <DetailLayout>
        <PageSection title="Subject" data-testid="certificate-subject">
          <PropertyList :items="subject" hide-empty />
        </PageSection>

        <PageSection title="Validity" data-testid="certificate-validity">
          <PropertyList :items="validity" hide-empty />
        </PageSection>

        <PageSection title="Chain" description="As this installation knows it: names are matched against the Heimdall CA and the trust store. Signatures are verified by the server and the agents, not here." flush data-testid="certificate-chain">
          <ol class="divide-y divide-border">
            <li v-for="(link, i) in chain" :key="i" class="flex flex-wrap items-start gap-x-4 gap-y-1 px-4 py-2.5" :data-role="link.role">
              <span class="w-24 shrink-0 text-xs text-muted-foreground pt-0.5">{{ ROLE_LABEL[link.role] }}</span>
              <span class="min-w-0 flex-1">
                <span class="block text-[13px] text-foreground [overflow-wrap:anywhere]">{{ link.subject }}</span>
                <span class="block text-xs text-muted-foreground [overflow-wrap:anywhere]">
                  {{ link.note }}<template v-if="link.validTo"> · valid to {{ formatDateTime(link.validTo) }}</template>
                </span>
                <span v-if="link.thumbprint" class="block font-mono text-xs text-muted-foreground break-all">{{ link.thumbprint }}</span>
              </span>
              <StatusBadge plain :tone="TRUST_TONE[link.trust]" :label="TRUST_LABEL[link.trust]" />
            </li>
          </ol>
        </PageSection>

        <PageSection title="Revocation" data-testid="certificate-revocation">
          <PropertyList v-if="revocation.length" :items="revocation" hide-empty />
          <p v-else class="text-[13px] text-foreground">Not revoked.</p>
          <p class="mt-3 text-xs text-muted-foreground">
            Verifiers read the revocation list of the Heimdall CA:
            <a :href="crlDownloadPath()" class="text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">CRL (DER)</a>,
            <a :href="crlDownloadPath('pem')" class="text-foreground underline decoration-muted-foreground/50 underline-offset-2 hover:decoration-foreground">CRL (PEM)</a>.
          </p>
        </PageSection>

        <template #rail>
          <PageSection title="Bound to" plain :level="3">
            <PropertyList :items="binding" hide-empty dense data-testid="certificate-binding" />
          </PageSection>
        </template>
      </DetailLayout>

      <ConfirmActionDialog
        :open="revoking"
        title="Revoke certificate"
        :description="`${certificate.commonName} stops being accepted once verifiers read the next revocation list. This cannot be undone.`"
        confirm-label="Revoke"
        :busy="busy"
        @update:open="revoking = $event"
        @confirm="revoke"
      >
        <label class="block space-y-1.5 text-xs text-muted-foreground">
          <span>Reason</span>
          <NativeSelect v-model="reason" aria-label="Revocation reason" size="sm" block data-testid="certificate-revoke-reason">
            <option v-for="r in REVOCATION_REASONS" :key="r.value" :value="r.value">{{ r.label }}</option>
          </NativeSelect>
        </label>
      </ConfirmActionDialog>
    </div>
  </div>
</template>
