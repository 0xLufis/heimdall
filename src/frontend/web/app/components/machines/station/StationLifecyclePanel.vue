<script setup lang="ts">
/**
 * Retire a station: decommission (keep its genealogy) or dismantle, with what happens to the
 * installed parts, the reason and the effective date (`POST /api/v1/machine/{id}/decommission`).
 * Shared by the station page ("Lifecycle" tab) and the station quick view.
 *
 * Props: machine. Emits `refresh` after the disposition was applied.
 */
import { apiV1 } from '~/utils/apiV1'
import { ref, watch } from 'vue'
import { Archive, RefreshCw } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { Label } from '~/components/ui/label'
import DatePicker from '~/components/base/DatePicker.vue'
import { SegmentedControl } from '~/components/ui/segmented-control'
import PageSection from '~/components/common/PageSection.vue'
import { fetchErrorMessage } from '~/utils/fetchError'

const props = defineProps<{ machine?: any | null }>()
const emit = defineEmits<{ refresh: [] }>()

const reason = ref('')
const disposition = ref<'decommissioned' | 'dismantled'>('decommissioned')
const partsHandling = ref<'salvage_donor' | 'scrap' | 'retain'>('salvage_donor')
const effectiveDate = ref(new Date().toISOString().substring(0, 10))
const submitting = ref(false)
const feedback = ref<{ ok: boolean; text: string } | null>(null)

watch(() => props.machine?.id, () => { feedback.value = null })

const submit = async () => {
  if (!props.machine?.id || !reason.value.trim()) return
  submitting.value = true
  feedback.value = null
  try {
    await apiV1(`machine/${encodeURIComponent(props.machine.id)}/decommission`, {
      method: 'POST',
      body: {
        reason: reason.value.trim(),
        targetDisposition: disposition.value,
        partsHandling: partsHandling.value,
        decommissionDate: new Date(effectiveDate.value).toISOString()
      }
    })
    feedback.value = { ok: true, text: 'Station lifecycle disposition updated successfully.' }
    emit('refresh')
  } catch (caught) {
    // Surface the failure instead of reporting a fake "logged" success.
    feedback.value = { ok: false, text: `Failed to update lifecycle disposition: ${fetchErrorMessage(caught, 'unknown error')}` }
  } finally {
    submitting.value = false
  }
}
</script>

<template>
  <PageSection
    title="Station Disposition & Decommission"
    description="Takes the station out of active routing. Its tickets, service journal and part genealogy are kept."
    data-testid="station-lifecycle"
  >
    <form class="space-y-4 max-w-xl" @submit.prevent="submit">
      <div class="space-y-1.5">
        <Label class="block text-xs text-muted-foreground">Target status</Label>
        <SegmentedControl
          v-model="disposition"
          aria-label="Target status"
          :options="[{ value: 'decommissioned', label: 'Decommission' }, { value: 'dismantled', label: 'Full dismantle' }]"
        />
        <p class="text-xs text-muted-foreground">
          {{ disposition === 'decommissioned' ? 'Marked inactive; the record and its history stay.' : 'The station is taken apart; components are scrapped or reused.' }}
        </p>
      </div>

      <div class="space-y-1.5">
        <Label class="block text-xs text-muted-foreground">Installed parts</Label>
        <SegmentedControl
          v-model="partsHandling"
          aria-label="Installed parts"
          :options="[{ value: 'salvage_donor', label: 'Salvage to stock' }, { value: 'scrap', label: 'Scrap all' }, { value: 'retain', label: 'Keep as is' }]"
        />
      </div>

      <div class="grid grid-cols-1 sm:grid-cols-[minmax(0,1fr)_11rem] gap-3">
        <div class="space-y-1.5">
          <Label for="lifecycle-reason" class="text-xs text-muted-foreground">Reason</Label>
          <Input id="lifecycle-reason" v-model="reason" placeholder="e.g. line retooling, end of life, replaced by Cell 4" class="h-9 text-sm bg-background" />
        </div>
        <div class="space-y-1.5">
          <Label for="lifecycle-date" class="text-xs text-muted-foreground">Effective date</Label>
          <DatePicker id="lifecycle-date" v-model="effectiveDate" class="h-9" />
        </div>
      </div>

      <Button type="submit" :disabled="!reason.trim() || !effectiveDate || submitting" class="h-9 text-sm gap-2">
        <RefreshCw v-if="submitting" class="size-3.5 animate-spin" />
        <Archive v-else class="size-3.5" />
        <span>Apply Disposition Change</span>
      </Button>

      <p
        v-if="feedback"
        role="status"
        class="text-sm rounded-md border px-3 py-2"
        :class="feedback.ok ? 'border-emerald-600/30 bg-emerald-500/10 text-emerald-800 dark:text-emerald-300' : 'border-rose-600/40 bg-rose-500/10 text-rose-800 dark:text-rose-300'"
      >{{ feedback.text }}</p>
    </form>
  </PageSection>
</template>
