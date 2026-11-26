<script setup lang="ts">
import { computed, watch } from 'vue'
import { KeyRound, RefreshCw } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import HeimdallCaPanel from '~/components/pki/HeimdallCaPanel.vue'
import TrustStoreTable from '~/components/pki/TrustStoreTable.vue'
import IssuedCertificatesPanel from '~/components/pki/IssuedCertificatesPanel.vue'
import TrustBundlePushPanel from '~/components/pki/TrustBundlePushPanel.vue'
import { usePki } from '~/composables/usePki'
import { useMounted } from '@vueuse/core'
import { useInitialLoad } from '~/composables/useInitialLoad'
import SkeletonCardGrid from '~/components/skeletons/SkeletonCardGrid.vue'
import SkeletonTable from '~/components/skeletons/SkeletonTable.vue'
import PageState from '~/components/common/PageState.vue'
import { useRbacPermission, RBAC_TOOLTIPS } from '~/composables/useRbacPermission'
import { useOrganizationNames } from '~/composables/useOrganizationNames'

definePageMeta({
  layout: 'shadcn-dashboard'
})

// PKI administration (ItAdministration): the BFF's /api/pki/* routes check the policy, the backend's
// CertificateManagementController checks it again.
const { isItAdmin } = useRbacPermission()
const pki = usePki()
const { ca, trustStore, certificates, pending, loading, error } = pki
// Names for the trust store's organisation column and the bind / import choices (every organisation for platform
// administrators; a tenant IT administrator sees its own, other ids stay ids).
const { names: organizationNames } = useOrganizationNames()

// The CA, trust store and certificate panels show skeletons in the server render and until the first
// load settles (also on failure: the error banner and the empty panels then show); Refresh keeps them.
const { showSkeleton, track: trackInitialLoad, markSettled } = useInitialLoad()
// The session role is not known in the server render (nor while hydrating), so the access decision waits for
// mount and the client session: until then the page shows its skeletons instead of the "IT administrators only" notice, which every
// administrator would otherwise see flash first.
const mounted = useMounted()
const { isAuthenticated } = useAuthSession()
const accessKnown = computed(() => mounted.value && isAuthenticated.value)

// Load once the access decision is known (the session can arrive after mount).
const stopAccessWatch = watch(accessKnown, (known) => {
  if (!known) return
  if (isItAdmin.value) trackInitialLoad(pki.refresh())
  else markSettled()
  queueMicrotask(() => stopAccessWatch())
}, { immediate: true })
</script>

<template>
  <PageState
    v-if="accessKnown && !isItAdmin"
    kind="forbidden"
    entity="page"
    :message="RBAC_TOOLTIPS.IT_ADMIN"
    back-to="/dashboard"
    back-label="Back to the dashboard"
    data-testid="pki-forbidden"
  />
  <div v-else class="space-y-6 pb-12">
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 border-b border-border pb-5">
      <div>
        <h1 class="text-2xl font-semibold tracking-tight text-foreground flex items-center gap-3">
          <KeyRound class="h-6 w-6 shrink-0 text-muted-foreground" />
          <span>Certificates &amp; Trust</span>
        </h1>
        <p class="text-sm text-muted-foreground mt-1">
          Heimdall certificate authority, trusted enterprise CAs and issued user / computer certificates.
        </p>
      </div>
      <Button v-if="isItAdmin" variant="outline" size="sm" class="text-xs" :disabled="loading" @click="pki.refresh()">
        <RefreshCw class="w-3.5 h-3.5 mr-1.5" :class="loading ? 'animate-spin' : ''" /> Refresh
      </Button>
    </div>

    <div v-if="error" class="rounded-lg border border-destructive/30 bg-destructive/10 p-3 text-xs text-destructive">{{ error }}</div>
    <span v-if="showSkeleton" class="sr-only" role="status">Loading certificates...</span>
    <SkeletonCardGrid v-if="showSkeleton" :count="1" grid-class="grid-cols-1" card-class="h-56" data-testid="pki-ca-skeleton" />
    <HeimdallCaPanel
      v-else
      :ca="ca"
      :pending="pending"
      :create-self-signed-root="pki.createSelfSignedRoot"
      :create-subordinate-csr="pki.createSubordinateCsr"
      :complete-subordinate="pki.completeSubordinate"
      :fetch-trust-bundle="pki.fetchTrustBundle"
    />
    <SkeletonTable v-if="showSkeleton" :rows="3" :columns="5" :toolbar="false" data-testid="pki-trust-store-skeleton" />
    <TrustStoreTable
      v-else
      :rows="trustStore"
      :organizations="organizationNames"
      :import-trusted-ca="pki.importTrustedCa"
      :set-trust="pki.setTrust"
      :set-trust-organization="pki.setTrustOrganization"
      :remove-trusted-ca="pki.removeTrustedCa"
    />
    <TrustBundlePushPanel />
    <SkeletonTable v-if="showSkeleton" :rows="3" :columns="5" :toolbar="false" data-testid="pki-certificates-skeleton" />
    <IssuedCertificatesPanel v-else :certificates="certificates" :issue="pki.issue" :revoke="pki.revoke" />
  </div>
</template>
