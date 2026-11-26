<script setup lang="ts">
/**
 * An organisation's unconfirmed claim on a client PC (`systemMetadata.OrganizationClaim`, see `utils/clientPcClaim.ts`):
 * system administrators confirm it by assigning the PC to the claiming organisation
 * (`PUT /api/v1/ClientPc/{id}/organization`, policy SystemAdministration; the backend removes the claim and refuses
 * with 409 when the move would leave references between organisations), members of the claiming organisation see that
 * it waits for that, everyone else sees nothing.
 *
 * Props
 *  - controller  the client PC (`organizationId`, `systemMetadata`)
 *  - compact     a one-line badge for lists, without the action (the PC's page has it)
 * Emits `confirmed` after a successful confirmation (reload the PC).
 */
import { computed, ref } from 'vue'
import { Building2 } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { apiV1 } from '~/utils/apiV1'
import { fetchErrorMessage } from '~/utils/fetchError'
import { formatDateTime } from '~/utils/dateFormat'
import { organizationClaimView } from '~/utils/clientPcClaim'
import { useAuthSession } from '~/composables/useAuthSession'
import { useOrganizationNames } from '~/composables/useOrganizationNames'

const props = withDefaults(defineProps<{
  controller: { id: string; organizationId?: string | null; systemMetadata?: unknown }
  compact?: boolean
}>(), { compact: false })

const emit = defineEmits<{ confirmed: [organizationId: string] }>()

// Read defensively: a session without these (signed out, or a partial test session) shows nothing (fail closed).
const auth = useAuthSession()
const { organizationLabel } = useOrganizationNames()

const view = computed(() => organizationClaimView(props.controller, {
  systemAdministrator: auth.canAdministerSystem?.value === true,
  organizationId: auth.activeOrg?.value?.id ?? null
}))
const claimant = computed(() => (view.value ? organizationLabel(view.value.organizationId) : ''))

const busy = ref(false)
const error = ref<string | null>(null)

async function confirm() {
  if (!view.value || view.value.action !== 'confirm' || busy.value) return
  busy.value = true
  error.value = null
  try {
    await apiV1(`ClientPc/${encodeURIComponent(props.controller.id)}/organization`, {
      method: 'PUT',
      body: { organizationId: view.value.organizationId }
    })
    emit('confirmed', view.value.organizationId)
  } catch (caught) {
    error.value = fetchErrorMessage(caught, 'The organisation could not be confirmed.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <span
    v-if="view && compact"
    class="inline-flex items-center gap-1 rounded-full border border-amber-500/40 bg-amber-500/10 px-1.5 py-0 text-2xs font-medium text-amber-800 dark:text-amber-300 whitespace-nowrap"
    :title="view.action === 'confirm' ? `${claimant} registered this PC; confirm the organisation on its page.` : 'Waiting for a system administrator to confirm the organisation'"
    data-testid="controller-organization-claim-badge"
  >
    <Building2 class="size-3" aria-hidden="true" />
    {{ view.action === 'confirm' ? 'Claim to confirm' : 'Waiting for confirmation' }}
  </span>
  <div v-else-if="view" class="mt-2 space-y-1.5 rounded-lg border border-amber-500/40 bg-amber-500/10 px-3 py-2 text-xs" role="note" data-testid="controller-organization-claim">
    <p v-if="view.action === 'confirm'">
      <span class="font-medium text-foreground">{{ claimant }}</span> registered this PC<template v-if="view.claimedAt"> ({{ formatDateTime(view.claimedAt) }})</template>.
      <template v-if="view.adopted">Its device has reported, so it was adopted without an organisation until you confirm the claim.</template>
      <template v-else>The device has not reported yet; confirming now keeps it with {{ claimant }} when it does.</template>
    </p>
    <p v-else>
      <span class="font-medium text-foreground">Waiting for a system administrator to confirm the organisation.</span>
      <template v-if="view.adopted"> Your organisation registered this PC; until then it is read-only for your organisation.</template>
      <template v-else> Your organisation registered this PC; once its device reports, a system administrator confirms it.</template>
    </p>
    <Button v-if="view.action === 'confirm'" size="sm" variant="outline" class="text-xs" :disabled="busy" data-testid="controller-organization-claim-confirm" @click="confirm">
      Confirm {{ claimant }}
    </Button>
    <p v-if="error" class="text-destructive" role="alert" data-testid="controller-organization-claim-error">{{ error }}</p>
  </div>
</template>
