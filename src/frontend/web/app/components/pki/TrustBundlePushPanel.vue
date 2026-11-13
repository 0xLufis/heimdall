<script setup lang="ts">
import { ref } from 'vue'
import { toast } from 'vue-sonner'
import { Send } from 'lucide-vue-next'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '~/components/ui/card'
import RbacButton from '~/components/common/RbacButton.vue'
import { useAuthSession } from '~/composables/useAuthSession'
import { pkiErrorMessage } from '~/composables/usePki'

/**
 * Pushes the current trust bundle to the agents (`POST /api/pki/trust-bundle/push`): a signed
 * configuration change that sets only `TrustedCaCertificatesPem`, for the active organisation or,
 * for a system administrator, every organisation. Agents do not fetch the bundle themselves, so a
 * trust store change reaches them only through this push (or a per-agent UPDATE_CONFIG).
 */
const { isSystemAdmin } = useAuthSession()
const allOrganizations = ref(false)
const pushing = ref(false)
const result = ref('')

async function push() {
  pushing.value = true
  result.value = ''
  try {
    const res = await $fetch<{ message?: string }>('/api/pki/trust-bundle/push', {
      method: 'POST',
      body: { allOrganizations: isSystemAdmin.value && allOrganizations.value }
    })
    result.value = res?.message || 'Trust bundle queued for the agents.'
    toast.success(result.value)
  } catch (e) {
    toast.error(pkiErrorMessage(e, 'The trust bundle could not be pushed.'))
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
        Agents verify plugin signatures against their own copy of the trust bundle (TrustedCaCertificatesPem). After a new root,
        a subordinate CA or a trust store change, push the current bundle: each agent gets a signed configuration change that
        replaces only that setting.
      </CardDescription>
    </CardHeader>
    <CardContent class="flex flex-col md:flex-row md:items-center gap-3">
      <label v-if="isSystemAdmin" class="flex items-center gap-2 text-xs">
        <input v-model="allOrganizations" type="checkbox" class="accent-primary" data-testid="pki-push-all-orgs" />
        Every organisation (otherwise the active one)
      </label>
      <RbacButton size="sm" capability="canAdministerSystem" class="text-xs" :disabled="pushing" data-testid="pki-push-trust-bundle" @click="push">
        <Send class="w-3.5 h-3.5 mr-1.5" /> Push trust bundle
      </RbacButton>
      <p v-if="result" class="text-xs text-muted-foreground">{{ result }}</p>
    </CardContent>
  </Card>
</template>
