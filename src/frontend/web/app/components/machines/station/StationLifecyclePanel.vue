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
import { useAppI18n } from '~/composables/useAppI18n'

const props = defineProps<{ machine?: any | null }>()
const emit = defineEmits<{ refresh: [] }>()

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const reason = ref('')
const disposition = ref<'decommissioned' | 'dismantled'>('decommissioned')
const partsHandling = ref<'salvage_donor' | 'scrap' | 'retain'>('salvage_donor')
const effectiveDate = ref(new Date().toISOString().substring(0, 10))
const submitting = ref(false)
/** The last submit's outcome; `error` is the server's message of a failure (the sentence is built in the template). */
const feedback = ref<{ ok: boolean; error?: string } | null>(null)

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
    feedback.value = { ok: true }
    emit('refresh')
  } catch (caught) {
    // Surface the failure instead of reporting a fake "logged" success.
    feedback.value = { ok: false, error: fetchErrorMessage(caught, '') }
  } finally {
    submitting.value = false
  }
}
</script>

<template>
  <PageSection
    :title="t('machines.lifecycle.title')"
    :description="t('machines.lifecycle.description')"
    data-testid="station-lifecycle"
  >
    <form class="space-y-4 max-w-xl" @submit.prevent="submit">
      <div class="space-y-1.5">
        <Label class="block text-xs text-muted-foreground">{{ t('machines.lifecycle.targetStatus') }}</Label>
        <SegmentedControl
          v-model="disposition"
          :aria-label="t('machines.lifecycle.targetStatus')"
          :options="[{ value: 'decommissioned', label: t('machines.lifecycle.decommission') }, { value: 'dismantled', label: t('machines.lifecycle.dismantle') }]"
        />
        <p class="text-xs text-muted-foreground">
          {{ disposition === 'decommissioned' ? t('machines.lifecycle.decommissionHint') : t('machines.lifecycle.dismantleHint') }}
        </p>
      </div>

      <div class="space-y-1.5">
        <Label class="block text-xs text-muted-foreground">{{ t('machines.lifecycle.installedParts') }}</Label>
        <SegmentedControl
          v-model="partsHandling"
          :aria-label="t('machines.lifecycle.installedParts')"
          :options="[{ value: 'salvage_donor', label: t('machines.lifecycle.parts.salvage_donor') }, { value: 'scrap', label: t('machines.lifecycle.parts.scrap') }, { value: 'retain', label: t('machines.lifecycle.parts.retain') }]"
        />
      </div>

      <div class="grid grid-cols-1 sm:grid-cols-[minmax(0,1fr)_11rem] gap-3">
        <div class="space-y-1.5">
          <Label for="lifecycle-reason" class="text-xs text-muted-foreground">{{ t('machines.lifecycle.reason') }}</Label>
          <Input id="lifecycle-reason" v-model="reason" :placeholder="t('machines.lifecycle.reasonPlaceholder')" class="h-9 text-sm bg-background" />
        </div>
        <div class="space-y-1.5">
          <Label for="lifecycle-date" class="text-xs text-muted-foreground">{{ t('machines.lifecycle.effectiveDate') }}</Label>
          <DatePicker id="lifecycle-date" v-model="effectiveDate" class="h-9" />
        </div>
      </div>

      <Button type="submit" :disabled="!reason.trim() || !effectiveDate || submitting" class="h-9 text-sm gap-2">
        <RefreshCw v-if="submitting" class="size-3.5 animate-spin" />
        <Archive v-else class="size-3.5" />
        <span>{{ t('machines.lifecycle.apply') }}</span>
      </Button>

      <p
        v-if="feedback"
        role="status"
        class="text-sm rounded-md border px-3 py-2"
        :class="feedback.ok ? 'border-emerald-600/30 bg-emerald-500/10 text-emerald-800 dark:text-emerald-300' : 'border-rose-600/40 bg-rose-500/10 text-rose-800 dark:text-rose-300'"
      >{{ feedback.ok ? t('machines.lifecycle.success') : t('machines.lifecycle.failed', { error: feedback.error || t('machines.lifecycle.unknownError') }) }}</p>
    </form>
  </PageSection>
</template>
