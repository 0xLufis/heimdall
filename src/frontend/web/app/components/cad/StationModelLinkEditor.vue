<script setup lang="ts">
/**
 * Edits a station's 3D model link (`metadata.model3dUrl`) through `PUT /api/machines/{id}/model-3d`.
 * Same-origin glTF paths only, as the viewer loads nothing else; endpoint managers only.
 */
import { ref, watch } from 'vue'
import { Link2 } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { validateStationModelUrl } from '~/utils/stationModelUrl'

const props = defineProps<{ stationId: string; modelUrl: string | null }>()
const emit = defineEmits<{ (e: 'saved', model3dUrl: string | null): void }>()

const draft = ref(props.modelUrl ?? '')
const saving = ref(false)
const error = ref('')
watch(() => props.modelUrl, (v) => { draft.value = v ?? '' })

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
  } catch (err: any) {
    error.value = err?.data?.message || err?.statusMessage || 'The model link could not be saved.'
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <form class="mt-3 p-3 rounded-xl border border-border bg-card space-y-2" data-testid="station-model-link" @submit.prevent="save()">
    <label :for="`model-url-${stationId}`" class="text-xs font-semibold text-foreground flex items-center gap-1.5">
      <Link2 class="w-3.5 h-3.5 text-muted-foreground" />
      3D model link
    </label>
    <div class="flex flex-wrap items-center gap-2">
      <Input :id="`model-url-${stationId}`" v-model="draft" placeholder="/models/station.glb" class="h-8 text-xs font-mono flex-1 min-w-[12rem]" />
      <Button type="submit" size="sm" class="h-8 text-xs" :disabled="saving">Save</Button>
      <Button v-if="modelUrl" type="button" size="sm" variant="outline" class="h-8 text-xs" :disabled="saving" @click="save(true)">Unlink</Button>
    </div>
    <p class="text-[11px] text-muted-foreground">A glTF file (.glb / .gltf) served by this web UI.</p>
    <p v-if="error" class="text-[11px] text-destructive" role="alert">{{ error }}</p>
  </form>
</template>
