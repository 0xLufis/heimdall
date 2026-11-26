<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { ref, computed } from 'vue'
import { toast } from 'vue-sonner'
import { Send } from 'lucide-vue-next'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '~/components/ui/card'
import { Input } from '~/components/ui/input'
import RbacButton from '~/components/common/RbacButton.vue'
import { useAuthSession } from '~/composables/useAuthSession'
import { isPlatformAdminRole } from '~/utils/roles'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'
import { describeTrustBundlePush, trustBundlePushRequest, type TrustBundlePushResult } from '~/utils/agentTrustBundle'

/**
 * Re-pushes the current trust bundle to the agents (`POST /api/v1/certificatemanagement/trust-bundle/push`, the backend's
 * `certificatemanagement/trust-bundle/push`): a signed configuration change that sets only
 * `TrustedCaCertificatesPem`. Trust-store changes already push automatically; this covers agents
 * that were offline or freshly enrolled. IT administrators reach their organisation's agents;
 * platform administrators may name another organisation or all of them.
 */
const { userRole } = useAuthSession()
const platformAdmin = computed(() => isPlatformAdminRole(userRole.value))
const allOrganizations = ref(false)
const organizationId = ref('')
const pushing = ref(false)
const result = ref('')

async function push() {
  pushing.value = true
  result.value = ''
  try {
    const body: { allOrganizations?: boolean; organizationId?: string } = platformAdmin.value
      ? (allOrganizations.value ? { allOrganizations: true } : organizationId.value.trim() ? { organizationId: organizationId.value.trim() } : {})
      : {}
    // The backend refuses another organisation (or all) for anyone but a platform administrator.
    const res = await apiV1<TrustBundlePushResult>('certificatemanagement/trust-bundle/push', { method: 'POST', body: trustBundlePushRequest(body) })
    result.value = describeTrustBundlePush(res, body.allOrganizations === true)
    toast.success(result.value)
  } catch (caught) {
    const e = asFetchError(caught)
    const status = e?.statusCode ?? e?.status
    toast.error(status === 503
      ? 'Command signing is unavailable (HEIMDALL_MASTER_PRIVATE_KEY is not configured).'
      : status === 409 ? 'The trust store holds no trusted CA certificate; nothing to push.'
        : fetchErrorMessage(caught, 'The trust bundle could not be pushed.'))
  } finally {
    pushing.value = false
  }
}
</script>

<template>
  <Card class="bg-card border-border">
    <CardHeader>
      <CardTitle class="text-base">Distribute the trust bundle to agents</CardTitle>
      <CardDescription class="text-xs">
        Agents verify plugin signatures against their own copy of the trust bundle (TrustedCaCertificatesPem). Every trust store
        change pushes the new bundle automatically; push it again here for agents that were offline or were enrolled since.
        Each agent gets a signed configuration change that replaces only that setting.
      </CardDescription>
    </CardHeader>
    <CardContent class="flex flex-col md:flex-row md:items-center gap-3">
      <template v-if="platformAdmin">
        <label class="flex items-center gap-2 text-xs">
          <input v-model="allOrganizations" type="checkbox" class="accent-primary" data-testid="pki-push-all-orgs" />
          Every organisation
        </label>
        <Input
          v-if="!allOrganizations"
          v-model="organizationId"
          placeholder="Organisation id (default: the active one)"
          aria-label="Organisation id (default: the active one)"
          class="text-xs h-8 max-w-64"
          data-testid="pki-push-org"
        />
      </template>
      <RbacButton size="sm" capability="canManageActiveDirectory" class="text-xs" :disabled="pushing" data-testid="pki-push-trust-bundle" @click="push">
        <Send class="w-3.5 h-3.5 mr-1.5" /> Push trust bundle
      </RbacButton>
      <p v-if="result" class="text-xs text-muted-foreground">{{ result }}</p>
    </CardContent>
  </Card>
</template>
