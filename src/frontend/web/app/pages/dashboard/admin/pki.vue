<script setup lang="ts">
import { onMounted } from 'vue'
import { KeyRound, RefreshCw } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import HeimdallCaPanel from '~/components/pki/HeimdallCaPanel.vue'
import TrustStoreTable from '~/components/pki/TrustStoreTable.vue'
import IssuedCertificatesPanel from '~/components/pki/IssuedCertificatesPanel.vue'
import TrustBundlePushPanel from '~/components/pki/TrustBundlePushPanel.vue'
import { usePki } from '~/composables/usePki'
import { useRbacPermission, RBAC_TOOLTIPS } from '~/composables/useRbacPermission'

definePageMeta({
  layout: 'shadcn-dashboard'
})

// PKI administration (ItAdministration): the BFF's /api/pki/* routes check the policy, the backend's
// CertificateManagementController checks it again.
const { isItAdmin } = useRbacPermission()
const pki = usePki()
const { ca, trustStore, certificates, pending, loading, error } = pki

onMounted(() => {
  if (isItAdmin.value) pki.refresh()
})
</script>

<template>
  <div class="space-y-6 pb-12">
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 border-b border-border pb-5">
      <div>
        <div class="flex items-center gap-2 text-xs font-bold uppercase tracking-wider text-primary mb-1">
          <NuxtLink to="/dashboard" class="hover:underline">Dashboard</NuxtLink>
          <span class="text-muted-foreground/50">/</span>
          <span class="text-muted-foreground">Certificates &amp; Trust</span>
        </div>
        <h1 class="text-2xl font-black tracking-tight text-foreground flex items-center gap-3">
          <div class="p-2 rounded-xl bg-primary/10 text-primary border border-primary/20">
            <KeyRound class="h-6 w-6" />
          </div>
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

    <div v-if="!isItAdmin" class="rounded-xl border border-border bg-muted/40 p-6 text-sm text-muted-foreground" data-testid="pki-forbidden">
      {{ RBAC_TOOLTIPS.IT_ADMIN }}
    </div>
    <template v-else>
      <div v-if="error" class="rounded-xl border border-destructive/30 bg-destructive/10 p-3 text-xs text-destructive">{{ error }}</div>
      <HeimdallCaPanel
        :ca="ca"
        :pending="pending"
        :create-self-signed-root="pki.createSelfSignedRoot"
        :create-subordinate-csr="pki.createSubordinateCsr"
        :complete-subordinate="pki.completeSubordinate"
        :fetch-trust-bundle="pki.fetchTrustBundle"
      />
      <TrustStoreTable :rows="trustStore" :import-trusted-ca="pki.importTrustedCa" :set-trust="pki.setTrust" :remove-trusted-ca="pki.removeTrustedCa" />
      <TrustBundlePushPanel />
      <IssuedCertificatesPanel :certificates="certificates" :issue="pki.issue" :revoke="pki.revoke" />
    </template>
  </div>
</template>
