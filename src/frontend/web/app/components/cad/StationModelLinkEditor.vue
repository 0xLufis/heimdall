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
    error.value = check.error
    return
  }
  saving.value = true
  try {
    await $fetch(`/api/machines/${encodeURIComponent(props.stationId)}/model-3d`, { method: 'PUT', body: { model3dUrl: check.value } })
    draft.value = check.value ?? ''
    emit('saved', check.value)
  } catch (caught) {
    const err = asFetchError(caught)
    error.value = err?.data?.message || err?.statusMessage || 'The model link could not be saved.'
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
    error.value = 'The viewer shows glTF models: upload a .glb or .gltf file.'
    return
  }
  if (file.size > MAX_STATION_MODEL_BYTES) {
    error.value = 'Station models are limited to 50 MB.'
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
    error.value = err?.data?.message || err?.statusMessage || 'The model could not be uploaded.'
  } finally {
    saving.value = false
  }
}

const confirmDialog = useConfirmDialog()

async function removeStored() {
  if (!(await confirmDialog.ask({ title: 'Delete the uploaded 3D model of this station?', description: 'The station shows no model until one is uploaded or linked again.', confirmLabel: 'Delete model' }))) return
  error.value = ''
  saving.value = true
  try {
    await apiV1(`machine/${encodeURIComponent(props.stationId)}/model`, { method: 'DELETE' })
    draft.value = ''
    emit('saved', null)
  } catch (caught) {
    const err = asFetchError(caught)
    error.value = err?.data?.message || err?.statusMessage || 'The model could not be deleted.'
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <form class="mt-3 p-3 rounded-lg border border-border bg-card space-y-2" data-testid="station-model-link" @submit.prevent="save()">
    <label :for="`model-url-${stationId}`" class="text-xs font-semibold text-foreground flex items-center gap-1.5">
      <Link2 class="w-3.5 h-3.5 text-muted-foreground" />
      3D model
    </label>
    <div class="flex flex-wrap items-center gap-2">
      <Input :id="`model-url-${stationId}`" v-model="draft" placeholder="/models/station.glb" class="h-8 text-xs font-mono flex-1 min-w-[12rem]" />
      <Button type="submit" size="sm" class="h-8 text-xs" :disabled="saving">Save link</Button>
      <Button v-if="modelUrl && !isStoredModel" type="button" size="sm" variant="outline" class="h-8 text-xs" :disabled="saving" @click="save(true)">Unlink</Button>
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
        Upload model
      </Button>
      <Button v-if="isStoredModel" type="button" size="sm" variant="outline" class="h-8 text-xs gap-1.5 text-destructive" :disabled="saving" data-testid="station-model-delete" @click="removeStored">
        <Trash2 class="w-3.5 h-3.5" />
        Delete uploaded model
      </Button>
    </div>
    <p class="text-2xs text-muted-foreground">Upload a glTF file (.glb / .gltf, up to 50 MB; stored by Heimdall) or link one served by this web UI.</p>
    <p v-if="error" class="text-2xs text-destructive" role="alert">{{ error }}</p>
    <ConfirmActionDialog v-bind="confirmDialog.props.value" @confirm="confirmDialog.confirm" @update:open="confirmDialog.setOpen" />
  </form>
</template>
