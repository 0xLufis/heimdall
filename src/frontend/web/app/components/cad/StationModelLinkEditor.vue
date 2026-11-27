<script setup lang="ts">
/**
 * Edits a station's 3D model: upload a glTF file (`PUT /api/v1/machine/{id}/model`, stored by the
 * backend, which points the station's `model3dUrl` at it) or link a same-origin glTF path
 * (`PUT /api/machines/{id}/model-3d`). Endpoint managers only.
 */
import { apiV1 } from '~/utils/apiV1'
import { ref, watch, computed } from 'vue'
import { Link2, Upload, Trash2 } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import {
  MAX_STATION_MODEL_BYTES,
  STATION_MODEL_UPLOAD_ACCEPT,
  isStoredStationModelPath,
  validateStationModelUrl
} from '~/utils/stationModelUrl'
import { asFetchError } from '~/utils/fetchError'
import ConfirmActionDialog from '~/components/common/ConfirmActionDialog.vue'
import { useConfirmDialog } from '~/composables/useConfirmDialog'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const props = defineProps<{ stationId: string; modelUrl: string | null }>()
const emit = defineEmits<{ (e: 'saved', model3dUrl: string | null): void }>()

const draft = ref(props.modelUrl ?? '')
const saving = ref(false)
const error = ref('')
const fileInput = ref<HTMLInputElement | null>(null)
watch(() => props.modelUrl, (v) => { draft.value = v ?? '' })

const isStoredModel = computed(() => isStoredStationModelPath(props.modelUrl))

async function save(clear = false) {
  error.value = ''
  const check = validateStationModelUrl(clear ? '' : draft.value, typeof window !== 'undefined' ? window.location.origin : undefined)
  if (!check.ok) {
    error.value = t(`machines.modelLink.invalid.${check.code}`)
    return
  }
  saving.value = true
  try {
    await $fetch(`/api/machines/${encodeURIComponent(props.stationId)}/model-3d`, { method: 'PUT', body: { model3dUrl: check.value } })
    draft.value = check.value ?? ''
    emit('saved', check.value)
  } catch (caught) {
    const err = asFetchError(caught)
    error.value = err?.data?.message || err?.statusMessage || t('machines.modelLink.saveFailed')
  } finally {
    saving.value = false
  }
}

async function upload(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file) return
  error.value = ''
  if (!/\.(glb|gltf)$/i.test(file.name)) {
    error.value = t('machines.modelLink.wrongType')
    return
  }
  if (file.size > MAX_STATION_MODEL_BYTES) {
    error.value = t('machines.modelLink.tooLarge')
    return
  }
  const body = new FormData()
  body.append('file', file, file.name)
  saving.value = true
  try {
    const stored = await apiV1<{ url?: string }>(`machine/${encodeURIComponent(props.stationId)}/model`, { method: 'PUT', body })
    // The backend now points the station at the stored file (its own content path).
    const link = stored?.url || `/api/v1/machine/${props.stationId}/model`
    draft.value = link
    emit('saved', link)
  } catch (caught) {
    const err = asFetchError(caught)
    error.value = err?.data?.message || err?.statusMessage || t('machines.modelLink.uploadFailed')
  } finally {
    saving.value = false
  }
}

const confirmDialog = useConfirmDialog()

async function removeStored() {
  if (!(await confirmDialog.ask({ title: t('machines.modelLink.deleteTitle'), description: t('machines.modelLink.deleteDescription'), confirmLabel: t('machines.modelLink.deleteConfirm') }))) return
  error.value = ''
  saving.value = true
  try {
    await apiV1(`machine/${encodeURIComponent(props.stationId)}/model`, { method: 'DELETE' })
    draft.value = ''
    emit('saved', null)
  } catch (caught) {
    const err = asFetchError(caught)
    error.value = err?.data?.message || err?.statusMessage || t('machines.modelLink.deleteFailed')
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <form class="mt-3 p-3 rounded-lg border border-border bg-card space-y-2" data-testid="station-model-link" @submit.prevent="save()">
    <label :for="`model-url-${stationId}`" class="text-xs font-semibold text-foreground flex items-center gap-1.5">
      <Link2 class="w-3.5 h-3.5 text-muted-foreground" />
      {{ t('machines.modelLink.label') }}
    </label>
    <div class="flex flex-wrap items-center gap-2">
      <Input :id="`model-url-${stationId}`" v-model="draft" :placeholder="'/models/station.glb'" class="h-8 text-xs font-mono flex-1 min-w-[12rem]" />
      <Button type="submit" size="sm" class="h-8 text-xs" :disabled="saving">{{ t('machines.modelLink.saveLink') }}</Button>
      <Button v-if="modelUrl && !isStoredModel" type="button" size="sm" variant="outline" class="h-8 text-xs" :disabled="saving" @click="save(true)">{{ t('machines.modelLink.unlink') }}</Button>
    </div>
    <div class="flex flex-wrap items-center gap-2">
      <input
        ref="fileInput"
        type="file"
        class="hidden"
        :accept="STATION_MODEL_UPLOAD_ACCEPT"
        data-testid="station-model-file"
        @change="upload"
      />
      <Button type="button" size="sm" variant="outline" class="h-8 text-xs gap-1.5" :disabled="saving" data-testid="station-model-upload" @click="fileInput?.click()">
        <Upload class="w-3.5 h-3.5" />
        {{ t('machines.modelLink.upload') }}
      </Button>
      <Button v-if="isStoredModel" type="button" size="sm" variant="outline" class="h-8 text-xs gap-1.5 text-destructive" :disabled="saving" data-testid="station-model-delete" @click="removeStored">
        <Trash2 class="w-3.5 h-3.5" />
        {{ t('machines.modelLink.deleteUploaded') }}
      </Button>
    </div>
    <p class="text-2xs text-muted-foreground">{{ t('machines.modelLink.hint') }}</p>
    <p v-if="error" class="text-2xs text-destructive" role="alert">{{ error }}</p>
    <ConfirmActionDialog v-bind="confirmDialog.props.value" @confirm="confirmDialog.confirm" @update:open="confirmDialog.setOpen" />
  </form>
</template>
