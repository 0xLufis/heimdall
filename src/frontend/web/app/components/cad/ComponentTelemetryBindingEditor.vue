<script setup lang="ts">
import { apiV1 } from '~/utils/apiV1'
import { NativeSelect } from '~/components/ui/native-select'
/**
 * Binds station metrics to the station's components (`GET/PUT /api/v1/machine/{id}/component-telemetry/bindings`),
 * so the 3D twin shows them on the component's node. Saving replaces every binding of the station.
 * Endpoint managers only (the BFF and the backend check EndpointConfigManagement).
 */
import { ref, onMounted, watch } from 'vue'
import { Activity, Plus, Trash2 } from 'lucide-vue-next'
import { Button } from '~/components/ui/button'
import { Input } from '~/components/ui/input'
import { normalizeComponentTelemetryBindings, type ComponentTelemetryBinding } from '~/utils/componentTelemetry'
import { asFetchError } from '~/utils/fetchError'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

const props = defineProps<{ stationId: string }>()
const emit = defineEmits<{ (e: 'saved', bindings: ComponentTelemetryBinding[]): void }>()

interface StationComponentOption { id: string; label: string }
/** An editor row: label and unit as plain strings (empty = none). */
type BindingRow = { componentId: string; metric: string; label: string; unit: string }

const rows = ref<BindingRow[]>([])
const components = ref<StationComponentOption[]>([])
const loading = ref(false)
const saving = ref(false)
const error = ref('')
/** Bindings saved by the last save (null: no message); the text is built in the template, in the current language. */
const savedCount = ref<number | null>(null)

async function load() {
  loading.value = true
  error.value = ''
  try {
    const [bindings, comps] = await Promise.all([
      apiV1<ComponentTelemetryBinding[]>(`machine/${encodeURIComponent(props.stationId)}/component-telemetry/bindings`),
      apiV1<any[]>(`Component/machine/${encodeURIComponent(props.stationId)}`).catch(() => [])
    ])
    rows.value = (bindings ?? []).map(b => ({ componentId: b.componentId, metric: b.metric, label: b.label ?? '', unit: b.unit ?? '' }))
    components.value = (Array.isArray(comps) ? comps : [])
      .map(c => ({ id: String(c.id), label: [c.functionalSlotIdentifier, c.name].filter(Boolean).join(' · ') || String(c.id) }))
      .sort((a, b) => a.label.localeCompare(b.label))
  } catch (caught) {
    const err = asFetchError(caught)
    error.value = err?.data?.message || err?.statusMessage || t('machines.bindings.loadFailed')
  } finally {
    loading.value = false
  }
}

function addRow() {
  rows.value.push({ componentId: components.value[0]?.id ?? '', metric: '', label: '', unit: '' })
}

async function save() {
  error.value = ''
  savedCount.value = null
  const check = normalizeComponentTelemetryBindings(rows.value)
  if (!check.ok) {
    error.value = t(`machines.bindings.invalid.${check.code}`, check.params)
    return
  }
  saving.value = true
  try {
    const saved = await apiV1<ComponentTelemetryBinding[]>(`machine/${encodeURIComponent(props.stationId)}/component-telemetry/bindings`, {
      method: 'PUT',
      body: { bindings: check.bindings }
    })
    savedCount.value = check.bindings.length
    emit('saved', saved ?? check.bindings)
  } catch (caught) {
    const err = asFetchError(caught)
    error.value = err?.data?.message || err?.statusMessage || t('machines.bindings.saveFailed')
  } finally {
    saving.value = false
  }
}

onMounted(load)
watch(() => props.stationId, load)
</script>

<template>
  <form class="mt-3 p-3 rounded-lg border border-border bg-card space-y-2" data-testid="component-telemetry-bindings" @submit.prevent="save">
    <div class="flex items-center justify-between gap-2">
      <span class="text-xs font-semibold text-foreground flex items-center gap-1.5">
        <Activity class="w-3.5 h-3.5 text-muted-foreground" />
        {{ t('machines.bindings.title') }}
      </span>
      <Button type="button" size="sm" variant="outline" class="h-7 text-xs gap-1" :disabled="loading || saving" @click="addRow">
        <Plus class="w-3 h-3" /> {{ t('machines.bindings.addMetric') }}
      </Button>
    </div>
    <p class="text-2xs text-muted-foreground">{{ t('machines.bindings.hint') }}</p>
    <div v-if="loading" class="text-2xs text-muted-foreground">{{ t('machines.bindings.loading') }}</div>
    <div v-else-if="rows.length === 0" class="text-2xs text-muted-foreground italic">{{ t('machines.bindings.empty') }}</div>
    <div v-for="(row, i) in rows" :key="i" class="flex flex-wrap items-center gap-1.5" data-testid="component-telemetry-row">
      <NativeSelect
        v-model="row.componentId"
        :aria-label="t('machines.bindings.component')"
        size="sm"
        wrapper-class="max-w-48"
      >
        <option value="" disabled>{{ t('machines.bindings.componentPlaceholder') }}</option>
        <option v-for="c in components" :key="c.id" :value="c.id">{{ c.label }}</option>
        <option v-if="row.componentId && !components.some(c => c.id === row.componentId)" :value="row.componentId">{{ row.componentId }}</option>
      </NativeSelect>
      <Input v-model="row.metric" :placeholder="t('machines.bindings.metricPlaceholder')" class="h-8 text-xs font-mono w-40" :aria-label="t('machines.bindings.metric')" />
      <Input v-model="row.label" :placeholder="t('machines.bindings.labelPlaceholder')" class="h-8 text-xs w-28" :aria-label="t('machines.bindings.label')" />
      <Input v-model="row.unit" :placeholder="t('machines.bindings.unitPlaceholder')" class="h-8 text-xs w-16" :aria-label="t('machines.bindings.unit')" />
      <Button type="button" size="sm" variant="ghost" class="h-8 px-2 text-destructive" :aria-label="t('machines.bindings.remove', { name: row.metric || t('machines.bindings.row') })" @click="rows.splice(i, 1)">
        <Trash2 class="w-3.5 h-3.5" />
      </Button>
    </div>
    <div class="flex items-center gap-2">
      <Button type="submit" size="sm" class="h-8 text-xs" :disabled="loading || saving">{{ saving ? t('machines.bindings.saving') : t('machines.bindings.save') }}</Button>
      <span v-if="savedCount !== null" class="text-2xs text-muted-foreground">{{ t('machines.bindings.saved', { count: savedCount }) }}</span>
    </div>
    <p v-if="error" class="text-2xs text-destructive" role="alert">{{ error }}</p>
  </form>
</template>
