<script setup lang="ts">
/**
 * System administrators assign a client PC without an organisation to one, or move it to another
 * (`PUT /api/v1/ClientPc/{id}/organization`, backend policy SystemAdministration). The backend moves the
 * PC's stations, hardware and history along and refuses (409) a move that would leave references between
 * organisations: its reasons are shown as the backend wrote them. The page shows this only to system
 * administrators; the backend decides either way.
 */
import { apiV1 } from '~/utils/apiV1'
import { computed, ref } from 'vue'
import { Button } from '~/components/ui/button'
import { NativeSelect, NativeSelectOption } from '~/components/ui/native-select'
import { asFetchError, fetchErrorMessage } from '~/utils/fetchError'

const props = defineProps<{
  controllerId: string
  /** The PC's organisation now; null = none (visible to every organisation). */
  organizationId: string | null | undefined
  /** Organisation names by id (`useOrganizationNames`). */
  organizations: Record<string, string>
}>()

const emit = defineEmits<{ moved: [organizationId: string] }>()

const target = ref('')
const busy = ref(false)
const error = ref<string | null>(null)
const conflicts = ref<string | null>(null)

const choices = computed(() => Object.entries(props.organizations)
  .filter(([id]) => id !== props.organizationId)
  .sort((a, b) => a[1].localeCompare(b[1])))
const verb = computed(() => (props.organizationId ? 'Move' : 'Assign'))

async function submit() {
  if (!target.value || busy.value) return
  busy.value = true
  error.value = null
  conflicts.value = null
  try {
    await apiV1(`ClientPc/${encodeURIComponent(props.controllerId)}/organization`, {
      method: 'PUT',
      body: { organizationId: target.value }
    })
    emit('moved', target.value)
    target.value = ''
  } catch (caught) {
    const e = asFetchError(caught)
    const body = (e.data && typeof e.data === 'object' && 'data' in e.data && e.data.data && typeof e.data.data === 'object' ? e.data.data : e.data) as Record<string, unknown> | undefined
    const details = typeof body?.details === 'string' ? body.details : (typeof body?.Details === 'string' ? body.Details : null)
    error.value = fetchErrorMessage(caught, `${verb.value} failed.`)
    conflicts.value = details
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div class="mt-2 space-y-1.5" data-testid="controller-organization-action">
    <div class="flex flex-wrap items-center gap-2">
      <NativeSelect v-model="target" size="sm" aria-label="Target organisation" data-testid="controller-organization-target" :disabled="busy || !choices.length">
        <NativeSelectOption value="">{{ organizationId ? 'Move to…' : 'Assign to…' }}</NativeSelectOption>
        <NativeSelectOption v-for="[id, name] in choices" :key="id" :value="id">{{ name }}</NativeSelectOption>
      </NativeSelect>
      <Button size="sm" variant="outline" class="text-xs" :disabled="!target || busy" data-testid="controller-organization-submit" @click="submit">
        {{ verb }}
      </Button>
    </div>
    <p class="text-xs text-muted-foreground">Its stations, hardware and history move with it.</p>
    <p v-if="error" class="text-xs text-destructive" role="alert" data-testid="controller-organization-error">{{ error }}</p>
    <p v-if="conflicts" class="text-xs text-muted-foreground break-words" data-testid="controller-organization-conflicts">{{ conflicts }}</p>
  </div>
</template>
